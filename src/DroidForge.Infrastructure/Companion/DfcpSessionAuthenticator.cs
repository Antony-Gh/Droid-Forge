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
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<Stream> ConnectWithRetryAsync(
        Func<int, CancellationToken, Task<Stream>> connector,
        int localPort,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await connector(localPort, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException && attempt < 19)
            {
                lastError = ex;
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        throw lastError ?? new SocketException((int)SocketError.ConnectionRefused);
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
        CancellationToken cancellationToken)
    {
        var challengeRes = await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!challengeRes.IsSuccess)
        {
            return Result.Failure(challengeRes.Error);
        }

        if (challengeRes.Value.Type != CompanionFrameType.HelloChallenge)
        {
            return Result.Failure(
                ErrorCode.MalformedOutput,
                $"Expected HelloChallenge frame, received {challengeRes.Value.Type}.");
        }

        HelloChallengePayload? challenge;
        try
        {
            challenge = JsonSerializer.Deserialize<HelloChallengePayload>(challengeRes.Value.Payload.Span, JsonOptions);
        }
        catch (JsonException ex)
        {
            return Result.Failure(ErrorCode.MalformedOutput, $"Invalid DFCP challenge payload: {ex.Message}");
        }

        if (challenge is null
            || !string.Equals(challenge.Version, CompanionProtocolConstants.ProtocolVersion, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(challenge.ServerNonce))
        {
            return Result.Failure(ErrorCode.VerificationFailed, "Unsupported protocol version or missing server nonce.");
        }

        byte[] serverNonce;
        try
        {
            serverNonce = Convert.FromBase64String(challenge.ServerNonce);
        }
        catch (FormatException)
        {
            return Result.Failure(ErrorCode.MalformedOutput, "Malformed Base64 server nonce.");
        }

        if (serverNonce.Length is < 16 or > 64)
        {
            return Result.Failure(ErrorCode.VerificationFailed, "Server nonce length outside allowed 16-64 byte range.");
        }

        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var proof = token.ComputeAuthProof(serverNonce, clientNonce, purpose);

        var proofPayload = JsonSerializer.SerializeToUtf8Bytes(
            new AuthProofPayload(Convert.ToBase64String(clientNonce), Convert.ToBase64String(proof)),
            JsonOptions);

        var sendProofRes = await WriteFrameAsync(stream, new CompanionFrame(CompanionFrameType.AuthProof, proofPayload), cancellationToken)
            .ConfigureAwait(false);
        if (!sendProofRes.IsSuccess)
        {
            return sendProofRes;
        }

        var ackRes = await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!ackRes.IsSuccess)
        {
            return Result.Failure(ackRes.Error);
        }

        if (ackRes.Value.Type != CompanionFrameType.AuthAck)
        {
            return Result.Failure(ErrorCode.VerificationFailed, $"Expected AuthAck frame, received {ackRes.Value.Type}.");
        }

        AuthAckPayload? ack;
        try
        {
            ack = JsonSerializer.Deserialize<AuthAckPayload>(ackRes.Value.Payload.Span, JsonOptions);
        }
        catch (JsonException ex)
        {
            return Result.Failure(ErrorCode.MalformedOutput, $"Invalid AuthAck payload: {ex.Message}");
        }

        if (ack is null || !ack.Authenticated)
        {
            return Result.Failure(ErrorCode.VerificationFailed, ack?.Message ?? "Peer rejected DFCP/1 session authentication.");
        }

        if (string.IsNullOrWhiteSpace(ack.ServerProof))
        {
            return Result.Failure(ErrorCode.VerificationFailed, "Peer omitted required DFCP/1 mutual-authentication proof.");
        }

        byte[] serverProofBytes;
        try
        {
            serverProofBytes = Convert.FromBase64String(ack.ServerProof);
        }
        catch (FormatException)
        {
            return Result.Failure(ErrorCode.MalformedOutput, "Malformed Base64 server mutual-auth proof.");
        }

        if (!token.VerifyAuthProof(serverNonce, clientNonce, purpose + "-ack", serverProofBytes))
        {
            return Result.Failure(ErrorCode.VerificationFailed, "Peer failed mutual-authentication proof verification.");
        }

        return Result.Success();
    }

    public static async Task<Result<CompanionFrame>> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        var headerRead = await ReadExactOrEofAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (!headerRead)
        {
            return Result<CompanionFrame>.Failure(ErrorCode.ConnectionRefused, "DFCP stream closed unexpectedly.");
        }

        var frameLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        if (frameLen < 1 || frameLen > CompanionProtocolConstants.MaxControlFrameBytes)
        {
            return Result<CompanionFrame>.Failure(
                ErrorCode.MalformedOutput,
                $"DFCP frame length {frameLen} exceeds valid bounds.");
        }

        var frameType = (CompanionFrameType)header[4];
        if (!Enum.IsDefined(frameType))
        {
            return Result<CompanionFrame>.Failure(
                ErrorCode.MalformedOutput,
                $"Unknown DFCP frame type 0x{header[4]:X2}.");
        }

        var payloadLen = frameLen - 1;
        if (frameType == CompanionFrameType.BinaryChunk && payloadLen > CompanionProtocolConstants.MaxBinaryChunkBytes)
        {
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
                return Result<CompanionFrame>.Failure(ErrorCode.MalformedOutput, "Truncated DFCP frame payload.");
            }
        }

        return Result<CompanionFrame>.Success(new CompanionFrame(frameType, payload));
    }

    public static async Task<Result> WriteFrameAsync(Stream stream, CompanionFrame frame, CancellationToken cancellationToken)
    {
        var encoded = CompanionFrameCodec.Encode(frame);
        if (!encoded.IsSuccess)
        {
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
        if (stream is not null)
        {
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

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
        catch
        {
        }
    }

    private sealed record HelloChallengePayload(string Version, string ServerNonce);
    private sealed record AuthProofPayload(string ClientNonce, string Proof);
    private sealed record AuthAckPayload(bool Authenticated, string? Message, string? ServerProof);
}
