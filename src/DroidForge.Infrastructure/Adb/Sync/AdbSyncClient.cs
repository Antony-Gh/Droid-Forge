using System.Collections.Concurrent;
using System.Net.Sockets;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Adb.Sync;

/// <summary>
/// Production <see cref="IAdbSyncClient"/> implementation.
/// Opens an isolated loopback ADB Sync session per operation so a malformed packet or disconnect on one device
/// can never corrupt another device's session, negotiates real server/device features dynamically, and enforces
/// timeouts, cancellation, and typed error classification.
/// </summary>
public sealed class AdbSyncClient(
    AdbDaemonTransport transport,
    ISettingsService settingsService,
    ILogger<AdbSyncClient> logger,
    TimeProvider? timeProvider = null) : IAdbSyncClient
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, AdbSyncCapabilities> _capabilitiesCache = new(StringComparer.Ordinal);

    public async Task<Result<AdbSyncCapabilities>> GetCapabilitiesAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CreateMetadataTimeoutCts(cancellationToken);
        try
        {
            var caps = await transport.NegotiateCapabilitiesAsync(serial, timeoutCts.Token).ConfigureAwait(false);
            _capabilitiesCache[serial.Value] = caps;
            return Result<AdbSyncCapabilities>.Success(caps);
        }
        catch (Exception ex)
        {
            _capabilitiesCache.TryRemove(serial.Value, out _);
            return Result<AdbSyncCapabilities>.Failure(ClassifyException(ex, "adb sync feature negotiation", cancellationToken, timeoutCts));
        }
    }

    public async Task<Result<AdbSyncEntry>> StatAsync(
        DeviceSerial serial,
        RemotePath path,
        bool followSymlinks = false,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CreateMetadataTimeoutCts(cancellationToken);
        try
        {
            var caps = await GetOrNegotiateCapabilitiesAsync(serial, timeoutCts.Token).ConfigureAwait(false);
            await using var session = await transport.OpenSyncSessionAsync(serial, timeoutCts.Token).ConfigureAwait(false);

            var entry = caps.SupportsStatV2
                ? await AdbSyncProtocol.StatV2Async(session.Stream, path, followSymlinks, timeoutCts.Token).ConfigureAwait(false)
                : await AdbSyncProtocol.StatV1Async(session.Stream, path, timeoutCts.Token).ConfigureAwait(false);

            await AdbSyncProtocol.TrySendQuitAsync(session.Stream).ConfigureAwait(false);
            return Result<AdbSyncEntry>.Success(entry);
        }
        catch (Exception ex)
        {
            if (ex is AdbDaemonFailureException or AdbSyncProtocolException or SocketException or IOException)
            {
                _capabilitiesCache.TryRemove(serial.Value, out _);
            }

            return Result<AdbSyncEntry>.Failure(ClassifyException(ex, $"adb sync stat {path.Value}", cancellationToken, timeoutCts));
        }
    }

    public async Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        var result = await ListDirectoryWithMetadataAsync(serial, path, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<IReadOnlyList<AdbSyncEntry>>.Success(result.Value.Entries)
            : Result<IReadOnlyList<AdbSyncEntry>>.Failure(result.Error);
    }

    public async Task<Result<AdbSyncDirectoryListing>> ListDirectoryWithMetadataAsync(
        DeviceSerial serial,
        RemotePath path,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CreateMetadataTimeoutCts(cancellationToken);
        try
        {
            var caps = await GetOrNegotiateCapabilitiesAsync(serial, timeoutCts.Token).ConfigureAwait(false);
            await using var session = await transport.OpenSyncSessionAsync(serial, timeoutCts.Token).ConfigureAwait(false);

            var listing = caps.SupportsListV2
                ? await AdbSyncProtocol.ListV2WithMetadataAsync(session.Stream, path, timeoutCts.Token).ConfigureAwait(false)
                : await AdbSyncProtocol.ListV1WithMetadataAsync(session.Stream, path, timeoutCts.Token).ConfigureAwait(false);

            await AdbSyncProtocol.TrySendQuitAsync(session.Stream).ConfigureAwait(false);
            return Result<AdbSyncDirectoryListing>.Success(listing);
        }
        catch (Exception ex)
        {
            if (ex is AdbDaemonFailureException or AdbSyncProtocolException or SocketException or IOException)
            {
                _capabilitiesCache.TryRemove(serial.Value, out _);
            }

            return Result<AdbSyncDirectoryListing>.Failure(ClassifyException(ex, $"adb sync list {path.Value}", cancellationToken, timeoutCts));
        }
    }

    private async Task<AdbSyncCapabilities> GetOrNegotiateCapabilitiesAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken)
    {
        if (_capabilitiesCache.TryGetValue(serial.Value, out var cached))
        {
            return cached;
        }

        var negotiated = await transport.NegotiateCapabilitiesAsync(serial, cancellationToken).ConfigureAwait(false);
        _capabilitiesCache[serial.Value] = negotiated;
        return negotiated;
    }

    public async Task<Result<long>> SendFileAsync(
        DeviceSerial serial,
        Stream localSource,
        long? totalBytes,
        RemotePath remoteDestination,
        uint unixMode = 0x81A4,
        DateTimeOffset? modifiedAt = null,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localSource);

        try
        {
            await using var session = await transport.OpenSyncSessionAsync(serial, cancellationToken).ConfigureAwait(false);
            var sent = await AdbSyncProtocol.SendFileAsync(
                session.Stream,
                localSource,
                totalBytes,
                remoteDestination,
                unixMode,
                modifiedAt ?? _timeProvider.GetUtcNow(),
                progress,
                cancellationToken).ConfigureAwait(false);

            await AdbSyncProtocol.TrySendQuitAsync(session.Stream).ConfigureAwait(false);
            return Result<long>.Success(sent);
        }
        catch (Exception ex)
        {
            return Result<long>.Failure(ClassifyException(ex, $"adb sync send {remoteDestination.Value}", cancellationToken, timeoutCts: null));
        }
    }

    public async Task<Result<long>> ReceiveFileAsync(
        DeviceSerial serial,
        RemotePath remoteSource,
        Stream localDestination,
        long? expectedTotalBytes = null,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localDestination);

        try
        {
            await using var session = await transport.OpenSyncSessionAsync(serial, cancellationToken).ConfigureAwait(false);
            var received = await AdbSyncProtocol.ReceiveFileAsync(
                session.Stream,
                remoteSource,
                localDestination,
                expectedTotalBytes,
                progress,
                cancellationToken).ConfigureAwait(false);

            await AdbSyncProtocol.TrySendQuitAsync(session.Stream).ConfigureAwait(false);
            return Result<long>.Success(received);
        }
        catch (Exception ex)
        {
            return Result<long>.Failure(ClassifyException(ex, $"adb sync recv {remoteSource.Value}", cancellationToken, timeoutCts: null));
        }
    }

    private CancellationTokenSource CreateMetadataTimeoutCts(CancellationToken callerToken)
    {
        var timeoutSeconds = Math.Clamp(settingsService.Current.CommandTimeoutSeconds, 3, 300);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        linked.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        return linked;
    }

    private ErrorInfo ClassifyException(
        Exception ex,
        string operationDescription,
        CancellationToken callerToken,
        CancellationTokenSource? timeoutCts)
    {
        if (ex is OperationCanceledException)
        {
            if (callerToken.IsCancellationRequested)
            {
                return new ErrorInfo(ErrorCode.Cancelled, "ADB Sync operation was cancelled.");
            }

            if (timeoutCts is not null && timeoutCts.IsCancellationRequested)
            {
                return new ErrorInfo(ErrorCode.Timeout, $"ADB Sync operation timed out ({operationDescription}).");
            }

            return new ErrorInfo(ErrorCode.Cancelled, "ADB Sync operation was cancelled.");
        }

        if (ex is AdbDaemonFailureException daemonEx)
        {
            var raw = daemonEx.RemoteMessage;
            var sanitized = LogSanitizer.Sanitize(raw);

            if (raw.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
            {
                return new ErrorInfo(
                    ErrorCode.DeviceUnauthorized,
                    "USB debugging is not authorized on this device. Accept the RSA prompt on the phone screen.",
                    sanitized);
            }

            if (raw.Contains("offline", StringComparison.OrdinalIgnoreCase))
            {
                return new ErrorInfo(ErrorCode.DeviceOffline, "The target device is currently offline.", sanitized);
            }

            if (raw.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("no such file", StringComparison.OrdinalIgnoreCase))
            {
                return new ErrorInfo(
                    raw.Contains("device", StringComparison.OrdinalIgnoreCase) ? ErrorCode.DeviceNotFound : ErrorCode.CommandFailed,
                    raw.Contains("device", StringComparison.OrdinalIgnoreCase)
                        ? "The target device disconnected or could not be found."
                        : "The requested remote path does not exist.",
                    sanitized);
            }

            if (raw.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("read-only file system", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("EACCES", StringComparison.OrdinalIgnoreCase))
            {
                return new ErrorInfo(
                    ErrorCode.PermissionDenied,
                    "Android denied access to the requested path (scoped storage or read-only partition).",
                    sanitized);
            }

            return new ErrorInfo(ErrorCode.CommandFailed, $"ADB Sync failed ({operationDescription}): {sanitized}", sanitized);
        }

        if (ex is AdbSyncProtocolException protoEx)
        {
            logger.LogWarning(protoEx, "ADB Sync protocol error during {Operation}.", operationDescription);
            return new ErrorInfo(
                ErrorCode.MalformedOutput,
                $"ADB Sync protocol error ({operationDescription}).",
                LogSanitizer.Sanitize(protoEx.Message));
        }

        if (ex is SocketException sockEx)
        {
            logger.LogWarning(sockEx, "Could not communicate with local ADB server during {Operation}.", operationDescription);
            return new ErrorInfo(
                ErrorCode.ConnectionRefused,
                "Could not connect to the local ADB server (127.0.0.1). Ensure the ADB server is running.",
                LogSanitizer.Sanitize(sockEx.Message));
        }

        if (ex is IOException ioEx)
        {
            logger.LogWarning(ioEx, "I/O interruption during {Operation}.", operationDescription);
            return new ErrorInfo(
                ErrorCode.DeviceOffline,
                "The ADB Sync stream was interrupted (device disconnected or connection reset).",
                LogSanitizer.Sanitize(ioEx.Message));
        }

        logger.LogError(ex, "Unexpected error during {Operation}.", operationDescription);
        return ErrorInfo.From(ex, ErrorCode.Unexpected, $"Unexpected error during {operationDescription}.");
    }
}
