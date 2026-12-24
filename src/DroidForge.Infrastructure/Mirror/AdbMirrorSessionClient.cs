using System.Globalization;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Companion;
using DroidForge.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Mirror;

/// <summary>
/// Launches DroidForge's clean-room <c>app_process</c> mirroring entrypoint inside the verified
/// Companion APK, feeds the 256-bit <see cref="CompanionToken"/> strictly via stdin (zero argv leak),
/// forwards <c>localabstract:droidforge_mirror</c>, authenticates via DFCP/1, and streams video/control packets.
/// </summary>
public sealed class AdbMirrorSessionClient(
    IAdbClient adbClient,
    IToolRegistry toolRegistry,
    IProcessRunner processRunner,
    ILogger<AdbMirrorSessionClient> logger,
    Func<int, CancellationToken, Task<Stream>>? streamConnector = null) : IMirrorSessionClient
{
    private readonly IAdbClient _adbClient = adbClient ?? throw new ArgumentNullException(nameof(adbClient));
    private readonly IToolRegistry _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
    private readonly IProcessRunner _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    private readonly ILogger<AdbMirrorSessionClient> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly Func<int, CancellationToken, Task<Stream>> _streamConnector =
        streamConnector ?? DfcpSessionAuthenticator.ConnectLoopbackTcpAsync;

    public async Task<Result<IMirrorSession>> OpenSessionAsync(
        DeviceSerial serial,
        string baseApkPath,
        CompanionToken token,
        CleanMirrorStartOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (!RemotePath.TryCreate(baseApkPath, out var validatedApk)
            || !validatedApk.Value.Value.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            return Result<IMirrorSession>.Failure(ErrorCode.ValidationFailed, "Valid on-device base.apk path is required.");
        }

        var adb = _toolRegistry.Get(ToolKind.Adb);
        if (adb.Status != ToolStatus.Available || string.IsNullOrWhiteSpace(adb.Path))
        {
            return Result<IMirrorSession>.Failure(ErrorCode.ToolNotFound, "ADB tool is unavailable.");
        }

        var adbPath = adb.Path;

        var opts = options ?? new CleanMirrorStartOptions();
        if (!string.Equals(opts.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(opts.VideoCodec, "h265", StringComparison.OrdinalIgnoreCase))
        {
            return Result<IMirrorSession>.Failure(ErrorCode.ValidationFailed, "Video codec must be 'h264' or 'h265'.");
        }

        var audioCodec = string.IsNullOrWhiteSpace(opts.AudioCodec)
            ? AudioCodecNames.Aac
            : opts.AudioCodec.Trim().ToLowerInvariant();
        if (opts.IncludeAudio && audioCodec is not (AudioCodecNames.Aac or AudioCodecNames.Opus))
        {
            return Result<IMirrorSession>.Failure(ErrorCode.ValidationFailed, "Audio codec must be 'aac' or 'opus'.");
        }

        var maxSize = Math.Clamp(opts.MaxSize, 320, 4096);
        var maxFps = Math.Clamp(opts.MaxFps, 15, 120);
        var bitrate = Math.Clamp(opts.VideoBitrateBps, 500_000, 50_000_000);
        var codec = opts.VideoCodec.ToLowerInvariant();

        var forwardRes = await _adbClient.ForwardLocalAbstractAsync(
            serial,
            CompanionProtocolConstants.MirrorSocketName,
            cancellationToken).ConfigureAwait(false);
        if (!forwardRes.IsSuccess)
        {
            return Result<IMirrorSession>.Failure(forwardRes.Error);
        }

        var localPort = forwardRes.Value;
        var serverCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var serverArgs = new List<string>
        {
            "-s", serial.Value,
            "shell",
            $"CLASSPATH={validatedApk.Value.Value}",
            "app_process",
            "/",
            CompanionProtocolConstants.MirrorServerEntrypointClass,
            $"--max-size={maxSize.ToString(CultureInfo.InvariantCulture)}",
            $"--fps={maxFps.ToString(CultureInfo.InvariantCulture)}",
            $"--bitrate={bitrate.ToString(CultureInfo.InvariantCulture)}",
            $"--codec={codec}",
        };

        if (opts.IncludeAudio)
        {
            serverArgs.Add("--audio");
            serverArgs.Add($"--audio-codec={audioCodec}");
        }
        else
        {
            serverArgs.Add("--no-audio");
        }

        var serverTask = _processRunner.RunStreamingAsync(
            new ProcessRequest
            {
                FileName = adbPath,
                Arguments = serverArgs,
                StandardInputText = token.ExposeSecret() + "\n",
                Timeout = TimeSpan.FromHours(12),
                LogDescription = $"adb shell app_process {CompanionProtocolConstants.MirrorServerEntrypointClass} (token redacted)",
            },
            new ProcessStreamHandlers
            {
                OnStderrLine = line => _logger.LogDebug(
                    "MirrorServer [{Serial}]: {Line}",
                    SerialMasker.Mask(serial.Value),
                    SanitizeAndRedact(line, serial, token)),
            },
            serverCts.Token);

        Stream? stream = null;
        try
        {
            stream = await DfcpSessionAuthenticator.ConnectWithRetryAsync(_streamConnector, localPort, cancellationToken)
                .ConfigureAwait(false);
            var authRes = await DfcpSessionAuthenticator.AuthenticateAsync(stream, token, "mirror", cancellationToken)
                .ConfigureAwait(false);
            if (!authRes.IsSuccess)
            {
                await serverCts.CancelAsync().ConfigureAwait(false);
                await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                    _adbClient,
                    _logger,
                    serial,
                    localPort,
                    CompanionProtocolConstants.MirrorSocketName,
                    stream).ConfigureAwait(false);
                await ObserveServerTaskBestEffortAsync(serverTask).ConfigureAwait(false);
                serverCts.Dispose();
                return Result<IMirrorSession>.Failure(authRes.Error);
            }

            return Result<IMirrorSession>.Success(new LoopbackMirrorSession(
                serial,
                localPort,
                stream,
                serverCts,
                serverTask,
                _adbClient,
                _logger));
        }
        catch (OperationCanceledException)
        {
            await serverCts.CancelAsync().ConfigureAwait(false);
            await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                _adbClient,
                _logger,
                serial,
                localPort,
                CompanionProtocolConstants.MirrorSocketName,
                stream).ConfigureAwait(false);
            await ObserveServerTaskBestEffortAsync(serverTask).ConfigureAwait(false);
            serverCts.Dispose();
            return Result<IMirrorSession>.Failure(ErrorCode.Cancelled, "Mirroring connection cancelled.");
        }
        catch (Exception ex)
        {
            var sanitizedError = SanitizeAndRedact(ex.Message, serial, token);
            _logger.LogWarning(
                "Mirroring DFCP session setup failed for {Serial} on port {Port} ({ExceptionType}: {Reason}).",
                SerialMasker.Mask(serial.Value),
                localPort,
                ex.GetType().Name,
                sanitizedError);
            await serverCts.CancelAsync().ConfigureAwait(false);
            await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                _adbClient,
                _logger,
                serial,
                localPort,
                CompanionProtocolConstants.MirrorSocketName,
                stream).ConfigureAwait(false);
            await ObserveServerTaskBestEffortAsync(serverTask).ConfigureAwait(false);
            serverCts.Dispose();
            return Result<IMirrorSession>.Failure(ErrorCode.ConnectionRefused, $"Could not connect to mirror server: {sanitizedError}");
        }
    }

    private static string SanitizeAndRedact(string? raw, DeviceSerial serial, CompanionToken? token = null)
    {
        var sanitized = LogSanitizer.Sanitize(raw);
        if (token is { } companionToken)
        {
            var secret = companionToken.ExposeSecret();
            if (!string.IsNullOrEmpty(secret))
            {
                sanitized = sanitized.Replace(secret, "[REDACTED_TOKEN]", StringComparison.OrdinalIgnoreCase);
            }
        }

        return LogcatPrivacyRedactor.Redact(sanitized, serial.Value).RedactedText;
    }

    private static async Task ObserveServerTaskBestEffortAsync(Task<ProcessResult> serverTask)
    {
        try
        {
            await serverTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private sealed class LoopbackMirrorSession(
        DeviceSerial serial,
        int localPort,
        Stream stream,
        CancellationTokenSource serverCts,
        Task<ProcessResult> serverTask,
        IAdbClient adbClient,
        ILogger logger) : IMirrorSession
    {
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private volatile bool _disposed;

        public DeviceSerial DeviceSerial { get; } = serial;

        public int LocalForwardPort { get; } = localPort;

        public async Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default)
        {
            if (_disposed)
            {
                return Result.Failure(ErrorCode.Cancelled, "Mirroring session is closed.");
            }

            var encoded = MirrorControlCodec.Encode(message);
            if (!encoded.IsSuccess)
            {
                return Result.Failure(encoded.Error);
            }

            try
            {
                await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return Result.Failure(ErrorCode.Cancelled, "Mirroring session is closed.");
            }
            catch (OperationCanceledException)
            {
                return Result.Failure(ErrorCode.Cancelled, "Mirror control write cancelled.");
            }

            try
            {
                if (_disposed)
                {
                    return Result.Failure(ErrorCode.Cancelled, "Mirroring session is closed.");
                }

                await stream.WriteAsync(encoded.Value, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                return Result.Success();
            }
            catch (OperationCanceledException)
            {
                return Result.Failure(ErrorCode.Cancelled, "Mirror control write cancelled.");
            }
            catch (IOException ex)
            {
                return Result.Failure(
                    ErrorCode.ConnectionRefused,
                    $"Mirror control socket write failed: {SanitizeAndRedact(ex.Message, DeviceSerial)}");
            }
            finally
            {
                try
                {
                    _sendGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public async Task<Result> ReadMediaPacketsAsync(
            Func<MirrorMediaPacket, CancellationToken, ValueTask> onPacket,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(onPacket);

            var headerBuffer = new byte[CompanionProtocolConstants.MirrorMediaHeaderSize];
            try
            {
                while (!cancellationToken.IsCancellationRequested && !_disposed)
                {
                    var gotHeader = await DfcpSessionAuthenticator.ReadExactOrEofAsync(stream, headerBuffer, cancellationToken)
                        .ConfigureAwait(false);
                    if (!gotHeader)
                    {
                        return Result.Success();
                    }

                    var headerRes = MirrorMediaHeader.Decode(headerBuffer);
                    if (!headerRes.IsSuccess)
                    {
                        return Result.Failure(headerRes.Error);
                    }

                    var hdr = headerRes.Value;
                    var payload = hdr.PayloadSize == 0 ? [] : new byte[hdr.PayloadSize];
                    if (payload.Length > 0)
                    {
                        var gotPayload = await DfcpSessionAuthenticator.ReadExactOrEofAsync(stream, payload, cancellationToken)
                            .ConfigureAwait(false);
                        if (!gotPayload)
                        {
                            return Result.Failure(ErrorCode.MalformedOutput, "Truncated mirror media packet payload.");
                        }
                    }

                    await onPacket(new MirrorMediaPacket(hdr.Kind, hdr.Flags, hdr.PtsMicroseconds, payload), cancellationToken)
                        .ConfigureAwait(false);
                }

                return Result.Success();
            }
            catch (OperationCanceledException)
            {
                return Result.Success();
            }
            catch (IOException ex)
            {
                return _disposed
                    ? Result.Success()
                    : Result.Failure(
                        ErrorCode.ConnectionRefused,
                        $"Mirror media stream ended: {SanitizeAndRedact(ex.Message, DeviceSerial)}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                await serverCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                adbClient,
                logger,
                DeviceSerial,
                LocalForwardPort,
                CompanionProtocolConstants.MirrorSocketName,
                stream).ConfigureAwait(false);

            await ObserveServerTaskBestEffortAsync(serverTask).ConfigureAwait(false);
            serverCts.Dispose();

            // Wait for any in-flight SendControlAsync holder before disposing the gate.
            try
            {
                await _sendGate.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            }
            catch
            {
            }
            _sendGate.Dispose();
        }
    }
}
