using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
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
/// Shared DFCP v1 framing, loopback retry, mutual HMAC-SHA256 authentication, and port-forward
/// cleanup helpers reused across both companion RPC and mirroring clients.
/// </summary>
internal static class DfcpSessionAuthenticator
{
    internal const int DefaultMaxConnectAttempts = 25;
    internal const int DefaultRetryDelayMs = 80;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<Stream> ConnectWithRetryAsync(
        Func<int, CancellationToken, Task<Stream>> connector,
        int localPort,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        string? rawSerial = null,
        int maxAttempts = DefaultMaxConnectAttempts,
        int retryDelayMs = DefaultRetryDelayMs)
    {
        var maskedSerial = string.IsNullOrWhiteSpace(rawSerial) ? "[UNKNOWN]" : SerialMasker.Mask(rawSerial);
        Exception? lastError = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await connector(localPort, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException && attempt < maxAttempts - 1)
            {
                lastError = ex;
                if (attempt == 0)
                {
                    logger?.LogInformation(
                        "DFCP/1 loopback connect to port {Port} for {Serial} pending ({Reason}); retrying...",
                        localPort,
                        maskedSerial,
                        SanitizeMessage(ex.Message, rawSerial));
                }

                await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        throw lastError ?? new SocketException((int)SocketError.ConnectionRefused);
    }

    /// <summary>
    /// Connects to the ADB-forwarded loopback port and completes the DFCP/1 mutual authentication handshake,
    /// retrying automatically when <c>adb forward</c> accepts the host TCP connection before the Android-side
    /// <c>LocalServerSocket</c> finishes binding and causes an immediate pre-<c>HelloChallenge</c> EOF.
    /// </summary>
    public static async Task<Result<Stream>> ConnectAndAuthenticateWithRetryAsync(
        Func<int, CancellationToken, Task<Stream>> connector,
        int localPort,
        CompanionToken token,
        string purpose,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        string? rawSerial = null,
        Func<Task<Result<Stream>?>>? earlyAbortCheck = null,
        int maxAttempts = DefaultMaxConnectAttempts,
        int retryDelayMs = DefaultRetryDelayMs)
    {
        var serialLabel = string.IsNullOrWhiteSpace(rawSerial) ? "[UNKNOWN]" : SerialMasker.Mask(rawSerial);
        ErrorInfo? lastRetryableError = null;
        var loggedPreChallengeEof = false;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (earlyAbortCheck is not null)
            {
                var abortRes = await earlyAbortCheck().ConfigureAwait(false);
                if (abortRes is { } aborted)
                {
                    return aborted;
                }
            }

            Stream? stream = null;
            try
            {
                stream = await connector(localPort, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or IOException && attempt < maxAttempts - 1)
            {
                var reason = SanitizeMessage(ex.Message, rawSerial, token);
                lastRetryableError = new ErrorInfo(
                    ErrorCode.ConnectionRefused,
                    $"Could not connect to DFCP {purpose} socket on port {localPort}: {reason}");
                if (attempt == 0)
                {
                    logger?.LogInformation(
                        "DFCP/1 {Purpose} TCP connect to port {Port} for {Serial} retrying ({Reason})...",
                        purpose,
                        localPort,
                        serialLabel,
                        reason);
                }

                await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var (authRes, isPreChallengeEof) = await AuthenticateCoreAsync(
                stream,
                token,
                purpose,
                cancellationToken,
                logger,
                rawSerial,
                serialLabel,
                suppressEofWarning: attempt < maxAttempts - 1).ConfigureAwait(false);

            if (authRes.IsSuccess)
            {
                logger?.LogInformation(
                    "DFCP/1 {Purpose} session authenticated for {Serial} on loopback port {Port} (attempt {Attempt}/{MaxAttempts}).",
                    purpose,
                    serialLabel,
                    localPort,
                    attempt + 1,
                    maxAttempts);
                return Result<Stream>.Success(stream);
            }

            await DisposeStreamQuietlyAsync(stream).ConfigureAwait(false);

            if (isPreChallengeEof && attempt < maxAttempts - 1)
            {
                lastRetryableError = authRes.Error;
                if (!loggedPreChallengeEof)
                {
                    loggedPreChallengeEof = true;
                    logger?.LogInformation(
                        "DFCP/1 {Purpose} tunnel closed before HelloChallenge for {Serial} on port {Port} " +
                        "(Android LocalServerSocket still starting behind adb forward); retrying...",
                        purpose,
                        serialLabel,
                        localPort);
                }

                await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                continue;
            }

            logger?.LogWarning(
                "DFCP/1 {Purpose} handshake failed for {Serial} on port {Port} (Code={ErrorCode}, PreChallengeEof={PreChallengeEof}, Attempt={Attempt}): {Reason}",
                purpose,
                serialLabel,
                localPort,
                authRes.Error.Code,
                isPreChallengeEof,
                attempt + 1,
                authRes.Error.Message);
            return Result<Stream>.Failure(authRes.Error);
        }

        if (earlyAbortCheck is not null)
        {
            var abortRes = await earlyAbortCheck().ConfigureAwait(false);
            if (abortRes is { } aborted)
            {
                return aborted;
            }
        }

        var finalError = lastRetryableError ?? new ErrorInfo(
            ErrorCode.ConnectionRefused,
            $"DFCP/1 {purpose} connection failed after {maxAttempts} attempts on port {localPort}.");
        logger?.LogWarning(
            "DFCP/1 {Purpose} handshake exhausted {MaxAttempts} attempts for {Serial} on port {Port}: {Reason}",
            purpose,
            maxAttempts,
            serialLabel,
            localPort,
            finalError.Message);
        return Result<Stream>.Failure(finalError);
    }

    public static async Task<Stream> ConnectLoopbackTcpAsync(int localPort, CancellationToken cancellationToken)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, localPort, cancellationToken).ConfigureAwait(false);
            return tcp.GetStream();
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static async Task<Result> AuthenticateAsync(
        Stream stream,
        CompanionToken token,
        string purpose,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        string? rawSerial = null)
    {
        var (res, _) = await AuthenticateCoreAsync(
            stream,
            token,
            purpose,
            cancellationToken,
            logger,
            rawSerial,
            string.IsNullOrWhiteSpace(rawSerial) ? "[UNKNOWN]" : SerialMasker.Mask(rawSerial),
            suppressEofWarning: false).ConfigureAwait(false);
        return res;
    }

    private static async Task<(Result Result, bool IsPreChallengeEof)> AuthenticateCoreAsync(
        Stream stream,
        CompanionToken token,
        string purpose,
        CancellationToken cancellationToken,
        ILogger? logger,
        string? rawSerial,
        string serialLabel,
        bool suppressEofWarning)
    {
        Result<CompanionFrame> challengeRes;
        try
        {
            challengeRes = await ReadFrameAsync(
                stream,
                cancellationToken,
                suppressEofWarning ? null : logger,
                serialLabel,
                stage: $"{purpose}-HelloChallenge").ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            return (Result.Failure(
                ErrorCode.ConnectionRefused,
                $"DFCP {purpose} stream I/O error awaiting HelloChallenge: {SanitizeMessage(ex.Message, rawSerial, token)}"), true);
        }

        if (!challengeRes.IsSuccess)
        {
            var isPreChallengeEof = challengeRes.Error.Code == ErrorCode.ConnectionRefused;
            return (Result.Failure(challengeRes.Error), isPreChallengeEof);
        }

        if (challengeRes.Value.Type != CompanionFrameType.HelloChallenge)
        {
            return (Result.Failure(
                ErrorCode.MalformedOutput,
                $"Expected HelloChallenge frame, received {challengeRes.Value.Type}."), false);
        }

        HelloChallengePayload? challenge;
        try
        {
            challenge = JsonSerializer.Deserialize<HelloChallengePayload>(challengeRes.Value.Payload.Span, JsonOptions);
        }
        catch (JsonException ex)
        {
            return (Result.Failure(ErrorCode.MalformedOutput, $"Invalid DFCP challenge payload: {ex.Message}"), false);
        }

        if (challenge is null
            || !string.Equals(challenge.Version, CompanionProtocolConstants.ProtocolVersion, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(challenge.ServerNonce))
        {
            return (Result.Failure(ErrorCode.VerificationFailed, "Unsupported protocol version or missing server nonce."), false);
        }

        byte[] serverNonce;
        try
        {
            serverNonce = Convert.FromBase64String(challenge.ServerNonce);
        }
        catch (FormatException)
        {
            return (Result.Failure(ErrorCode.MalformedOutput, "Malformed Base64 server nonce."), false);
        }

        if (serverNonce.Length is < 16 or > 64)
        {
            return (Result.Failure(ErrorCode.VerificationFailed, "Server nonce length outside allowed 16-64 byte range."), false);
        }

        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var proof = token.ComputeAuthProof(serverNonce, clientNonce, purpose);

        var proofPayload = JsonSerializer.SerializeToUtf8Bytes(
            new AuthProofPayload(Convert.ToBase64String(clientNonce), Convert.ToBase64String(proof)),
            JsonOptions);

        var sendProofRes = await WriteFrameAsync(
            stream,
            new CompanionFrame(CompanionFrameType.AuthProof, proofPayload),
            cancellationToken,
            logger,
            serialLabel,
            stage: $"{purpose}-AuthProof").ConfigureAwait(false);
        if (!sendProofRes.IsSuccess)
        {
            return (sendProofRes, false);
        }

        var ackRes = await ReadFrameAsync(
            stream,
            cancellationToken,
            logger,
            serialLabel,
            stage: $"{purpose}-AuthAck").ConfigureAwait(false);
        if (!ackRes.IsSuccess)
        {
            return (Result.Failure(ackRes.Error), false);
        }

        if (ackRes.Value.Type != CompanionFrameType.AuthAck)
        {
            return (Result.Failure(ErrorCode.VerificationFailed, $"Expected AuthAck frame, received {ackRes.Value.Type}."), false);
        }

        AuthAckPayload? ack;
        try
        {
            ack = JsonSerializer.Deserialize<AuthAckPayload>(ackRes.Value.Payload.Span, JsonOptions);
        }
        catch (JsonException ex)
        {
            return (Result.Failure(ErrorCode.MalformedOutput, $"Invalid AuthAck payload: {ex.Message}"), false);
        }

        if (ack is null || !ack.Authenticated)
        {
            return (Result.Failure(ErrorCode.VerificationFailed, ack?.Message ?? "Peer rejected DFCP/1 session authentication."), false);
        }

        if (string.IsNullOrWhiteSpace(ack.ServerProof))
        {
            return (Result.Failure(ErrorCode.VerificationFailed, "Peer omitted required DFCP/1 mutual-authentication proof."), false);
        }

        byte[] serverProofBytes;
        try
        {
            serverProofBytes = Convert.FromBase64String(ack.ServerProof);
        }
        catch (FormatException)
        {
            return (Result.Failure(ErrorCode.MalformedOutput, "Malformed Base64 server mutual-auth proof."), false);
        }

        if (!token.VerifyAuthProof(serverNonce, clientNonce, purpose + "-ack", serverProofBytes))
        {
            return (Result.Failure(ErrorCode.VerificationFailed, "Peer failed mutual-authentication proof verification."), false);
        }

        return (Result.Success(), false);
    }

    public static async Task<Result<CompanionFrame>> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        string? maskedSerial = null,
        string? stage = null)
    {
        var header = new byte[5];
        var headerRead = await ReadExactOrEofAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (!headerRead)
        {
            logger?.LogWarning(
                "DFCP stream closed unexpectedly during {Stage} for {Serial} (EOF while reading 5-byte frame header).",
                stage ?? "frame-read",
                maskedSerial ?? "[UNKNOWN]");
            return Result<CompanionFrame>.Failure(ErrorCode.ConnectionRefused, "DFCP stream closed unexpectedly.");
        }

        var frameLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        if (frameLen < 1 || frameLen > CompanionProtocolConstants.MaxControlFrameBytes)
        {
            logger?.LogWarning(
                "DFCP frame length {FrameLen} out of bounds during {Stage} for {Serial}.",
                frameLen,
                stage ?? "frame-read",
                maskedSerial ?? "[UNKNOWN]");
            return Result<CompanionFrame>.Failure(
                ErrorCode.MalformedOutput,
                $"DFCP frame length {frameLen} exceeds valid bounds.");
        }

        var frameType = (CompanionFrameType)header[4];
        if (!Enum.IsDefined(frameType))
        {
            logger?.LogWarning(
                "Unknown DFCP frame type 0x{FrameType:X2} during {Stage} for {Serial}.",
                header[4],
                stage ?? "frame-read",
                maskedSerial ?? "[UNKNOWN]");
            return Result<CompanionFrame>.Failure(
                ErrorCode.MalformedOutput,
                $"Unknown DFCP frame type 0x{header[4]:X2}.");
        }

        var payloadLen = frameLen - 1;
        if (frameType == CompanionFrameType.BinaryChunk && payloadLen > CompanionProtocolConstants.MaxBinaryChunkBytes)
        {
            logger?.LogWarning(
                "DFCP BinaryChunk payload ({PayloadLen} bytes) exceeded max ({MaxBytes}) during {Stage} for {Serial}.",
                payloadLen,
                CompanionProtocolConstants.MaxBinaryChunkBytes,
                stage ?? "frame-read",
                maskedSerial ?? "[UNKNOWN]");
            return Result<CompanionFrame>.Failure(
                ErrorCode.MalformedOutput,
                $"BinaryChunk payload ({payloadLen} bytes) exceeds maximum ({CompanionProtocolConstants.MaxBinaryChunkBytes}).");
        }

        var payload = new byte[payloadLen];
        if (payloadLen > 0)
        {
            var payloadOk = await ReadExactOrEofAsync(stream, payload, cancellationToken).ConfigureAwait(false);
            if (!payloadOk)
            {
                logger?.LogWarning(
                    "Truncated DFCP {FrameType} payload (expected {PayloadLen} bytes) during {Stage} for {Serial}.",
                    frameType,
                    payloadLen,
                    stage ?? "frame-read",
                    maskedSerial ?? "[UNKNOWN]");
                return Result<CompanionFrame>.Failure(ErrorCode.MalformedOutput, "Truncated DFCP frame payload.");
            }
        }

        return Result<CompanionFrame>.Success(new CompanionFrame(frameType, payload));
    }

    public static async Task<Result> WriteFrameAsync(
        Stream stream,
        CompanionFrame frame,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        string? maskedSerial = null,
        string? stage = null)
    {
        var encoded = CompanionFrameCodec.Encode(frame);
        if (!encoded.IsSuccess)
        {
            logger?.LogWarning(
                "DFCP encode failed for {FrameType} during {Stage} on {Serial}: {Reason}",
                frame.Type,
                stage ?? "frame-write",
                maskedSerial ?? "[UNKNOWN]",
                encoded.Error.Message);
            return Result.Failure(encoded.Error);
        }

        await stream.WriteAsync(encoded.Value, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    public static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    public static async Task CleanupSessionResourcesAsync(
        IAdbClient adbClient,
        ILogger logger,
        DeviceSerial serial,
        int localPort,
        string abstractSocketName,
        Stream? stream)
    {
        await DisposeStreamQuietlyAsync(stream).ConfigureAwait(false);

        try
        {
            var removeRes = await adbClient.RemovePortForwardAsync(
                serial,
                new AdbPortForwardRule(
                    AdbForwardDirection.Forward,
                    localPort,
                    0,
                    $"tcp:{localPort}",
                    $"localabstract:{abstractSocketName}"),
                CancellationToken.None).ConfigureAwait(false);

            if (!removeRes.IsSuccess)
            {
                var sanitizedReason = LogcatPrivacyRedactor.Redact(
                    LogSanitizer.Sanitize(removeRes.Error.Message),
                    serial.Value).RedactedText;
                logger.LogDebug(
                    "Best-effort forward removal skipped for {Serial}:{Port}: {Reason}",
                    SerialMasker.Mask(serial.Value),
                    localPort,
                    sanitizedReason);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Failed to remove ADB forward {Serial}:{Port} ({ExceptionType}: {Reason}).",
                SerialMasker.Mask(serial.Value),
                localPort,
                ex.GetType().Name,
                SanitizeMessage(ex.Message, serial.Value));
        }
    }

    private static async Task DisposeStreamQuietlyAsync(Stream? stream)
    {
        if (stream is null)
        {
            return;
        }

        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string SanitizeMessage(string? raw, string? rawSerial, CompanionToken? token = null)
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

        return LogcatPrivacyRedactor.Redact(sanitized, rawSerial).RedactedText;
    }

    private sealed record HelloChallengePayload(string Version, string ServerNonce);
    private sealed record AuthProofPayload(string ClientNonce, string Proof);
    private sealed record AuthAckPayload(bool Authenticated, string? Message, string? ServerProof);
}
