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
        var componentClass = string.IsNullOrWhiteSpace(serviceClassName)
            ? DefaultServiceClassName
            : serviceClassName.Trim();

        var launchRes = await _adbClient.LaunchCompanionServiceAsync(
            serial,
            packageName,
            componentClass,
            token,
            cancellationToken).ConfigureAwait(false);
        if (!launchRes.IsSuccess)
        {
            return Result<ICompanionSession>.Failure(launchRes.Error);
        }

        var forwardRes = await _adbClient.ForwardLocalAbstractAsync(
            serial,
            CompanionProtocolConstants.CompanionSocketName,
            cancellationToken).ConfigureAwait(false);
        if (!forwardRes.IsSuccess)
        {
            return Result<ICompanionSession>.Failure(forwardRes.Error);
        }

        var localPort = forwardRes.Value;
        Stream? stream = null;
        try
        {
            stream = await DfcpSessionAuthenticator.ConnectWithRetryAsync(_streamConnector, localPort, cancellationToken)
                .ConfigureAwait(false);
            var authRes = await DfcpSessionAuthenticator.AuthenticateAsync(stream, token, "companion", cancellationToken)
                .ConfigureAwait(false);
            if (!authRes.IsSuccess)
            {
                await DfcpSessionAuthenticator.CleanupSessionResourcesAsync(
                    _adbClient,
                    _logger,
                    serial,
                    localPort,
                    CompanionProtocolConstants.CompanionSocketName,
                    stream).ConfigureAwait(false);
                return Result<ICompanionSession>.Failure(authRes.Error);
            }

            return Result<ICompanionSession>.Success(new LoopbackCompanionSession(
                serial,
                localPort,
                stream,
                _adbClient,
                _logger));
        }
        catch (OperationCanceledException)
        {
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
                SerialMasker.Mask(serial.Value),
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

                var sendRes = await DfcpSessionAuthenticator.WriteFrameAsync(stream, new CompanionFrame(CompanionFrameType.RpcRequest, reqBytes), cancellationToken)
                    .ConfigureAwait(false);
                if (!sendRes.IsSuccess)
                {
                    return Result<long>.Failure(sendRes.Error);
                }

                long totalBytes = 0;
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                while (true)
                {
                    var nextRes = await DfcpSessionAuthenticator.ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
                    if (!nextRes.IsSuccess)
                    {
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
                        return Result<long>.Failure(
                            ErrorCode.MalformedOutput,
                            $"Unexpected frame {nextRes.Value.Type} during backup.stream.");
                    }

                    var envelope = JsonSerializer.Deserialize<RpcResponseEnvelope<BackupStreamCompletePayload>>(
                        nextRes.Value.Payload.Span,
                        DfcpSessionAuthenticator.JsonOptions);
                    if (envelope is null || !string.Equals(envelope.Id, reqId, StringComparison.Ordinal))
                    {
                        return Result<long>.Failure(ErrorCode.MalformedOutput, "Mismatched backup.stream RPC response ID.");
                    }

                    if (!envelope.Ok)
                    {
                        return Result<long>.Failure(ErrorCode.CommandFailed, envelope.Error ?? "Companion backup stream failed.");
                    }

                    var actualSha = Convert.ToHexString(sha.GetCurrentHash()).ToLowerInvariant();
                    if (envelope.Result is null
                        || envelope.Result.ByteCount != totalBytes
                        || !string.Equals(envelope.Result.Sha256, actualSha, StringComparison.OrdinalIgnoreCase))
                    {
                        return Result<long>.Failure(
                            ErrorCode.VerificationFailed,
                            "Companion backup stream integrity check failed (byte count or SHA-256 mismatch).");
                    }

                    return Result<long>.Success(totalBytes);
                }
            }
            catch (JsonException ex)
            {
                return Result<long>.Failure(
                    ErrorCode.MalformedOutput,
                    $"Malformed backup.stream response: {SanitizeAndRedact(ex.Message, DeviceSerial)}");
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

            try
            {
                if (_disposed)
                {
                    return Result<T>.Failure(ErrorCode.Cancelled, "Companion session has already been closed.");
                }

                var reqId = Guid.NewGuid().ToString("N");
                var reqBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new RpcRequestEnvelope(reqId, CompanionRpcMethodCatalog.ToWireName(method), parameters),
                    DfcpSessionAuthenticator.JsonOptions);

                var sendRes = await DfcpSessionAuthenticator.WriteFrameAsync(stream, new CompanionFrame(CompanionFrameType.RpcRequest, reqBytes), cancellationToken)
                    .ConfigureAwait(false);
                if (!sendRes.IsSuccess)
                {
                    return Result<T>.Failure(sendRes.Error);
                }

                var respRes = await DfcpSessionAuthenticator.ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
                if (!respRes.IsSuccess)
                {
                    return Result<T>.Failure(respRes.Error);
                }

                if (respRes.Value.Type != CompanionFrameType.RpcResponse)
                {
                    return Result<T>.Failure(ErrorCode.MalformedOutput, $"Expected RpcResponse, received {respRes.Value.Type}.");
                }

                var envelope = JsonSerializer.Deserialize<RpcResponseEnvelope<T>>(respRes.Value.Payload.Span, DfcpSessionAuthenticator.JsonOptions);
                if (envelope is null || !string.Equals(envelope.Id, reqId, StringComparison.Ordinal))
                {
                    return Result<T>.Failure(ErrorCode.MalformedOutput, $"Mismatched RPC response ID for {CompanionRpcMethodCatalog.ToWireName(method)}.");
                }

                if (!envelope.Ok)
                {
                    return Result<T>.Failure(ErrorCode.CommandFailed, envelope.Error ?? "Companion RPC call failed.");
                }

                return envelope.Result is not null
                    ? Result<T>.Success(envelope.Result)
                    : Result<T>.Failure(ErrorCode.MalformedOutput, "Companion RPC returned empty result.");
            }
            catch (JsonException ex)
            {
                return Result<T>.Failure(
                    ErrorCode.MalformedOutput,
                    $"Malformed companion RPC JSON response: {SanitizeAndRedact(ex.Message, DeviceSerial)}");
            }
            catch (OperationCanceledException)
            {
                return Result<T>.Failure(ErrorCode.Cancelled, "Companion RPC cancelled.");
            }
            catch (IOException ex)
            {
                return Result<T>.Failure(
                    ErrorCode.ConnectionRefused,
                    $"Companion transport I/O error: {SanitizeAndRedact(ex.Message, DeviceSerial)}");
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
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await DfcpSessionAuthenticator.WriteFrameAsync(stream, new CompanionFrame(CompanionFrameType.Close, ReadOnlyMemory<byte>.Empty), closeCts.Token)
                    .ConfigureAwait(false);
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
