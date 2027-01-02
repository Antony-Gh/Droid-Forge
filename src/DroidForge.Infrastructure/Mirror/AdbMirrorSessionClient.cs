using System.Collections.Concurrent;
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
    private const int MaxCapturedServerLines = 25;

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
        var maskedSerial = SerialMasker.Mask(serial.Value);

        if (!RemotePath.TryCreate(baseApkPath, out var validatedApk)
            || !validatedApk.Value.Value.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Mirror DFCP rejected invalid base.apk path on {Serial}.", maskedSerial);
            return Result<IMirrorSession>.Failure(ErrorCode.ValidationFailed, "Valid on-device base.apk path is required.");
        }

        var adb = _toolRegistry.Get(ToolKind.Adb);
        if (adb.Status != ToolStatus.Available || string.IsNullOrWhiteSpace(adb.Path))
        {
            _logger.LogWarning("Mirror DFCP aborted for {Serial}: ADB tool is unavailable.", maskedSerial);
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
        if (audioCodec != AudioCodecNames.Aac)
        {
            return Result<IMirrorSession>.Failure(
                ErrorCode.ValidationFailed,
                $"Unsupported audio codec '{audioCodec}'. Only 'aac' is currently supported.");
        }

        var maxSize = Math.Clamp(opts.MaxSize, 320, 4096);
        var maxFps = Math.Clamp(opts.MaxFps, 15, 120);
        var bitrate = Math.Clamp(opts.VideoBitrateBps, 500_000, 50_000_000);
        var codec = opts.VideoCodec.ToLowerInvariant();
        string? newDisplayArg = null;
        if (!string.IsNullOrWhiteSpace(opts.VirtualDisplaySpec))
        {
            var spec = opts.VirtualDisplaySpec.Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(spec, @"^(auto|\d{3,4}x\d{3,4}(/\d{2,3})?)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                return Result<IMirrorSession>.Failure(ErrorCode.ValidationFailed, "Virtual display spec must be 'auto', 'WxH', or 'WxH/dpi' (e.g. 1280x720 or 1920x1080/320).");
            }

            newDisplayArg = spec.ToLowerInvariant();
        }

        _logger.LogInformation(
            "Starting DFCP/1 mirror session for {Serial} (Codec={Codec}, MaxSize={MaxSize}, MaxFps={MaxFps}, Audio={IncludeAudio}/{AudioCodec})...",
            maskedSerial,
            codec,
            maxSize,
            maxFps,
            opts.IncludeAudio,
            opts.IncludeAudio ? audioCodec : "none");

        var forwardRes = await _adbClient.ForwardLocalAbstractAsync(
            serial,
            CompanionProtocolConstants.MirrorSocketName,
            cancellationToken).ConfigureAwait(false);
        if (!forwardRes.IsSuccess)
        {
            _logger.LogWarning(
                "Mirror ADB forward setup failed for {Serial}: {Reason}",
                maskedSerial,
                SanitizeAndRedact(forwardRes.Error.Message, serial, token));
            return Result<IMirrorSession>.Failure(forwardRes.Error);
        }

        var localPort = forwardRes.Value;
        _logger.LogInformation(
            "ADB forwarded mirror socket localabstract:{Socket} -> 127.0.0.1:{Port} for {Serial}.",
            CompanionProtocolConstants.MirrorSocketName,
            localPort,
            maskedSerial);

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

        if (newDisplayArg is not null)
        {
            serverArgs.Add($"--new-display={newDisplayArg}");
        }

        var recentStderr = new ConcurrentQueue<string>();
        void RecordServerLine(string rawLine, bool isStderr)
        {
            var sanitized = SanitizeAndRedact(rawLine, serial, token);
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                return;
            }

            if (isStderr)
            {
                recentStderr.Enqueue(sanitized);
                while (recentStderr.Count > MaxCapturedServerLines)
                {
                    recentStderr.TryDequeue(out _);
                }

                if (sanitized.Contains("error", StringComparison.OrdinalIgnoreCase)
                    || sanitized.Contains("exception", StringComparison.OrdinalIgnoreCase)
                    || sanitized.Contains("fatal", StringComparison.OrdinalIgnoreCase)
                    || sanitized.Contains("terminated", StringComparison.OrdinalIgnoreCase)
                    || sanitized.Contains("unable", StringComparison.OrdinalIgnoreCase)
                    || sanitized.Contains("failed", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("MirrorServer [{Serial}]: {Line}", maskedSerial, sanitized);
                }
                else
                {
                    _logger.LogInformation("MirrorServer [{Serial}]: {Line}", maskedSerial, sanitized);
                }
            }
            else
            {
                _logger.LogInformation("MirrorServer [{Serial}] stdout: {Line}", maskedSerial, sanitized);
            }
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
                OnStdoutLine = line => RecordServerLine(line, isStderr: false),
                OnStderrLine = line => RecordServerLine(line, isStderr: true),
            },
            serverCts.Token);

        async Task<Result<Stream>?> CheckEarlyServerExitAsync()
        {
            if (!serverTask.IsCompleted)
            {
                return null;
            }

            var detail = await FormatServerTerminationDetailAsync(serverTask, recentStderr, serial, token).ConfigureAwait(false);
            _logger.LogError(
                "MirrorServer exited before DFCP handshake completed for {Serial} on port {Port}: {Detail}",
                maskedSerial,
                localPort,
                detail);
            return Result<Stream>.Failure(ErrorCode.ConnectionRefused, $"Mirror server terminated before handshake: {detail}");
        }

        Stream? stream = null;
        try
        {
            var connectRes = await DfcpSessionAuthenticator.ConnectAndAuthenticateWithRetryAsync(
                _streamConnector,
                localPort,
                token,
                "mirror",
                cancellationToken,
                _logger,
                serial.Value,
                earlyAbortCheck: CheckEarlyServerExitAsync).ConfigureAwait(false);

            if (!connectRes.IsSuccess)
            {
                await serverCts.CancelAsync().ConfigureAwait(false);
                await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                    _adbClient,
                    _logger,
                    serial,
                    localPort,
                    CompanionProtocolConstants.MirrorSocketName,
                    stream: null).ConfigureAwait(false);
                await ObserveServerTaskBestEffortAsync(serverTask).ConfigureAwait(false);
                serverCts.Dispose();
                return Result<IMirrorSession>.Failure(connectRes.Error);
            }

            stream = connectRes.Value;
            return Result<IMirrorSession>.Success(new LoopbackMirrorSession(
                serial,
                localPort,
                stream,
                serverCts,
                serverTask,
                recentStderr,
                token,
                _adbClient,
                _logger));
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Mirroring DFCP connection cancelled for {Serial} on port {Port}.", maskedSerial, localPort);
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
                maskedSerial,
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

    private static async Task<string> FormatServerTerminationDetailAsync(
        Task<ProcessResult> serverTask,
        ConcurrentQueue<string> recentStderr,
        DeviceSerial serial,
        CompanionToken token)
    {
        try
        {
            var res = await serverTask.WaitAsync(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
            if (res.StartFailed && !string.IsNullOrWhiteSpace(res.StartError))
            {
                return SanitizeAndRedact(res.StartError, serial, token);
            }

            var tail = string.Join(" | ", recentStderr.ToArray());
            if (string.IsNullOrWhiteSpace(tail))
            {
                tail = SanitizeAndRedact(res.StandardError, serial, token);
            }

            if (string.IsNullOrWhiteSpace(tail))
            {
                tail = SanitizeAndRedact(res.StandardOutput, serial, token);
            }

            return string.IsNullOrWhiteSpace(tail)
                ? $"exit code {res.ExitCode}"
                : $"exit code {res.ExitCode} ({tail})";
        }
        catch (TimeoutException)
        {
            var tail = string.Join(" | ", recentStderr.ToArray());
            return string.IsNullOrWhiteSpace(tail) ? "process still shutting down" : tail;
        }
        catch (Exception ex)
        {
            return SanitizeAndRedact(ex.Message, serial, token);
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
        ConcurrentQueue<string> recentStderr,
        CompanionToken token,
        IAdbClient adbClient,
        ILogger logger) : IMirrorSession
    {
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private readonly string _maskedSerial = SerialMasker.Mask(serial.Value);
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
                var sanitized = SanitizeAndRedact(ex.Message, DeviceSerial, token);
                logger.LogWarning("Mirror control socket write failed for {Serial}: {Reason}", _maskedSerial, sanitized);
                return Result.Failure(
                    ErrorCode.ConnectionRefused,
                    $"Mirror control socket write failed: {sanitized}");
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
            long packetCount = 0;
            try
            {
                while (!cancellationToken.IsCancellationRequested && !_disposed)
                {
                    var gotHeader = await DfcpSessionAuthenticator.ReadExactOrEofAsync(stream, headerBuffer, cancellationToken)
                        .ConfigureAwait(false);
                    if (!gotHeader)
                    {
                        if (_disposed || cancellationToken.IsCancellationRequested)
                        {
                            return Result.Success();
                        }

                        var detail = await TryReadUnexpectedServerFailureAsync().ConfigureAwait(false);
                        if (detail is not null)
                        {
                            logger.LogError(
                                "Mirror media stream closed unexpectedly on {Serial} after {PacketCount} packet(s): {Detail}",
                                _maskedSerial,
                                packetCount,
                                detail);
                            return Result.Failure(
                                ErrorCode.ConnectionRefused,
                                $"Mirror stream closed unexpectedly ({detail}).");
                        }

                        logger.LogInformation(
                            "Mirror media stream closed cleanly by remote peer on {Serial} after {PacketCount} packet(s).",
                            _maskedSerial,
                            packetCount);
                        return Result.Success();
                    }

                    var headerRes = MirrorMediaHeader.Decode(headerBuffer);
                    if (!headerRes.IsSuccess)
                    {
                        logger.LogWarning(
                            "Invalid DFCP mirror media header on {Serial} after {PacketCount} packet(s): {Reason}",
                            _maskedSerial,
                            packetCount,
                            headerRes.Error.Message);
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
                            logger.LogWarning(
                                "Truncated DFCP mirror media payload ({Size} bytes, kind={Kind}) on {Serial} after {PacketCount} packet(s).",
                                hdr.PayloadSize,
                                hdr.Kind,
                                _maskedSerial,
                                packetCount);
                            return Result.Failure(ErrorCode.MalformedOutput, "Truncated mirror media packet payload.");
                        }
                    }

                    packetCount++;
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
                if (_disposed)
                {
                    return Result.Success();
                }

                var sanitized = SanitizeAndRedact(ex.Message, DeviceSerial, token);
                logger.LogWarning(
                    "Mirror media stream I/O exception on {Serial} after {PacketCount} packet(s): {Reason}",
                    _maskedSerial,
                    packetCount,
                    sanitized);
                return Result.Failure(
                    ErrorCode.ConnectionRefused,
                    $"Mirror media stream ended: {sanitized}");
            }
        }

        private async Task<string?> TryReadUnexpectedServerFailureAsync()
        {
            if (!serverTask.IsCompleted)
            {
                try
                {
                    await serverTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    var tail = string.Join(" | ", recentStderr.ToArray());
                    return string.IsNullOrWhiteSpace(tail) ? null : tail;
                }
                catch
                {
                }
            }

            try
            {
                var res = await serverTask.ConfigureAwait(false);
                var tail = string.Join(" | ", recentStderr.ToArray());
                if (res.StartFailed || res.ExitCode != 0 || !string.IsNullOrWhiteSpace(tail))
                {
                    var errText = !string.IsNullOrWhiteSpace(tail)
                        ? tail
                        : SanitizeAndRedact(res.StandardError, DeviceSerial, token);
                    return string.IsNullOrWhiteSpace(errText)
                        ? $"server exit code {res.ExitCode}"
                        : $"exit code {res.ExitCode}: {errText}";
                }
            }
            catch
            {
            }

            return null;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            logger.LogInformation("Closing DFCP/1 mirror session for {Serial} (port {Port}).", _maskedSerial, LocalForwardPort);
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
