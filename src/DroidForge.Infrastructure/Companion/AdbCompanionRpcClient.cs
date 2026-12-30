using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Companion;

/// <summary>
/// Loopback TCP client for the first-party Android Companion (<c>DFCP/1</c>) over
/// <c>adb forward tcp:0 localabstract:droidforge_companion</c>. Performs mutual HMAC-SHA256
/// challenge-response authentication before dispatching allowlisted RPC calls.
/// </summary>
public sealed class AdbCompanionRpcClient(
    IAdbClient adbClient,
    ILogger<AdbCompanionRpcClient> logger,
    Func<int, CancellationToken, Task<Stream>>? streamConnector = null) : ICompanionRpcClient
{
    public const string DefaultServiceClassName = ".service.CompanionForegroundService";

    private readonly IAdbClient _adbClient = adbClient ?? throw new ArgumentNullException(nameof(adbClient));
    private readonly ILogger<AdbCompanionRpcClient> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly Func<int, CancellationToken, Task<Stream>> _streamConnector =
        streamConnector ?? DfcpSessionAuthenticator.ConnectLoopbackTcpAsync;

    public async Task<Result<ICompanionSession>> OpenSessionAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CompanionToken token,
        string? serviceClassName = null,
        CancellationToken cancellationToken = default)
    {
        var maskedSerial = SerialMasker.Mask(serial.Value);
        var componentClass = string.IsNullOrWhiteSpace(serviceClassName)
            ? DefaultServiceClassName
            : serviceClassName.Trim();

        _logger.LogInformation(
            "Opening DFCP/1 companion session for {Serial} ({Package}/{Component})...",
            maskedSerial,
            packageName.Value,
            componentClass);

        var launchRes = await _adbClient.LaunchCompanionServiceAsync(
            serial,
            packageName,
            componentClass,
            token,
            cancellationToken).ConfigureAwait(false);
        if (!launchRes.IsSuccess)
        {
            _logger.LogWarning(
                "Failed to launch Android Companion service on {Serial} ({Package}/{Component}): {Reason}",
                maskedSerial,
                packageName.Value,
                componentClass,
                SanitizeAndRedact(launchRes.Error.Message, serial, token));
            return Result<ICompanionSession>.Failure(launchRes.Error);
        }

        var forwardRes = await _adbClient.ForwardLocalAbstractAsync(
            serial,
            CompanionProtocolConstants.CompanionSocketName,
            cancellationToken).ConfigureAwait(false);
        if (!forwardRes.IsSuccess)
        {
            _logger.LogWarning(
                "Failed to forward localabstract:{Socket} for {Serial}: {Reason}",
                CompanionProtocolConstants.CompanionSocketName,
                maskedSerial,
                SanitizeAndRedact(forwardRes.Error.Message, serial, token));
            return Result<ICompanionSession>.Failure(forwardRes.Error);
        }

        var localPort = forwardRes.Value;
        _logger.LogInformation(
            "ADB forwarded companion socket localabstract:{Socket} -> 127.0.0.1:{Port} for {Serial}.",
            CompanionProtocolConstants.CompanionSocketName,
            localPort,
            maskedSerial);

        Stream? stream = null;
        try
        {
            var connectRes = await DfcpSessionAuthenticator.ConnectAndAuthenticateWithRetryAsync(
                _streamConnector,
                localPort,
                token,
                "companion",
                cancellationToken,
                _logger,
                serial.Value).ConfigureAwait(false);

            if (!connectRes.IsSuccess)
            {
                await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                    _adbClient,
                    _logger,
                    serial,
                    localPort,
                    CompanionProtocolConstants.CompanionSocketName,
                    stream: null).ConfigureAwait(false);
                return Result<ICompanionSession>.Failure(connectRes.Error);
            }

            stream = connectRes.Value;
            return Result<ICompanionSession>.Success(new LoopbackCompanionSession(
                serial,
                localPort,
                stream,
                _adbClient,
                _logger));
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation(
                "Companion DFCP session setup cancelled for {Serial} on port {Port}.",
                maskedSerial,
                localPort);
            await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                _adbClient,
                _logger,
                serial,
                localPort,
                CompanionProtocolConstants.CompanionSocketName,
                stream).ConfigureAwait(false);
            return Result<ICompanionSession>.Failure(ErrorCode.Cancelled, "Companion connection cancelled.");
        }
        catch (Exception ex)
        {
            var sanitizedError = SanitizeAndRedact(ex.Message, serial, token);
            _logger.LogWarning(
                "Companion DFCP session setup failed for {Serial} on port {Port} ({ExceptionType}: {Reason}).",
                maskedSerial,
                localPort,
                ex.GetType().Name,
                sanitizedError);
            await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                _adbClient,
                _logger,
                serial,
                localPort,
                CompanionProtocolConstants.CompanionSocketName,
                stream).ConfigureAwait(false);
            return Result<ICompanionSession>.Failure(ErrorCode.ConnectionRefused, $"Could not connect to companion socket: {sanitizedError}");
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

    private sealed class LoopbackCompanionSession(
        DeviceSerial serial,
        int localPort,
        Stream stream,
        IAdbClient adbClient,
        ILogger logger) : ICompanionSession
    {
        private readonly SemaphoreSlim _rpcGate = new(1, 1);
        private readonly string _maskedSerial = SerialMasker.Mask(serial.Value);
        private volatile bool _disposed;

        public DeviceSerial DeviceSerial { get; } = serial;

        public int LocalForwardPort { get; } = localPort;

        public async Task<Result<long>> PingAsync(CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            var res = await InvokeRpcAsync<JsonElement>(CompanionRpcMethod.CompanionPing, new { }, cancellationToken)
                .ConfigureAwait(false);
            sw.Stop();
            return res.IsSuccess
                ? Result<long>.Success(sw.ElapsedMilliseconds)
                : Result<long>.Failure(res.Error);
        }

        public Task<Result<CompanionCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            InvokeRpcAsync<CompanionCapabilities>(CompanionRpcMethod.CompanionCapabilities, new { }, cancellationToken);

        public async Task<Result<IReadOnlyList<string>>> GetLogsAsync(CancellationToken cancellationToken = default)
        {
            var res = await InvokeRpcAsync<ItemsEnvelope<string>>(CompanionRpcMethod.CompanionLogs, new { }, cancellationToken)
                .ConfigureAwait(false);
            return res.IsSuccess
                ? Result<IReadOnlyList<string>>.Success(res.Value.Items ?? [])
                : Result<IReadOnlyList<string>>.Failure(res.Error);
        }

        public Task<Result<CompanionDeviceTelemetry>> GetTelemetryAsync(CancellationToken cancellationToken = default) =>
            InvokeRpcAsync<CompanionDeviceTelemetry>(CompanionRpcMethod.CompanionTelemetry, new { }, cancellationToken);

        public Task<Result<CompanionClipboardSnapshot>> GetClipboardAsync(CancellationToken cancellationToken = default) =>
            InvokeRpcAsync<CompanionClipboardSnapshot>(CompanionRpcMethod.ClipboardGet, new { }, cancellationToken);

        public async Task<Result> SetClipboardAsync(string text, CancellationToken cancellationToken = default)
        {
            if (text is null)
            {
                return Result.Failure(ErrorCode.InvalidArgument, "Clipboard text cannot be null.");
            }

            if (System.Text.Encoding.UTF8.GetByteCount(text) > CompanionProtocolConstants.MaxControlTextBytes)
            {
                return Result.Failure(
                    ErrorCode.ValidationFailed,
                    $"Clipboard text exceeds {CompanionProtocolConstants.MaxControlTextBytes:N0} byte DFCP limit.");
            }

            var res = await InvokeRpcAsync<JsonElement>(CompanionRpcMethod.ClipboardSet, new { text }, cancellationToken)
                .ConfigureAwait(false);
            return res.ToResult();
        }

        public async Task<Result<IReadOnlyList<PimContactEntry>>> ExportContactsAsync(CancellationToken cancellationToken = default)
        {
            var res = await InvokeRpcAsync<ItemsEnvelope<PimContactEntry>>(CompanionRpcMethod.PimContactsExport, new { }, cancellationToken)
                .ConfigureAwait(false);
            return res.IsSuccess
                ? Result<IReadOnlyList<PimContactEntry>>.Success(res.Value.Items ?? [])
                : Result<IReadOnlyList<PimContactEntry>>.Failure(res.Error);
        }

        public async Task<Result<IReadOnlyList<PimCallLogEntry>>> ExportCallLogsAsync(CancellationToken cancellationToken = default)
        {
            var res = await InvokeRpcAsync<ItemsEnvelope<PimCallLogEntry>>(CompanionRpcMethod.PimCallLogExport, new { }, cancellationToken)
                .ConfigureAwait(false);
            return res.IsSuccess
                ? Result<IReadOnlyList<PimCallLogEntry>>.Success(res.Value.Items ?? [])
                : Result<IReadOnlyList<PimCallLogEntry>>.Failure(res.Error);
        }

        public async Task<Result<IReadOnlyList<PimSmsEntry>>> ExportSmsAsync(CancellationToken cancellationToken = default)
        {
            var res = await InvokeRpcAsync<ItemsEnvelope<PimSmsEntry>>(CompanionRpcMethod.PimSmsExport, new { }, cancellationToken)
                .ConfigureAwait(false);
            return res.IsSuccess
                ? Result<IReadOnlyList<PimSmsEntry>>.Success(res.Value.Items ?? [])
                : Result<IReadOnlyList<PimSmsEntry>>.Failure(res.Error);
        }

        public async Task<Result<IReadOnlyList<CompanionBackupRoot>>> GetBackupRootsAsync(CancellationToken cancellationToken = default)
        {
            var res = await InvokeRpcAsync<ItemsEnvelope<CompanionBackupRoot>>(CompanionRpcMethod.BackupRoots, new { }, cancellationToken)
                .ConfigureAwait(false);
            return res.IsSuccess
                ? Result<IReadOnlyList<CompanionBackupRoot>>.Success(res.Value.Items ?? [])
                : Result<IReadOnlyList<CompanionBackupRoot>>.Failure(res.Error);
        }

        public async Task<Result<long>> StreamBackupFileAsync(
            string remotePath,
            Stream destination,
            IProgress<long>? bytesProgress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (!RemotePath.TryCreate(remotePath, out var validatedPath))
            {
                return Result<long>.Failure(ErrorCode.ValidationFailed, "Backup stream path must be a valid normalized Android path.");
            }

            if (_disposed)
            {
                return Result<long>.Failure(ErrorCode.Cancelled, "Companion session has already been closed.");
            }

            try
            {
                await _rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return Result<long>.Failure(ErrorCode.Cancelled, "Companion session has already been closed.");
            }
            catch (OperationCanceledException)
            {
                return Result<long>.Failure(ErrorCode.Cancelled, "Companion backup stream cancelled.");
            }

            try
            {
                if (_disposed)
                {
                    return Result<long>.Failure(ErrorCode.Cancelled, "Companion session has already been closed.");
                }

                var reqId = Guid.NewGuid().ToString("N");
                var reqBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new RpcRequestEnvelope(reqId, CompanionRpcMethodCatalog.ToWireName(CompanionRpcMethod.BackupStream), new { path = validatedPath.Value.Value }),
                    DfcpSessionAuthenticator.JsonOptions);

                var sendRes = await DfcpSessionAuthenticator.WriteFrameAsync(
                    stream,
                    new CompanionFrame(CompanionFrameType.RpcRequest, reqBytes),
                    cancellationToken,
                    logger,
                    _maskedSerial,
                    stage: "backup.stream-request").ConfigureAwait(false);
                if (!sendRes.IsSuccess)
                {
                    return Result<long>.Failure(sendRes.Error);
                }

                long totalBytes = 0;
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                while (true)
                {
                    var nextRes = await DfcpSessionAuthenticator.ReadFrameAsync(
                        stream,
                        cancellationToken,
                        logger,
                        _maskedSerial,
                        stage: "backup.stream").ConfigureAwait(false);
                    if (!nextRes.IsSuccess)
                    {
                        logger.LogWarning(
                            "DFCP backup.stream failed after {Bytes} bytes on {Serial}: {Reason}",
                            totalBytes,
                            _maskedSerial,
                            SanitizeAndRedact(nextRes.Error.Message, DeviceSerial));
                        return Result<long>.Failure(nextRes.Error);
                    }

                    if (nextRes.Value.Type == CompanionFrameType.BinaryChunk)
                    {
                        if (!nextRes.Value.Payload.IsEmpty)
                        {
                            await destination.WriteAsync(nextRes.Value.Payload, cancellationToken).ConfigureAwait(false);
                            sha.AppendData(nextRes.Value.Payload.Span);
                            totalBytes += nextRes.Value.Payload.Length;
                            bytesProgress?.Report(totalBytes);
                        }

                        continue;
                    }

                    if (nextRes.Value.Type != CompanionFrameType.RpcResponse)
                    {
                        logger.LogWarning(
                            "Unexpected DFCP frame {FrameType} during backup.stream on {Serial}.",
                            nextRes.Value.Type,
                            _maskedSerial);
                        return Result<long>.Failure(
                            ErrorCode.MalformedOutput,
                            $"Unexpected frame {nextRes.Value.Type} during backup.stream.");
                    }

                    var envelope = JsonSerializer.Deserialize<RpcResponseEnvelope<BackupStreamCompletePayload>>(
                        nextRes.Value.Payload.Span,
                        DfcpSessionAuthenticator.JsonOptions);
                    if (envelope is null || !string.Equals(envelope.Id, reqId, StringComparison.Ordinal))
                    {
                        logger.LogWarning("Mismatched backup.stream RPC response ID on {Serial}.", _maskedSerial);
                        return Result<long>.Failure(ErrorCode.MalformedOutput, "Mismatched backup.stream RPC response ID.");
                    }

                    if (!envelope.Ok)
                    {
                        logger.LogWarning(
                            "DFCP backup.stream returned error on {Serial}: {Reason}",
                            _maskedSerial,
                            SanitizeAndRedact(envelope.Error, DeviceSerial));
                        return Result<long>.Failure(ErrorCode.CommandFailed, envelope.Error ?? "Companion backup stream failed.");
                    }

                    var actualSha = Convert.ToHexString(sha.GetCurrentHash()).ToLowerInvariant();
                    if (envelope.Result is null
                        || envelope.Result.ByteCount != totalBytes
                        || !string.Equals(envelope.Result.Sha256, actualSha, StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogWarning(
                            "DFCP backup.stream integrity mismatch on {Serial} (received {Bytes} bytes, expected {ExpectedBytes}).",
                            _maskedSerial,
                            totalBytes,
                            envelope.Result?.ByteCount ?? -1);
                        return Result<long>.Failure(
                            ErrorCode.VerificationFailed,
                            "Companion backup stream integrity check failed (byte count or SHA-256 mismatch).");
                    }

                    return Result<long>.Success(totalBytes);
                }
            }
            catch (JsonException ex)
            {
                var sanitized = SanitizeAndRedact(ex.Message, DeviceSerial);
                logger.LogWarning("Malformed DFCP backup.stream JSON on {Serial}: {Reason}", _maskedSerial, sanitized);
                return Result<long>.Failure(
                    ErrorCode.MalformedOutput,
                    $"Malformed backup.stream response: {sanitized}");
            }
            catch (IOException ex)
            {
                var sanitized = SanitizeAndRedact(ex.Message, DeviceSerial);
                logger.LogWarning("DFCP backup.stream transport I/O error on {Serial}: {Reason}", _maskedSerial, sanitized);
                return Result<long>.Failure(
                    ErrorCode.ConnectionRefused,
                    $"Companion backup transport I/O error: {sanitized}");
            }
            finally
            {
                try
                {
                    _rpcGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task<Result<T>> InvokeRpcAsync<T>(
            CompanionRpcMethod method,
            object parameters,
            CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return Result<T>.Failure(ErrorCode.Cancelled, "Companion session has already been closed.");
            }

            try
            {
                await _rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return Result<T>.Failure(ErrorCode.Cancelled, "Companion session has already been closed.");
            }
            catch (OperationCanceledException)
            {
                return Result<T>.Failure(ErrorCode.Cancelled, "Companion RPC cancelled.");
            }

            var wireMethod = CompanionRpcMethodCatalog.ToWireName(method);
            try
            {
                if (_disposed)
                {
                    return Result<T>.Failure(ErrorCode.Cancelled, "Companion session has already been closed.");
                }

                var reqId = Guid.NewGuid().ToString("N");
                var reqBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new RpcRequestEnvelope(reqId, wireMethod, parameters),
                    DfcpSessionAuthenticator.JsonOptions);

                var sendRes = await DfcpSessionAuthenticator.WriteFrameAsync(
                    stream,
                    new CompanionFrame(CompanionFrameType.RpcRequest, reqBytes),
                    cancellationToken,
                    logger,
                    _maskedSerial,
                    stage: $"rpc:{wireMethod}-write").ConfigureAwait(false);
                if (!sendRes.IsSuccess)
                {
                    logger.LogWarning(
                        "DFCP RPC {Method} send failed on {Serial}: {Reason}",
                        wireMethod,
                        _maskedSerial,
                        SanitizeAndRedact(sendRes.Error.Message, DeviceSerial));
                    return Result<T>.Failure(sendRes.Error);
                }

                var respRes = await DfcpSessionAuthenticator.ReadFrameAsync(
                    stream,
                    cancellationToken,
                    logger,
                    _maskedSerial,
                    stage: $"rpc:{wireMethod}-read").ConfigureAwait(false);
                if (!respRes.IsSuccess)
                {
                    logger.LogWarning(
                        "DFCP RPC {Method} read failed on {Serial}: {Reason}",
                        wireMethod,
                        _maskedSerial,
                        SanitizeAndRedact(respRes.Error.Message, DeviceSerial));
                    return Result<T>.Failure(respRes.Error);
                }

                if (respRes.Value.Type != CompanionFrameType.RpcResponse)
                {
                    logger.LogWarning(
                        "DFCP RPC {Method} received unexpected frame {FrameType} on {Serial}.",
                        wireMethod,
                        respRes.Value.Type,
                        _maskedSerial);
                    return Result<T>.Failure(ErrorCode.MalformedOutput, $"Expected RpcResponse, received {respRes.Value.Type}.");
                }

                var envelope = JsonSerializer.Deserialize<RpcResponseEnvelope<T>>(respRes.Value.Payload.Span, DfcpSessionAuthenticator.JsonOptions);
                if (envelope is null || !string.Equals(envelope.Id, reqId, StringComparison.Ordinal))
                {
                    logger.LogWarning("DFCP RPC {Method} returned mismatched request ID on {Serial}.", wireMethod, _maskedSerial);
                    return Result<T>.Failure(ErrorCode.MalformedOutput, $"Mismatched RPC response ID for {wireMethod}.");
                }

                if (!envelope.Ok)
                {
                    logger.LogWarning(
                        "DFCP RPC {Method} rejected by Android companion on {Serial}: {Reason}",
                        wireMethod,
                        _maskedSerial,
                        SanitizeAndRedact(envelope.Error, DeviceSerial));
                    return Result<T>.Failure(ErrorCode.CommandFailed, envelope.Error ?? "Companion RPC call failed.");
                }

                if (envelope.Result is null)
                {
                    logger.LogWarning("DFCP RPC {Method} returned empty result on {Serial}.", wireMethod, _maskedSerial);
                    return Result<T>.Failure(ErrorCode.MalformedOutput, "Companion RPC returned empty result.");
                }

                return Result<T>.Success(envelope.Result);
            }
            catch (JsonException ex)
            {
                var sanitized = SanitizeAndRedact(ex.Message, DeviceSerial);
                logger.LogWarning("Malformed DFCP RPC {Method} JSON response on {Serial}: {Reason}", wireMethod, _maskedSerial, sanitized);
                return Result<T>.Failure(
                    ErrorCode.MalformedOutput,
                    $"Malformed companion RPC JSON response: {sanitized}");
            }
            catch (OperationCanceledException)
            {
                return Result<T>.Failure(ErrorCode.Cancelled, "Companion RPC cancelled.");
            }
            catch (IOException ex)
            {
                var sanitized = SanitizeAndRedact(ex.Message, DeviceSerial);
                logger.LogWarning("DFCP RPC {Method} transport I/O error on {Serial}: {Reason}", wireMethod, _maskedSerial, sanitized);
                return Result<T>.Failure(
                    ErrorCode.ConnectionRefused,
                    $"Companion transport I/O error: {sanitized}");
            }
            finally
            {
                try
                {
                    _rpcGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            logger.LogInformation("Closing DFCP/1 companion session for {Serial} (port {Port}).", _maskedSerial, LocalForwardPort);
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await DfcpSessionAuthenticator.WriteFrameAsync(
                    stream,
                    new CompanionFrame(CompanionFrameType.Close, ReadOnlyMemory<byte>.Empty),
                    closeCts.Token,
                    logger,
                    _maskedSerial,
                    stage: "companion-close").ConfigureAwait(false);
            }
            catch
            {
            }

            await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                adbClient,
                logger,
                DeviceSerial,
                LocalForwardPort,
                CompanionProtocolConstants.CompanionSocketName,
                stream).ConfigureAwait(false);

            try
            {
                await _rpcGate.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            }
            catch
            {
            }

            _rpcGate.Dispose();
        }
    }

    private sealed record RpcRequestEnvelope(string Id, string Method, object Params);
    private sealed record RpcResponseEnvelope<T>(string Id, bool Ok, T? Result, string? Error);
    private sealed record ItemsEnvelope<T>(IReadOnlyList<T>? Items);
    private sealed record BackupStreamCompletePayload(long ByteCount, string Sha256);
}
