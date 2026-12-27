using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Mirror;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class AdbMirrorSessionClientTests
{
    [Fact]
    public async Task OpenSessionAsync_ValidatesApkPathAndCodecBeforeLaunchingAppProcess()
    {
        var runner = new FakeMirrorProcessRunner();
        var client = new AdbMirrorSessionClient(new MirrorForwardAdbStub(55500), new MirrorToolRegistry(), runner, NullLogger<AdbMirrorSessionClient>.Instance);
        var token = CompanionToken.Generate();

        var badPath = await client.OpenSessionAsync(DeviceSerial.Create("PIX9USB01"), "relative/base.apk", token);
        Assert.False(badPath.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badPath.Error.Code);

        var badCodec = await client.OpenSessionAsync(
            DeviceSerial.Create("PIX9USB01"),
            "/data/app/com.droidforge.companion/base.apk",
            token,
            new CleanMirrorStartOptions(VideoCodec: "vp9"));
        Assert.False(badCodec.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badCodec.Error.Code);
        Assert.Null(runner.LastRequest);
    }

    [Fact]
    public async Task OpenSessionAsync_FeedsTokenViaStdin_AuthenticatesStreamsMediaAndSendsControls()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var token = CompanionToken.Generate();
            var serverTask = RunMockMirrorServerAsync(listener, token);

            var adbStub = new MirrorForwardAdbStub(port);
            var runner = new FakeMirrorProcessRunner();
            var client = new AdbMirrorSessionClient(adbStub, new MirrorToolRegistry(), runner, NullLogger<AdbMirrorSessionClient>.Instance);

            var openRes = await client.OpenSessionAsync(
                DeviceSerial.Create("PIX9USB01"),
                "/data/app/com.droidforge.companion/base.apk",
                token,
                new CleanMirrorStartOptions(MaxSize: 1280, MaxFps: 60, VideoBitrateBps: 8_000_000, VideoCodec: "h264"));

            Assert.True(openRes.IsSuccess, openRes.IsSuccess ? "" : openRes.Error.Message);
            Assert.NotNull(runner.LastRequest);
            Assert.Equal($"{token.ExposeSecret()}\n", runner.LastRequest!.StandardInputText);
            Assert.DoesNotContain(token.ExposeSecret(), string.Join(' ', runner.LastRequest.Arguments), StringComparison.Ordinal);
            Assert.DoesNotContain(token.ExposeSecret(), runner.LastRequest.LogDescription ?? string.Empty, StringComparison.Ordinal);

            await using (var session = openRes.Value)
            {
                var packets = new List<(MirrorMediaKind Kind, MirrorMediaFlags Flags, long Pts, byte[] Bytes)>();
                using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var readRes = await session.ReadMediaPacketsAsync((pkt, _) =>
                {
                    packets.Add((pkt.Kind, pkt.Flags, pkt.PtsMicroseconds, pkt.Payload.ToArray()));
                    if (packets.Count == 2)
                    {
                        readCts.Cancel();
                    }

                    return ValueTask.CompletedTask;
                }, readCts.Token);

                Assert.True(readRes.IsSuccess);
                Assert.Equal(2, packets.Count);
                Assert.Equal(MirrorMediaFlags.ConfigPacket, packets[0].Flags);
                Assert.Equal(MirrorMediaFlags.KeyFrame, packets[1].Flags);
                Assert.Equal([0x00, 0x00, 0x00, 0x01, 0x67], packets[0].Bytes);
                Assert.Equal([0x00, 0x00, 0x00, 0x01, 0x65], packets[1].Bytes);

                Assert.True((await session.SendControlAsync(new MirrorTouchControlMessage(MirrorTouchAction.Down, 0, 1000, 2000, 1080, 2400, 65535, 1))).IsSuccess);
                Assert.True((await session.SendControlAsync(new MirrorDisplayPowerControlMessage(false))).IsSuccess);
            }

            var receivedControls = await serverTask;
            Assert.Equal(2, receivedControls.Count);
            Assert.IsType<MirrorTouchControlMessage>(receivedControls[0]);
            Assert.IsType<MirrorDisplayPowerControlMessage>(receivedControls[1]);
            Assert.True(adbStub.RemoveForwardCalled);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task OpenSessionAsync_ValidatesAudioCodecAndPassesAudioCliFlags()
    {
        var token = CompanionToken.Generate();
        var invalidRunner = new FakeMirrorProcessRunner();
        var invalidClient = new AdbMirrorSessionClient(
            new MirrorForwardAdbStub(55501),
            new MirrorToolRegistry(),
            invalidRunner,
            NullLogger<AdbMirrorSessionClient>.Instance);

        var invalidCodec = await invalidClient.OpenSessionAsync(
            DeviceSerial.Create("PIX9USB01"),
            "/data/app/com.droidforge.companion/base.apk",
            token,
            new CleanMirrorStartOptions(IncludeAudio: true, AudioCodec: "mp3"));

        Assert.False(invalidCodec.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, invalidCodec.Error.Code);
        Assert.Null(invalidRunner.LastRequest);

        // IncludeAudio: false -> passes --no-audio and omits --audio / --audio-codec
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                var serverTask = RunMockMirrorServerAsync(listener, token, mediaPackets: []);
                var runner = new FakeMirrorProcessRunner();
                var client = new AdbMirrorSessionClient(
                    new MirrorForwardAdbStub(port),
                    new MirrorToolRegistry(),
                    runner,
                    NullLogger<AdbMirrorSessionClient>.Instance);

                var openRes = await client.OpenSessionAsync(
                    DeviceSerial.Create("PIX9USB01"),
                    "/data/app/com.droidforge.companion/base.apk",
                    token,
                    new CleanMirrorStartOptions(IncludeAudio: false, AudioCodec: "aac"));

                Assert.True(openRes.IsSuccess, openRes.IsSuccess ? "" : openRes.Error.Message);
                await using (openRes.Value)
                {
                    Assert.NotNull(runner.LastRequest);
                    Assert.Contains("--no-audio", runner.LastRequest!.Arguments);
                    Assert.DoesNotContain("--audio", runner.LastRequest.Arguments);
                    Assert.DoesNotContain(runner.LastRequest.Arguments, static arg => arg.StartsWith("--audio-codec=", StringComparison.Ordinal));
                }

                await serverTask;
            }
            finally
            {
                listener.Stop();
            }
        }

        // IncludeAudio: true, AudioCodec: "AAC" -> passes --audio and --audio-codec=aac
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                var serverTask = RunMockMirrorServerAsync(listener, token, mediaPackets: []);
                var runner = new FakeMirrorProcessRunner();
                var client = new AdbMirrorSessionClient(
                    new MirrorForwardAdbStub(port),
                    new MirrorToolRegistry(),
                    runner,
                    NullLogger<AdbMirrorSessionClient>.Instance);

                var openRes = await client.OpenSessionAsync(
                    DeviceSerial.Create("PIX9USB01"),
                    "/data/app/com.droidforge.companion/base.apk",
                    token,
                    new CleanMirrorStartOptions(IncludeAudio: true, AudioCodec: "AAC"));

                Assert.True(openRes.IsSuccess, openRes.IsSuccess ? "" : openRes.Error.Message);
                await using (openRes.Value)
                {
                    Assert.NotNull(runner.LastRequest);
                    Assert.Contains("--audio", runner.LastRequest!.Arguments);
                    Assert.Contains("--audio-codec=aac", runner.LastRequest.Arguments);
                    Assert.DoesNotContain("--no-audio", runner.LastRequest.Arguments);
                }

                await serverTask;
            }
            finally
            {
                listener.Stop();
            }
        }
    }

    [Fact]
    public async Task OpenSessionAsync_NormalizesNullOrWhitespaceAudioCodecToAac_AndPassesOpusFlag()
    {
        var token = CompanionToken.Generate();

        // AudioCodec: "opus" -> passes --audio and --audio-codec=opus
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                var serverTask = RunMockMirrorServerAsync(listener, token, mediaPackets: []);
                var runner = new FakeMirrorProcessRunner();
                var client = new AdbMirrorSessionClient(
                    new MirrorForwardAdbStub(port),
                    new MirrorToolRegistry(),
                    runner,
                    NullLogger<AdbMirrorSessionClient>.Instance);

                var openRes = await client.OpenSessionAsync(
                    DeviceSerial.Create("PIX9USB01"),
                    "/data/app/com.droidforge.companion/base.apk",
                    token,
                    new CleanMirrorStartOptions(IncludeAudio: true, AudioCodec: "opus"));

                Assert.True(openRes.IsSuccess, openRes.IsSuccess ? "" : openRes.Error.Message);
                await using (openRes.Value)
                {
                    Assert.NotNull(runner.LastRequest);
                    Assert.Contains("--audio", runner.LastRequest!.Arguments);
                    Assert.Contains("--audio-codec=opus", runner.LastRequest.Arguments);
                }

                await serverTask;
            }
            finally
            {
                listener.Stop();
            }
        }

        // AudioCodec: null! and "   " -> normalize cleanly to --audio-codec=aac
        foreach (var codecInput in new string?[] { null, "   " })
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                var serverTask = RunMockMirrorServerAsync(listener, token, mediaPackets: []);
                var runner = new FakeMirrorProcessRunner();
                var client = new AdbMirrorSessionClient(
                    new MirrorForwardAdbStub(port),
                    new MirrorToolRegistry(),
                    runner,
                    NullLogger<AdbMirrorSessionClient>.Instance);

                var openRes = await client.OpenSessionAsync(
                    DeviceSerial.Create("PIX9USB01"),
                    "/data/app/com.droidforge.companion/base.apk",
                    token,
                    new CleanMirrorStartOptions(IncludeAudio: true, AudioCodec: codecInput!));

                Assert.True(openRes.IsSuccess, openRes.IsSuccess ? "" : openRes.Error.Message);
                await using (openRes.Value)
                {
                    Assert.NotNull(runner.LastRequest);
                    Assert.Contains("--audio", runner.LastRequest!.Arguments);
                    Assert.Contains("--audio-codec=aac", runner.LastRequest.Arguments);
                }

                await serverTask;
            }
            finally
            {
                listener.Stop();
            }
        }
    }

    [Fact]
    public async Task OpenSessionAsync_MasksSerialAndRedactsSecretsInStderrAndFailureLogs()
    {
        var token = CompanionToken.Generate();
        var maskedSerial = SerialMasker.Mask("PIX9USB01");
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);

        // 1. Stderr lines containing raw serial, session token, and URL credentials are masked/redacted in logs
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                var serverTask = RunMockMirrorServerAsync(listener, token, mediaPackets: []);
                var runner = new FakeMirrorProcessRunner
                {
                    StderrLinesToEmit =
                    [
                        $"Mirror server stderr for PIX9USB01 token={token.ExposeSecret()}",
                        "Connecting via https://admin:SecretPass@example.com/a on PIX9USB01",
                    ],
                };
                var logger = new RecordingMirrorLogger<AdbMirrorSessionClient>();
                var client = new AdbMirrorSessionClient(
                    new MirrorForwardAdbStub(port),
                    new MirrorToolRegistry(),
                    runner,
                    logger);

                var openRes = await client.OpenSessionAsync(
                    DeviceSerial.Create("PIX9USB01"),
                    "/data/app/com.droidforge.companion/base.apk",
                    token);

                Assert.True(openRes.IsSuccess, openRes.IsSuccess ? "" : openRes.Error.Message);
                await runner.StderrEmittedTask.WaitAsync(TimeSpan.FromSeconds(5));
                await using (openRes.Value)
                {
                }

                await serverTask;

                var entries = logger.Snapshot();
                Assert.True(entries.Count >= 2);
                Assert.Contains(entries, entry => entry.Contains(maskedSerial, StringComparison.Ordinal));
                foreach (var entry in entries)
                {
                    Assert.DoesNotContain("PIX9USB01", entry, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(token.ExposeSecret(), entry, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("SecretPass", entry, StringComparison.Ordinal);
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        // 2. Connection failure mentioning user profile, raw serial, token, and URL credentials is scrubbed in logs & Result.Error
        {
            var secretPath = string.IsNullOrWhiteSpace(userHome)
                ? "/home/testuser/private/mirror.sock"
                : Path.Combine(userHome, "private", "mirror.sock");
            var failLogger = new RecordingMirrorLogger<AdbMirrorSessionClient>();
            var failRunner = new FakeMirrorProcessRunner();
            var failClient = new AdbMirrorSessionClient(
                new MirrorForwardAdbStub(55509),
                new MirrorToolRegistry(),
                failRunner,
                failLogger,
                (_, _) => Task.FromException<Stream>(new IOException(
                    $"Socket failed at {secretPath} for PIX9USB01 https://admin:SecretPass@example.com/a {token.ExposeSecret()}")));

            var failRes = await failClient.OpenSessionAsync(
                DeviceSerial.Create("PIX9USB01"),
                "/data/app/com.droidforge.companion/base.apk",
                token);

            Assert.False(failRes.IsSuccess);
            Assert.Equal(ErrorCode.ConnectionRefused, failRes.Error.Code);

            var failEntries = failLogger.Snapshot();
            Assert.Contains(failEntries, entry => entry.Contains(maskedSerial, StringComparison.Ordinal));

            foreach (var text in failEntries.Append(failRes.Error.Message))
            {
                Assert.DoesNotContain("PIX9USB01", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(token.ExposeSecret(), text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("SecretPass", text, StringComparison.Ordinal);
                if (!string.IsNullOrWhiteSpace(userHome) && userHome.Length > 3)
                {
                    Assert.DoesNotContain(userHome, text, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    public async Task ReadMediaPacketsAsync_DemuxesInterleavedVideoAndAudioPackets()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var token = CompanionToken.Generate();
            var audioConfig = new AudioStreamConfig(
                Available: true,
                Codec: AudioCodec.Aac,
                Framing: AudioStreamConfig.AdtsFraming,
                SampleRateHz: 48_000,
                Channels: 2,
                BitsPerSample: 16);
            var audioConfigBytes = AudioStreamConfig.EncodeConfigPayload(audioConfig).Value;

            var rawAacPayload = new byte[] { 0x21, 0x10, 0x05, 0x20, 0xA4, 0x1B };
            var adtsAudioPacket = AdtsFrameHelper.WrapWithAdtsHeader(rawAacPayload, 48_000, 2).Value;

            byte[] videoConfig = [0x00, 0x00, 0x00, 0x01, 0x67, 0x64];
            byte[] videoKeyFrame = [0x00, 0x00, 0x00, 0x01, 0x65, 0x88];

            (MirrorMediaKind Kind, MirrorMediaFlags Flags, long Pts, byte[] Payload)[] expectedPackets =
            [
                (MirrorMediaKind.Video, MirrorMediaFlags.ConfigPacket, 0L, videoConfig),
                (MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0L, audioConfigBytes),
                (MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 16_666L, videoKeyFrame),
                (MirrorMediaKind.Audio, MirrorMediaFlags.None, 21_333L, adtsAudioPacket),
            ];

            var serverTask = RunMockMirrorServerAsync(listener, token, expectedPackets);
            var adbStub = new MirrorForwardAdbStub(port);
            var runner = new FakeMirrorProcessRunner();
            var client = new AdbMirrorSessionClient(adbStub, new MirrorToolRegistry(), runner, NullLogger<AdbMirrorSessionClient>.Instance);

            var openRes = await client.OpenSessionAsync(
                DeviceSerial.Create("PIX9USB01"),
                "/data/app/com.droidforge.companion/base.apk",
                token,
                new CleanMirrorStartOptions(IncludeAudio: true, AudioCodec: "aac"));

            Assert.True(openRes.IsSuccess, openRes.IsSuccess ? "" : openRes.Error.Message);

            await using (var session = openRes.Value)
            {
                var packets = new List<(MirrorMediaKind Kind, MirrorMediaFlags Flags, long Pts, byte[] Bytes)>();
                using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var readRes = await session.ReadMediaPacketsAsync((pkt, _) =>
                {
                    packets.Add((pkt.Kind, pkt.Flags, pkt.PtsMicroseconds, pkt.Payload.ToArray()));
                    if (packets.Count == expectedPackets.Length)
                    {
                        readCts.Cancel();
                    }

                    return ValueTask.CompletedTask;
                }, readCts.Token);

                Assert.True(readRes.IsSuccess);
                Assert.Equal(expectedPackets.Length, packets.Count);

                for (var i = 0; i < expectedPackets.Length; i++)
                {
                    Assert.Equal(expectedPackets[i].Kind, packets[i].Kind);
                    Assert.Equal(expectedPackets[i].Flags, packets[i].Flags);
                    Assert.Equal(expectedPackets[i].Pts, packets[i].Pts);
                    Assert.Equal(expectedPackets[i].Payload, packets[i].Bytes);
                }

                var decodedConfig = AudioStreamConfig.DecodeConfigPayload(packets[1].Bytes);
                Assert.True(decodedConfig.IsSuccess);
                Assert.Equal(audioConfig, decodedConfig.Value);

                Assert.True(AdtsFrameHelper.TryParseAdtsHeader(packets[3].Bytes, out var frameLen, out var sr, out var ch));
                Assert.Equal(adtsAudioPacket.Length, frameLen);
                Assert.Equal(48_000, sr);
                Assert.Equal(2, ch);
            }

            await serverTask;
            Assert.True(adbStub.RemoveForwardCalled);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task OpenSessionAsync_RetriesPrematureEof_AndAbortsPromptlyWhenMirrorServerExitsEarlyWithLogs()
    {
        var token = CompanionToken.Generate();

        // 1. Premature EOF before HelloChallenge while app_process starts up -> retries and succeeds cleanly.
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                var serverTask = Task.Run(async () =>
                {
                    using (var premature = await listener.AcceptTcpClientAsync())
                    {
                    }

                    return await RunMockMirrorServerAsync(listener, token, mediaPackets: []);
                });

                var logger = new RecordingMirrorLogger<AdbMirrorSessionClient>();
                var runner = new FakeMirrorProcessRunner();
                var client = new AdbMirrorSessionClient(new MirrorForwardAdbStub(port), new MirrorToolRegistry(), runner, logger);

                var openRes = await client.OpenSessionAsync(
                    DeviceSerial.Create("PIX9USB01"),
                    "/data/app/com.droidforge.companion/base.apk",
                    token);

                Assert.True(openRes.IsSuccess, openRes.IsSuccess ? "" : openRes.Error.Message);
                await using (openRes.Value)
                {
                }

                await serverTask;
                var logs = logger.Snapshot();
                Assert.Contains(logs, l => l.Contains("retrying", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(logs, l => l.Contains("authenticated", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                listener.Stop();
            }
        }

        // 2. If app_process exits immediately with an error, OpenSessionAsync aborts cleanly and surfaces captured stderr + logs.
        {
            var logger = new RecordingMirrorLogger<AdbMirrorSessionClient>();
            var runner = new FakeMirrorProcessRunner
            {
                ExitImmediatelyWithCode = 2,
                StderrLinesToEmit = ["[DFCP-Mirror ERROR] Unable to create mirror display (API 35)"],
            };
            var client = new AdbMirrorSessionClient(
                new MirrorForwardAdbStub(55511),
                new MirrorToolRegistry(),
                runner,
                logger,
                (_, _) => Task.FromException<Stream>(new IOException("Connection refused")));

            var openRes = await client.OpenSessionAsync(
                DeviceSerial.Create("PIX9USB01"),
                "/data/app/com.droidforge.companion/base.apk",
                token);

            Assert.False(openRes.IsSuccess);
            Assert.Equal(ErrorCode.ConnectionRefused, openRes.Error.Code);
            Assert.Contains("Unable to create mirror display", openRes.Error.Message, StringComparison.Ordinal);

            var logs = logger.Snapshot();
            Assert.Contains(logs, l => l.Contains("Unable to create mirror display", StringComparison.Ordinal));
            Assert.Contains(logs, l => l.Contains("exited before DFCP handshake completed", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static async Task<List<MirrorControlMessage>> RunMockMirrorServerAsync(
        TcpListener listener,
        CompanionToken token,
        IReadOnlyList<(MirrorMediaKind Kind, MirrorMediaFlags Flags, long Pts, byte[] Payload)>? mediaPackets = null)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();

        var serverNonce = RandomNumberGenerator.GetBytes(32);
        var challenge = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = CompanionProtocolConstants.ProtocolVersion,
            serverNonce = Convert.ToBase64String(serverNonce),
        });
        await WriteControlFrameAsync(stream, CompanionFrameType.HelloChallenge, challenge);

        var proofFrame = await ReadControlFrameAsync(stream);
        using var proofDoc = JsonDocument.Parse(proofFrame.Payload);
        var clientNonce = Convert.FromBase64String(proofDoc.RootElement.GetProperty("clientNonce").GetString()!);
        var clientProof = Convert.FromBase64String(proofDoc.RootElement.GetProperty("proof").GetString()!);
        Assert.True(token.VerifyAuthProof(serverNonce, clientNonce, "mirror", clientProof));

        var serverProof = token.ComputeAuthProof(serverNonce, clientNonce, "mirror-ack");
        await WriteControlFrameAsync(stream, CompanionFrameType.AuthAck, JsonSerializer.SerializeToUtf8Bytes(new
        {
            authenticated = true,
            serverProof = Convert.ToBase64String(serverProof),
        }));

        var packetsToSend = mediaPackets ??
        [
            (MirrorMediaKind.Video, MirrorMediaFlags.ConfigPacket, 0L, [0x00, 0x00, 0x00, 0x01, 0x67]),
            (MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 16_666L, [0x00, 0x00, 0x00, 0x01, 0x65]),
        ];

        foreach (var (kind, flags, pts, payload) in packetsToSend)
        {
            await WriteMediaPacketAsync(stream, kind, flags, pts, payload);
        }

        // Read binary control messages until client closes
        var controls = new List<MirrorControlMessage>();
        var buffer = new byte[1024];
        var filled = 0;
        while (true)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(filled));
            if (n == 0)
            {
                break;
            }

            filled += n;
            var offset = 0;
            while (offset < filled)
            {
                var decoded = MirrorControlCodec.Decode(buffer.AsSpan(offset, filled - offset), out var consumed);
                if (!decoded.IsSuccess)
                {
                    break;
                }

                controls.Add(decoded.Value);
                offset += consumed;
            }

            if (offset > 0 && offset < filled)
            {
                Buffer.BlockCopy(buffer, offset, buffer, 0, filled - offset);
            }

            filled -= offset;
        }

        return controls;
    }

    private static async Task WriteMediaPacketAsync(Stream stream, MirrorMediaKind kind, MirrorMediaFlags flags, long pts, byte[] payload)
    {
        var hdr = MirrorMediaHeader.Encode(new MirrorMediaHeader(kind, flags, pts, (uint)payload.Length));
        await stream.WriteAsync(hdr.Value);
        await stream.WriteAsync(payload);
        await stream.FlushAsync();
    }

    private static async Task WriteControlFrameAsync(Stream stream, CompanionFrameType type, byte[] payload)
    {
        var encoded = CompanionFrameCodec.Encode(new CompanionFrame(type, payload));
        await stream.WriteAsync(encoded.Value);
        await stream.FlushAsync();
    }

    private static async Task<CompanionFrame> ReadControlFrameAsync(Stream stream)
    {
        var header = new byte[5];
        var read = 0;
        while (read < header.Length)
        {
            var n = await stream.ReadAsync(header.AsMemory(read));
            Assert.True(n > 0);
            read += n;
        }

        var len = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var payload = new byte[len - 1];
        read = 0;
        while (read < payload.Length)
        {
            var n = await stream.ReadAsync(payload.AsMemory(read));
            Assert.True(n > 0);
            read += n;
        }

        return new CompanionFrame((CompanionFrameType)header[4], payload);
    }

    private sealed class FakeMirrorProcessRunner : IProcessRunner
    {
        private readonly TaskCompletionSource _stderrEmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string>? StderrLinesToEmit { get; init; }
        public int? ExitImmediatelyWithCode { get; init; }
        public Task StderrEmittedTask => _stderrEmitted.Task;
        public ProcessRequest? LastRequest { get; private set; }

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult { ExitCode = 0 });

        public async Task<ProcessResult> RunStreamingAsync(
            ProcessRequest request,
            ProcessStreamHandlers handlers,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            if (StderrLinesToEmit is not null)
            {
                foreach (var line in StderrLinesToEmit)
                {
                    handlers.OnStderrLine?.Invoke(line);
                }
            }

            _stderrEmitted.TrySetResult();

            if (ExitImmediatelyWithCode is { } immediateCode)
            {
                return new ProcessResult
                {
                    ExitCode = immediateCode,
                    StandardError = StderrLinesToEmit is null ? string.Empty : string.Join(Environment.NewLine, StderrLinesToEmit),
                };
            }

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            return new ProcessResult { Cancelled = true };
        }
    }

    private sealed class RecordingMirrorLogger<T> : ILogger<T>
    {
        private readonly Lock _sync = new();
        private readonly List<string> _entries = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            var full = exception is null ? message : $"{message} | {exception}";
            lock (_sync)
            {
                _entries.Add(full);
            }
        }

        public IReadOnlyList<string> Snapshot()
        {
            lock (_sync)
            {
                return [.. _entries];
            }
        }
    }

    private sealed class MirrorToolRegistry : IToolRegistry
    {
        public ToolInfo Adb { get; } = new() { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = OperatingSystem.IsWindows() ? @"C:\Sdk\adb.exe" : "/usr/bin/adb", Version = "35.0.2" };
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => kind == ToolKind.Adb ? Adb : ToolInfo.NotChecked(kind);
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolInfo>>([Adb]);
    }

    private sealed class MirrorForwardAdbStub(int port) : IAdbClient
    {
        public bool RemoveForwardCalled { get; private set; }

        public Task<Result<int>> ForwardLocalAbstractAsync(DeviceSerial serial, string abstractSocketName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<int>.Success(port));

        public Task<Result> RemovePortForwardAsync(DeviceSerial serial, AdbPortForwardRule rule, CancellationToken cancellationToken = default)
        {
            RemoveForwardCalled = true;
            return Task.FromResult(Result.Success());
        }

        public Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> CheckMdnsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> StartServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> KillServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
