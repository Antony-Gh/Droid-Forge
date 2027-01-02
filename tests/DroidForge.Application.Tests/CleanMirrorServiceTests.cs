using System.Runtime.InteropServices;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class CleanMirrorServiceTests
{
    private static readonly string SampleSha256 = new('B', 64);

    [Fact]
    public async Task StartAsync_RequiresFfmpegAndVerifiedCompanion_ThenStreamsFramesAndForwardsControls()
    {
        var registry = new OnlineRegistry();
        var verifier = new FakeVerifier();
        var pkgClient = new FakePackageClient();
        var settings = CreateDefaultSettings();
        var ffmpeg = new FakeFfmpegToolManager { Available = false };
        var decoder = new FakeDecoder();
        var mirrorClient = new FakeMirrorSessionClient();

        await using var sut = new CleanMirrorService(
            registry,
            verifier,
            pkgClient,
            settings,
            ffmpeg,
            new FixedDecoderFactory(decoder),
            mirrorClient);

        // Missing FFmpeg rejected clearly
        var noFfmpeg = await sut.StartAsync("DEV_MIR");
        Assert.False(noFfmpeg.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, noFfmpeg.Error.Code);

        // Unverified companion rejected cleanly
        ffmpeg.Available = true;
        verifier.NextState = CompanionVerificationState.Mismatch;
        var unverified = await sut.StartAsync("DEV_MIR");
        Assert.False(unverified.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, unverified.Error.Code);

        // Verified companion + FFmpeg -> starts pipeline, pumps media packets, emits frames, forwards controls
        verifier.NextState = CompanionVerificationState.Verified;
        var frames = new List<CleanMirrorFrameEventArgs>();
        sut.FrameReceived += (_, e) => frames.Add(e);

        var started = await sut.StartAsync("DEV_MIR");
        Assert.True(started.IsSuccess, started.IsSuccess ? "" : started.Error.Message);
        Assert.True(sut.IsActive);

        for (var i = 0; i < 100 && frames.Count == 0; i++)
        {
            await Task.Delay(15);
        }

        var frameEv = Assert.Single(frames);
        Assert.Equal(1080, frameEv.Frame.Width);
        Assert.Equal(1920, frameEv.Frame.Height);

        var ctrlRes = await sut.SendControlAsync(new MirrorKeyControlMessage(MirrorKeyAction.Down, 3, 0, 0, 0));
        Assert.True(ctrlRes.IsSuccess);
        Assert.Single(mirrorClient.LastSession!.SentControls);

        await sut.StopAsync();
        Assert.False(sut.IsActive);
        Assert.True(decoder.Disposed);
        Assert.True(mirrorClient.LastSession.Disposed);
    }

    [Fact]
    public async Task StartAsync_DecodesAudioConfigAndStreamsVolumeScaledPcmWithLiveMute()
    {
        var registry = new OnlineRegistry();
        var verifier = new FakeVerifier();
        var pkgClient = new FakePackageClient();
        var settings = CreateDefaultSettings();
        var ffmpeg = new FakeFfmpegToolManager { Available = true };
        var videoDecoder = new FakeDecoder();
        var audioDecoder = new FakeAudioDecoder([1000, -2000, 4000, -8000]);
        var audioSink = new FakeAudioSink();
        var mirrorClient = new FakeMirrorSessionClient();

        await using var sut = new CleanMirrorService(
            registry,
            verifier,
            pkgClient,
            settings,
            ffmpeg,
            new FixedDecoderFactory(videoDecoder),
            mirrorClient,
            new FixedAudioDecoderFactory(audioDecoder),
            new FixedAudioSinkFactory(audioSink));

        var statuses = new List<MirrorAudioStatus>();
        sut.AudioStatusChanged += (_, s) => statuses.Add(s);

        var configBytes = AudioStreamConfig.EncodeConfigPayload(
            new AudioStreamConfig(
                Available: true,
                Codec: AudioCodec.Aac,
                Framing: AudioStreamConfig.AdtsFraming,
                SampleRateHz: 48_000,
                Channels: 2,
                BitsPerSample: 16)).Value;

        var phase2Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phase3Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
        {
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, configBytes), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 20_000, new byte[] { 0xFF, 0xF1, 0x50, 0x80 }), ct);

            await phase2Gate.Task.WaitAsync(ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 40_000, new byte[] { 0xFF, 0xF1, 0x50, 0x81 }), ct);

            await phase3Gate.Task.WaitAsync(ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 60_000, new byte[] { 0xFF, 0xF1, 0x50, 0x82 }), ct);

            try
            {
                await endGate.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
            }

            return Result.Success();
        };

        var started = await sut.StartAsync("DEV_MIR");
        Assert.True(started.IsSuccess, started.IsSuccess ? "" : started.Error.Message);

        await WaitUntilAsync(() => audioSink.WrittenChunkCount >= 1);
        Assert.True(audioSink.Started);
        Assert.Equal(48_000, audioSink.StartedSampleRateHz);
        Assert.Equal(2, audioSink.StartedChannels);
        Assert.Equal(16, audioSink.StartedBitsPerSample);
        Assert.Equal(MirrorAudioState.Active, sut.AudioStatus.State);
        Assert.True(sut.AudioStatus.IsAudioActive);

        var firstChunkSamples = MemoryMarshal.Cast<byte, short>(audioSink.GetChunkSnapshot(0));
        Assert.Equal([1000, -2000, 4000, -8000], firstChunkSamples.ToArray());

        // Scale to 50% and stream second packet
        sut.SetAudioVolume(0.5f);
        Assert.Equal(0.5f, sut.AudioVolume, 3);
        phase2Gate.SetResult();

        await WaitUntilAsync(() => audioSink.WrittenChunkCount >= 2);
        var secondChunkSamples = MemoryMarshal.Cast<byte, short>(audioSink.GetChunkSnapshot(1));
        Assert.Equal([500, -1000, 2000, -4000], secondChunkSamples.ToArray());

        // Mute live and verify third packet is decoded but skipped before sink write
        sut.SetAudioMuted(true);
        Assert.True(sut.IsAudioMuted);
        Assert.Equal(MirrorAudioState.Muted, sut.AudioStatus.State);
        phase3Gate.SetResult();

        await WaitUntilAsync(() => audioDecoder.FedPacketsCount >= 3);
        await Task.Delay(60);
        Assert.Equal(2, audioSink.WrittenChunkCount);

        endGate.TrySetResult();
        await sut.StopAsync();
        Assert.True(audioDecoder.Disposed);
        Assert.True(audioSink.Stopped);
        Assert.True(audioSink.Disposed);
        Assert.Equal(MirrorAudioState.Disabled, sut.AudioStatus.State);
        Assert.Contains(statuses, s => s.State == MirrorAudioState.Active);
        Assert.Contains(statuses, s => s.State == MirrorAudioState.Muted);
    }

    [Fact]
    public async Task StartAsync_AudioUnavailableOrSinkFailure_DegradesGracefullyKeepingVideoRunning()
    {
        // (a) Device reports CAPTURE_AUDIO_OUTPUT denied
        {
            var videoDecoder = new FakeDecoder();
            var audioDecoder = new FakeAudioDecoder([100, 200]);
            var audioSink = new FakeAudioSink();
            var mirrorClient = new FakeMirrorSessionClient();

            await using var sut = new CleanMirrorService(
                new OnlineRegistry(),
                new FakeVerifier(),
                new FakePackageClient(),
                CreateDefaultSettings(),
                new FakeFfmpegToolManager { Available = true },
                new FixedDecoderFactory(videoDecoder),
                mirrorClient,
                new FixedAudioDecoderFactory(audioDecoder),
                new FixedAudioSinkFactory(audioSink));

            var unavailableConfig = AudioStreamConfig.EncodeConfigPayload(
                new AudioStreamConfig(
                    Available: false,
                    Codec: AudioCodec.Unknown,
                    Framing: string.Empty,
                    SampleRateHz: 48_000,
                    Channels: 2,
                    BitsPerSample: 16,
                    Reason: "CAPTURE_AUDIO_OUTPUT denied")).Value;

            var frames = new List<CleanMirrorFrameEventArgs>();
            sut.FrameReceived += (_, e) => frames.Add(e);

            mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
            {
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, unavailableConfig), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.None, 16_666, new byte[] { 0, 0, 0, 1, 0x41 }), ct);

                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                return Result.Success();
            };

            var startRes = await sut.StartAsync("DEV_MIR");
            Assert.True(startRes.IsSuccess);

            await WaitUntilAsync(() => frames.Count >= 2 && sut.AudioStatus.State == MirrorAudioState.Unavailable);
            Assert.True(sut.IsActive);
            Assert.Equal(MirrorAudioState.Unavailable, sut.AudioStatus.State);
            Assert.False(sut.AudioStatus.IsAudioActive);
            Assert.Contains("CAPTURE_AUDIO_OUTPUT denied", sut.AudioStatus.Description, StringComparison.Ordinal);
            Assert.Equal(0, audioDecoder.StartCount);
            Assert.False(audioSink.Started);

            await sut.StopAsync();
            Assert.False(sut.IsActive);
        }

        // (b) Host sink fails StartAsync -> disposes sink, marks Unavailable, video keeps running
        {
            var videoDecoder = new FakeDecoder();
            var audioDecoder = new FakeAudioDecoder([100, 200]);
            var audioSink = new FakeAudioSink
            {
                StartResult = Result.Failure(ErrorCode.ToolNotFound, "No host audio device"),
            };
            var mirrorClient = new FakeMirrorSessionClient();

            await using var sut = new CleanMirrorService(
                new OnlineRegistry(),
                new FakeVerifier(),
                new FakePackageClient(),
                CreateDefaultSettings(),
                new FakeFfmpegToolManager { Available = true },
                new FixedDecoderFactory(videoDecoder),
                mirrorClient,
                new FixedAudioDecoderFactory(audioDecoder),
                new FixedAudioSinkFactory(audioSink));

            var validConfig = AudioStreamConfig.EncodeConfigPayload(
                new AudioStreamConfig(
                    Available: true,
                    Codec: AudioCodec.Aac,
                    Framing: AudioStreamConfig.AdtsFraming,
                    SampleRateHz: 48_000,
                    Channels: 2,
                    BitsPerSample: 16)).Value;

            var frames = new List<CleanMirrorFrameEventArgs>();
            sut.FrameReceived += (_, e) => frames.Add(e);

            mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
            {
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, validConfig), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.None, 16_666, new byte[] { 0, 0, 0, 1, 0x41 }), ct);

                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                return Result.Success();
            };

            var startRes = await sut.StartAsync("DEV_MIR");
            Assert.True(startRes.IsSuccess);

            await WaitUntilAsync(() => frames.Count >= 2 && sut.AudioStatus.State == MirrorAudioState.Unavailable);
            Assert.True(sut.IsActive);
            Assert.Equal(MirrorAudioState.Unavailable, sut.AudioStatus.State);
            Assert.True(audioSink.Disposed);
            Assert.Equal(0, audioDecoder.StartCount);

            await sut.StopAsync();
            Assert.False(sut.IsActive);
        }
    }

    [Fact]
    public async Task StartAsync_SlowAudioSink_DropsOverflowGracefullyWithoutStallingVideo()
    {
        var videoDecoder = new FakeDecoder();
        var audioDecoder = new FakeAudioDecoder([1234, -1234, 2345, -2345]);
        var firstWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var audioSink = new FakeAudioSink
        {
            WriteHookAsync = async (index, ct) =>
            {
                if (index == 0)
                {
                    firstWriteEntered.TrySetResult();
                    await releaseFirstWrite.Task.WaitAsync(ct);
                }
            },
        };
        var mirrorClient = new FakeMirrorSessionClient();

        await using var sut = new CleanMirrorService(
            new OnlineRegistry(),
            new FakeVerifier(),
            new FakePackageClient(),
            CreateDefaultSettings(),
            new FakeFfmpegToolManager { Available = true },
            new FixedDecoderFactory(videoDecoder),
            mirrorClient,
            new FixedAudioDecoderFactory(audioDecoder),
            new FixedAudioSinkFactory(audioSink));

        var validConfig = AudioStreamConfig.EncodeConfigPayload(
            new AudioStreamConfig(
                Available: true,
                Codec: AudioCodec.Aac,
                Framing: AudioStreamConfig.AdtsFraming,
                SampleRateHz: 48_000,
                Channels: 2,
                BitsPerSample: 16)).Value;

        var frames = new List<CleanMirrorFrameEventArgs>();
        sut.FrameReceived += (_, e) => frames.Add(e);

        mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
        {
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, validConfig), ct);

            // First audio packet enters blocked sink
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 20_000, new byte[] { 0xFF, 0xF1, 0x50, 0x80 }), ct);
            await firstWriteEntered.Task.WaitAsync(ct);

            // Burst 25 audio packets while sink is completely stalled
            for (var i = 1; i <= 25; i++)
            {
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 20_000 + i * 20_000L, new byte[] { 0xFF, 0xF1, 0x50, (byte)i }), ct);
            }

            // Final video frame MUST still arrive immediately even while sink remains blocked
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.None, 600_000, new byte[] { 0, 0, 0, 1, 0x41 }), ct);

            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Result.Success();
        };

        var started = await sut.StartAsync("DEV_MIR");
        Assert.True(started.IsSuccess);

        // Video frame 2 arrives while sink is still blocked on chunk 0
        await WaitUntilAsync(() => frames.Count >= 2);
        Assert.Equal(2, frames.Count);
        Assert.Equal(26, audioDecoder.FedPacketsCount);

        releaseFirstWrite.TrySetResult();
        await Task.Delay(50);
        Assert.InRange(audioSink.WrittenChunkCount, 1, 13);

        var stopTask = sut.StopAsync();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(sut.IsActive);
        Assert.True(audioDecoder.Disposed);
        Assert.True(audioSink.Disposed);
    }

    [Fact]
    public async Task StartAsync_IncludeAudioFalse_NeverInitializesAudioPipelineAndIgnoresUnexpectedAudioPackets()
    {
        var videoDecoder = new FakeDecoder();
        var audioDecoder = new FakeAudioDecoder([1000, -1000]);
        var audioSink = new FakeAudioSink();
        var decoderFactory = new CountingAudioDecoderFactory(audioDecoder);
        var sinkFactory = new CountingAudioSinkFactory(audioSink);
        var mirrorClient = new FakeMirrorSessionClient();

        await using var sut = new CleanMirrorService(
            new OnlineRegistry(),
            new FakeVerifier(),
            new FakePackageClient(),
            CreateDefaultSettings(),
            new FakeFfmpegToolManager { Available = true },
            new FixedDecoderFactory(videoDecoder),
            mirrorClient,
            decoderFactory,
            sinkFactory);

        var configBytes = AudioStreamConfig.EncodeConfigPayload(
            new AudioStreamConfig(
                Available: true,
                Codec: AudioCodec.Aac,
                Framing: AudioStreamConfig.AdtsFraming,
                SampleRateHz: 48_000,
                Channels: 2,
                BitsPerSample: 16)).Value;

        var frames = new List<CleanMirrorFrameEventArgs>();
        sut.FrameReceived += (_, e) => frames.Add(e);

        mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
        {
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, configBytes), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 20_000, new byte[] { 0xFF, 0xF1, 0x50, 0x80 }), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.None, 33_333, new byte[] { 0, 0, 0, 1, 0x41 }), ct);

            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Result.Success();
        };

        var started = await sut.StartAsync("DEV_MIR", new CleanMirrorStartOptions(IncludeAudio: false));
        Assert.True(started.IsSuccess, started.IsSuccess ? "" : started.Error.Message);

        await WaitUntilAsync(() => frames.Count >= 2);
        Assert.Equal(MirrorAudioState.Disabled, sut.AudioStatus.State);
        Assert.Equal(0, decoderFactory.CreateCalls);
        Assert.Equal(0, sinkFactory.CreateCalls);
        Assert.Equal(0, audioDecoder.FedPacketsCount);
        Assert.Equal(0, audioSink.WrittenChunkCount);

        await sut.StopAsync();
        Assert.False(sut.IsActive);
    }

    [Fact]
    public async Task SetAudioMutedAndSetAudioVolume_SupportsLiveUnmuteAndClampsOutOfRangeAndNaNValues()
    {
        var videoDecoder = new FakeDecoder();
        var audioDecoder = new FakeAudioDecoder([1000, -2000, 4000, -8000]);
        var audioSink = new FakeAudioSink();
        var mirrorClient = new FakeMirrorSessionClient();

        await using var sut = new CleanMirrorService(
            new OnlineRegistry(),
            new FakeVerifier(),
            new FakePackageClient(),
            CreateDefaultSettings(),
            new FakeFfmpegToolManager { Available = true },
            new FixedDecoderFactory(videoDecoder),
            mirrorClient,
            new FixedAudioDecoderFactory(audioDecoder),
            new FixedAudioSinkFactory(audioSink));

        var configBytes = AudioStreamConfig.EncodeConfigPayload(
            new AudioStreamConfig(
                Available: true,
                Codec: AudioCodec.Aac,
                Framing: AudioStreamConfig.AdtsFraming,
                SampleRateHz: 48_000,
                Channels: 2,
                BitsPerSample: 16)).Value;

        var packet2Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var packet3Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var packet4Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var packet5Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
        {
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, configBytes), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 20_000, new byte[] { 0xFF, 0xF1, 0x50, 0x01 }), ct);

            await packet2Gate.Task.WaitAsync(ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 40_000, new byte[] { 0xFF, 0xF1, 0x50, 0x02 }), ct);

            await packet3Gate.Task.WaitAsync(ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 60_000, new byte[] { 0xFF, 0xF1, 0x50, 0x03 }), ct);

            await packet4Gate.Task.WaitAsync(ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 80_000, new byte[] { 0xFF, 0xF1, 0x50, 0x04 }), ct);

            await packet5Gate.Task.WaitAsync(ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 100_000, new byte[] { 0xFF, 0xF1, 0x50, 0x05 }), ct);

            try { await endGate.Task.WaitAsync(ct); } catch (OperationCanceledException) { }
            return Result.Success();
        };

        var started = await sut.StartAsync("DEV_MIR");
        Assert.True(started.IsSuccess, started.IsSuccess ? "" : started.Error.Message);

        // Packet 1 writes at default 1.0 volume
        await WaitUntilAsync(() => audioSink.WrittenChunkCount >= 1);
        Assert.Equal([1000, -2000, 4000, -8000], MemoryMarshal.Cast<byte, short>(audioSink.GetChunkSnapshot(0)).ToArray());

        // Mute suppresses packet 2 sink write
        sut.SetAudioMuted(true);
        Assert.Equal(MirrorAudioState.Muted, sut.AudioStatus.State);
        packet2Gate.SetResult();
        await WaitUntilAsync(() => audioDecoder.FedPacketsCount >= 2);
        await Task.Delay(80);
        Assert.Equal(1, audioSink.WrittenChunkCount);

        // Live unmute resumes sink write on packet 3
        sut.SetAudioMuted(false);
        Assert.False(sut.IsAudioMuted);
        Assert.Equal(MirrorAudioState.Active, sut.AudioStatus.State);
        packet3Gate.SetResult();
        await WaitUntilAsync(() => audioSink.WrittenChunkCount >= 2);
        Assert.Equal([1000, -2000, 4000, -8000], MemoryMarshal.Cast<byte, short>(audioSink.GetChunkSnapshot(1)).ToArray());

        // Volume -0.5 clamps to 0.0 and suppresses packet 4 sink write
        sut.SetAudioVolume(-0.5f);
        Assert.Equal(0.0f, sut.AudioVolume);
        Assert.Equal(0.0f, sut.AudioStatus.Volume);
        packet4Gate.SetResult();
        await WaitUntilAsync(() => audioDecoder.FedPacketsCount >= 4);
        await Task.Delay(80);
        Assert.Equal(2, audioSink.WrittenChunkCount);

        // Non-zero intermediate then NaN clamps to 0.0, then 1.5 clamps to 1.0 and resumes full-scale PCM on packet 5
        sut.SetAudioVolume(0.4f);
        Assert.Equal(0.4f, sut.AudioVolume, 3);
        sut.SetAudioVolume(float.NaN);
        Assert.Equal(0.0f, sut.AudioVolume);
        Assert.Equal(0.0f, sut.AudioStatus.Volume);

        sut.SetAudioVolume(1.5f);
        Assert.Equal(1.0f, sut.AudioVolume);
        Assert.Equal(1.0f, sut.AudioStatus.Volume);
        packet5Gate.SetResult();
        await WaitUntilAsync(() => audioSink.WrittenChunkCount >= 3);
        Assert.Equal([1000, -2000, 4000, -8000], MemoryMarshal.Cast<byte, short>(audioSink.GetChunkSnapshot(2)).ToArray());

        endGate.TrySetResult();
        await sut.StopAsync();
    }

    [Fact]
    public async Task StartAsync_MalformedAudioConfigOrMidStreamDecoderFailure_DegradesAudioNonFatallyWhileVideoContinues()
    {
        // Sub-case A: Malformed JSON audio config packet degrades audio non-fatally while video continues
        {
            var videoDecoder = new FakeDecoder();
            var audioDecoder = new FakeAudioDecoder([100, 200]);
            var audioSink = new FakeAudioSink();
            var mirrorClient = new FakeMirrorSessionClient();

            await using var sut = new CleanMirrorService(
                new OnlineRegistry(),
                new FakeVerifier(),
                new FakePackageClient(),
                CreateDefaultSettings(),
                new FakeFfmpegToolManager { Available = true },
                new FixedDecoderFactory(videoDecoder),
                mirrorClient,
                new FixedAudioDecoderFactory(audioDecoder),
                new FixedAudioSinkFactory(audioSink));

            var frames = new List<CleanMirrorFrameEventArgs>();
            sut.FrameReceived += (_, e) => frames.Add(e);

            mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
            {
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, "{not-json"u8.ToArray()), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.None, 16_666, new byte[] { 0, 0, 0, 1, 0x41 }), ct);

                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                return Result.Success();
            };

            var startRes = await sut.StartAsync("DEV_MIR");
            Assert.True(startRes.IsSuccess, startRes.IsSuccess ? "" : startRes.Error.Message);

            await WaitUntilAsync(() => frames.Count >= 2 && sut.AudioStatus.State == MirrorAudioState.Unavailable);
            Assert.True(sut.IsActive);
            Assert.Equal(MirrorAudioState.Unavailable, sut.AudioStatus.State);
            Assert.False(sut.AudioStatus.IsAudioActive);
            Assert.Equal(0, audioDecoder.StartCount);
            Assert.False(audioSink.Started);

            await sut.StopAsync();
            Assert.False(sut.IsActive);
        }

        // Sub-case B: Mid-stream audio decoder failure disposes audio pipeline, redacts secrets, and keeps video alive
        {
            var videoDecoder = new FakeDecoder();
            var audioDecoder = new FakeAudioDecoder([1000, -1000])
            {
                FeedResultSelector = callIndex => callIndex >= 2
                    ? Result.Failure(ErrorCode.CommandFailed, "ffmpeg crashed on DEV_MIR bearer secret_tok_99")
                    : Result.Success(),
            };
            var audioSink = new FakeAudioSink();
            var mirrorClient = new FakeMirrorSessionClient();

            await using var sut = new CleanMirrorService(
                new OnlineRegistry(),
                new FakeVerifier(),
                new FakePackageClient(),
                CreateDefaultSettings(),
                new FakeFfmpegToolManager { Available = true },
                new FixedDecoderFactory(videoDecoder),
                mirrorClient,
                new FixedAudioDecoderFactory(audioDecoder),
                new FixedAudioSinkFactory(audioSink));

            var configBytes = AudioStreamConfig.EncodeConfigPayload(
                new AudioStreamConfig(
                    Available: true,
                    Codec: AudioCodec.Aac,
                    Framing: AudioStreamConfig.AdtsFraming,
                    SampleRateHz: 48_000,
                    Channels: 2,
                    BitsPerSample: 16)).Value;

            var frames = new List<CleanMirrorFrameEventArgs>();
            var endedMessages = new List<string>();
            sut.FrameReceived += (_, e) => frames.Add(e);
            sut.SessionEnded += (_, msg) => endedMessages.Add(msg);

            var packet2Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
            {
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.ConfigPacket, 0, configBytes), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 20_000, new byte[] { 0xFF, 0xF1, 0x50, 0x01 }), ct);

                await packet2Gate.Task.WaitAsync(ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Audio, MirrorMediaFlags.None, 40_000, new byte[] { 0xFF, 0xF1, 0x50, 0x02 }), ct);
                await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.None, 50_000, new byte[] { 0, 0, 0, 1, 0x41 }), ct);

                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                return Result.Success();
            };

            var startRes = await sut.StartAsync("DEV_MIR");
            Assert.True(startRes.IsSuccess, startRes.IsSuccess ? "" : startRes.Error.Message);

            await WaitUntilAsync(() => audioSink.WrittenChunkCount >= 1 && sut.AudioStatus.State == MirrorAudioState.Active);

            packet2Gate.SetResult();
            await WaitUntilAsync(() =>
                frames.Count >= 2
                && sut.AudioStatus.State == MirrorAudioState.Unavailable
                && audioDecoder.Disposed
                && audioSink.Disposed);

            Assert.True(sut.IsActive);
            Assert.Equal(MirrorAudioState.Unavailable, sut.AudioStatus.State);
            Assert.True(audioDecoder.Disposed);
            Assert.True(audioSink.Disposed);
            Assert.DoesNotContain("DEV_MIR", sut.AudioStatus.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("secret_tok_99", sut.AudioStatus.Description, StringComparison.Ordinal);

            await sut.StopAsync();
            Assert.False(sut.IsActive);
            var ended = Assert.Single(endedMessages);
            Assert.Contains(SerialMasker.Mask("DEV_MIR"), ended, StringComparison.Ordinal);
            Assert.DoesNotContain("DEV_MIR", ended, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CleanMirrorService_RecordsPrimesConfigPacketDegradesSafelyAndAutoStopsOnSessionEnd()
    {
        var mirrorClient = new FakeMirrorSessionClient();
        var decoder = new FakeDecoder();
        var recorder = new FakeVideoRecorder();
        var ffmpeg = new FakeFfmpegToolManager { Available = true };
        var registry = new OnlineRegistry();
        var settings = CreateDefaultSettings();

        await using var sut = new CleanMirrorService(
            registry,
            new FakeVerifier(),
            new FakePackageClient(),
            settings,
            ffmpeg,
            new FixedDecoderFactory(decoder),
            mirrorClient,
            videoRecorderFactory: new FixedVideoRecorderFactory(recorder));

        var statuses = new List<MirrorRecordingStatus>();
        sut.RecordingStatusChanged += (_, s) => statuses.Add(s);

        // Cannot record when session is idle
        var recOutPath = Path.Combine(Path.GetTempPath(), $"droidforge-rec-{Guid.NewGuid():N}.mp4");
        var idleRec = await sut.StartRecordingAsync(recOutPath);
        Assert.False(idleRec.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, idleRec.Error.Code);

        var configBytes = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x42 };
        var idrBytes = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88 };
        var pFrameBytes = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x41, 0x9A };
        var pFrameGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialPacketsPumped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
        {
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.ConfigPacket, 0, configBytes), ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 1000, idrBytes), ct);
            initialPacketsPumped.TrySetResult();
            await pFrameGate.Task.WaitAsync(ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.None, 2000, pFrameBytes), ct);
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Result.Success();
        };

        var startRes = await sut.StartAsync("DEV_MIR");
        Assert.True(startRes.IsSuccess);
        await WaitUntilAsync(() => mirrorClient.LastSession is not null);
        await initialPacketsPumped.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Disallowed extension is rejected before starting recorder
        var badExt = await sut.StartRecordingAsync(Path.Combine(Path.GetTempPath(), "bad.avi"));
        Assert.False(badExt.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badExt.Error.Code);

        // Start recording mid-stream: primes cached config packet immediately
        var recStart = await sut.StartRecordingAsync(recOutPath);
        Assert.True(recStart.IsSuccess, recStart.IsSuccess ? "" : recStart.Error.Message);
        Assert.True(sut.IsRecording);
        Assert.Equal(recOutPath, sut.ActiveRecordingPath);
        Assert.Contains(recorder.FedPackets, p => p.SequenceEqual(configBytes));

        pFrameGate.SetResult();
        await WaitUntilAsync(() => recorder.FedPackets.Any(p => p.SequenceEqual(pFrameBytes)));

        var recStop = await sut.StopRecordingAsync();
        Assert.True(recStop.IsSuccess);
        Assert.False(sut.IsRecording);
        Assert.Equal(recOutPath, recStop.Value.OutputPath);
        Assert.Contains(statuses, s => s.State == MirrorRecordingState.Recording);
        Assert.Contains(statuses, s => s.State == MirrorRecordingState.Stopped);

        // Error inside FeedEncodedPacketAsync fails recording non-fatally while session remains active
        var recorder2 = new FakeVideoRecorder { FailNextFeed = true };
        await using var sut2 = new CleanMirrorService(
            registry,
            new FakeVerifier(),
            new FakePackageClient(),
            settings,
            ffmpeg,
            new FixedDecoderFactory(new FakeDecoder()),
            mirrorClient,
            videoRecorderFactory: new FixedVideoRecorderFactory(recorder2));

        var pGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mirrorClient.PacketStreamHandler = async (onPacket, ct) =>
        {
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, idrBytes), ct);
            await pGate2.Task.WaitAsync(ct);
            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.None, 3000, pFrameBytes), ct);
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Result.Success();
        };

        var errStatuses = new List<MirrorRecordingStatus>();
        sut2.RecordingStatusChanged += (_, s) => errStatuses.Add(s);
        await sut2.StartAsync("DEV_MIR");
        await sut2.StartRecordingAsync(Path.Combine(Path.GetTempPath(), $"droidforge-rec2-{Guid.NewGuid():N}.mkv"));
        pGate2.SetResult();
        await WaitUntilAsync(() => errStatuses.Any(s => s.State == MirrorRecordingState.Error));
        Assert.True(sut2.IsActive);
        Assert.False(sut2.IsRecording);
        await sut2.StopAsync();
    }

    [Fact]
    public async Task StartAsync_RespectsSocketCoordinatorConflict_AndPropagatesVideoDecoderFeedFailure()
    {
        var coordinator = new MirrorSocketCoordinator();
        Assert.True(coordinator.TryAcquire("DEV_MIR", "Multi-Device Grid", out _));

        var registry = new OnlineRegistry();
        var verifier = new FakeVerifier();
        var pkgClient = new FakePackageClient();
        var settings = CreateDefaultSettings();
        var ffmpeg = new FakeFfmpegToolManager { Available = true };
        var decoder = new FakeDecoder();
        var mirrorClient = new FakeMirrorSessionClient();

        await using var sut = new CleanMirrorService(
            registry,
            verifier,
            pkgClient,
            settings,
            ffmpeg,
            new FixedDecoderFactory(decoder),
            mirrorClient,
            socketCoordinator: coordinator);

        var conflict = await sut.StartAsync("DEV_MIR");
        Assert.False(conflict.IsSuccess);
        Assert.Equal(ErrorCode.OperationConflict, conflict.Error.Code);

        // Once released, Single Mirror acquires lock, and mid-stream FeedEncodedPacketAsync failure ends session cleanly + releases lock
        coordinator.Release("DEV_MIR", "Multi-Device Grid");
        decoder.NextFeedResult = Result.Failure(ErrorCode.CommandFailed, "FFmpeg decoder exited with code 1.");

        var endedReason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.SessionEnded += (_, reason) => endedReason.TrySetResult(reason);

        var started = await sut.StartAsync("DEV_MIR");
        Assert.True(started.IsSuccess, started.IsSuccess ? "" : started.Error.Message);

        var reasonText = await endedReason.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("FFmpeg decoder exited with code 1", reasonText, StringComparison.Ordinal);
        Assert.False(sut.IsActive);

        // Socket lock was released when session terminated
        Assert.True(coordinator.TryAcquire("DEV_MIR", "Multi-Device Grid", out _));
        coordinator.Release("DEV_MIR", "Multi-Device Grid");
    }

    private static FakeSettingsService CreateDefaultSettings() => new()
    {
        Current = new AppSettings
        {
            CompanionProfile = new CompanionHelperProfile
            {
                DisplayName = "DroidForge Companion",
                PackageName = "com.droidforge.companion",
                ExpectedSignerSha256 = SampleSha256,
            },
        },
    };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(condition(), $"Condition was not met within {timeoutMs} ms.");
    }

    private sealed class OnlineRegistry : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = "DEV_MIR",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        public IReadOnlyList<AndroidDevice> Devices => [_device];
        public AndroidDevice? SelectedDevice => _device;
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakeVerifier : ICompanionVerificationService
    {
        public CompanionVerificationState NextState { get; set; } = CompanionVerificationState.Verified;
        public Task<Result<CompanionVerificationResult>> InspectCompanionAsync(string serial, CompanionHelperProfile? profile, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(NextState, CompanionVerificationSource.DumpsysSignatures, "Verify", [])));
    }

    private sealed class FakePackageClient : IAdbPackageClient
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(DeviceSerial serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails { PackageName = packageName, BaseApkPath = "/data/app/com.droidforge.companion/base.apk" }));
        public Task<Result<string>> InstallApkAsync(DeviceSerial serial, string localApkPath, ApkInstallOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> InstallSplitApksAsync(DeviceSerial serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> UninstallPackageAsync(DeviceSerial serial, AndroidPackageName packageName, bool keepData = false, bool forCurrentUserOnly = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> SetPackageEnabledAsync(DeviceSerial serial, AndroidPackageName packageName, bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> ForceStopPackageAsync(DeviceSerial serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings Current { get; set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class FakeFfmpegToolManager : IFfmpegToolManager
    {
        public bool Available { get; set; }
        public string InstallDirectory => "/tmp/ffmpeg";
        public FfmpegStatusInfo DetectInstalled() => Available ? new(true, "/usr/bin/ffmpeg", "Test FFmpeg") : new(false, null, "Not installed");
        public Task<Result<FfmpegStatusInfo>> DownloadAndInstallAsync(bool lgplLicenseAccepted, FfmpegReleaseDescriptor release, IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Success(new(true, "/usr/bin/ffmpeg", "Installed")));
    }

    private sealed class FixedDecoderFactory(FakeDecoder decoder) : IMirrorVideoDecoderFactory
    {
        public IMirrorVideoDecoder Create() => decoder;
    }

    private sealed class FixedVideoRecorderFactory(FakeVideoRecorder recorder) : IMirrorVideoRecorderFactory
    {
        public IMirrorVideoRecorder Create() => recorder;
    }

    private sealed class FakeVideoRecorder : IMirrorVideoRecorder
    {
        public List<byte[]> FedPackets { get; } = [];
        public bool FailNextFeed { get; set; }
        public bool IsRecording { get; private set; }
        public string? OutputFilePath { get; private set; }
        public long BytesWritten { get; private set; }
        public long PacketsWritten { get; private set; }

        public Task<Result> StartAsync(string ffmpegExecutablePath, string codec, string outputFilePath, CancellationToken cancellationToken = default)
        {
            OutputFilePath = outputFilePath;
            IsRecording = true;
            return Task.FromResult(Result.Success());
        }

        public Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken = default)
        {
            if (FailNextFeed)
            {
                return Task.FromResult(Result.Failure(ErrorCode.CommandFailed, "Simulated broken FFmpeg muxer pipe for DEV_MIR"));
            }

            FedPackets.Add(encodedBytes.ToArray());
            BytesWritten += encodedBytes.Length;
            PacketsWritten++;
            return Task.FromResult(Result.Success());
        }

        public Task<Result<MirrorRecordingResult>> StopAsync(CancellationToken cancellationToken = default)
        {
            IsRecording = false;
            return Task.FromResult(Result<MirrorRecordingResult>.Success(new MirrorRecordingResult(OutputFilePath ?? string.Empty, BytesWritten, PacketsWritten)));
        }

        public ValueTask DisposeAsync()
        {
            IsRecording = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeDecoder : IMirrorVideoDecoder
    {
        private Func<DecodedVideoFrame, ValueTask>? _callback;
        public bool Disposed { get; private set; }
        public Result? NextFeedResult { get; set; }

        public Task<Result> StartAsync(string ffmpegExecutablePath, string codec, Func<DecodedVideoFrame, ValueTask> onFrameDecoded, CancellationToken cancellationToken = default)
        {
            _callback = onFrameDecoded;
            return Task.FromResult(Result.Success());
        }

        public async Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken = default)
        {
            if (NextFeedResult is { IsSuccess: false } failure)
            {
                return failure;
            }

            if (_callback is not null)
            {
                await _callback(new DecodedVideoFrame(1080, 1920, 4320, new byte[1080 * 1920 * 4]));
            }

            return Result.Success();
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingAudioDecoderFactory(FakeAudioDecoder decoder) : IMirrorAudioDecoderFactory
    {
        public int CreateCalls { get; private set; }

        public IMirrorAudioDecoder Create()
        {
            CreateCalls++;
            return decoder;
        }
    }

    private sealed class FixedAudioDecoderFactory(FakeAudioDecoder decoder) : IMirrorAudioDecoderFactory
    {
        public IMirrorAudioDecoder Create() => decoder;
    }

    private sealed class FakeAudioDecoder(short[] pcmSamplesPerPacket) : IMirrorAudioDecoder
    {
        private Func<DecodedAudioChunk, ValueTask>? _callback;
        private int _fedPacketsCount;

        public Func<int, Result>? FeedResultSelector { get; set; }
        public int StartCount { get; private set; }
        public int FedPacketsCount => Volatile.Read(ref _fedPacketsCount);
        public bool Disposed { get; private set; }

        public Task<Result> StartAsync(
            string ffmpegExecutablePath,
            AudioStreamConfig streamConfig,
            Func<DecodedAudioChunk, ValueTask> onAudioDecoded,
            CancellationToken cancellationToken = default)
        {
            StartCount++;
            _callback = onAudioDecoded;
            return Task.FromResult(Result.Success());
        }

        public async Task<Result> FeedEncodedPacketAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken = default)
        {
            var callNumber = Interlocked.Increment(ref _fedPacketsCount);
            if (FeedResultSelector is not null)
            {
                var selected = FeedResultSelector(callNumber);
                if (!selected.IsSuccess)
                {
                    return selected;
                }
            }

            if (_callback is not null)
            {
                var bytes = MemoryMarshal.AsBytes(pcmSamplesPerPacket.AsSpan()).ToArray();
                await _callback(new DecodedAudioChunk(48_000, 2, 16, bytes));
            }

            return Result.Success();
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingAudioSinkFactory(FakeAudioSink sink) : IMirrorAudioSinkFactory
    {
        public int CreateCalls { get; private set; }

        public IMirrorAudioSink CreateForCurrentPlatform()
        {
            CreateCalls++;
            return sink;
        }
    }

    private sealed class FixedAudioSinkFactory(FakeAudioSink sink) : IMirrorAudioSinkFactory
    {
        public IMirrorAudioSink CreateForCurrentPlatform() => sink;
    }

    private sealed class FakeAudioSink : IMirrorAudioSink
    {
        private readonly Lock _chunksLock = new();
        private readonly List<byte[]> _writtenChunks = [];

        public Result StartResult { get; set; } = Result.Success();
        public Func<int, CancellationToken, Task>? WriteHookAsync { get; set; }
        public bool Started { get; private set; }
        public int StartedSampleRateHz { get; private set; }
        public int StartedChannels { get; private set; }
        public int StartedBitsPerSample { get; private set; }
        public bool Stopped { get; private set; }
        public bool Disposed { get; private set; }

        public bool IsAudioOutputActive => Started && !Stopped && !Disposed;
        public string MechanismDescription => "Fake Test Sink";

        public int WrittenChunkCount
        {
            get
            {
                lock (_chunksLock)
                {
                    return _writtenChunks.Count;
                }
            }
        }

        public byte[] GetChunkSnapshot(int index)
        {
            lock (_chunksLock)
            {
                return [.. _writtenChunks[index]];
            }
        }

        public Task<Result> StartAsync(int sampleRateHz, int channels, int bitsPerSample, CancellationToken cancellationToken = default)
        {
            if (!StartResult.IsSuccess)
            {
                return Task.FromResult(StartResult);
            }

            Started = true;
            StartedSampleRateHz = sampleRateHz;
            StartedChannels = channels;
            StartedBitsPerSample = bitsPerSample;
            return Task.FromResult(Result.Success());
        }

        public async ValueTask<Result> WritePcmAsync(ReadOnlyMemory<byte> pcmBytes, CancellationToken cancellationToken = default)
        {
            int index;
            lock (_chunksLock)
            {
                index = _writtenChunks.Count;
                _writtenChunks.Add(pcmBytes.ToArray());
            }

            if (WriteHookAsync is not null)
            {
                await WriteHookAsync(index, cancellationToken);
            }

            return Result.Success();
        }

        public Task StopAsync()
        {
            Stopped = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeMirrorSessionClient : IMirrorSessionClient
    {
        public FakeMirrorSession? LastSession { get; private set; }
        public Func<Func<MirrorMediaPacket, CancellationToken, ValueTask>, CancellationToken, Task<Result>>? PacketStreamHandler { get; set; }

        public Task<Result<IMirrorSession>> OpenSessionAsync(DeviceSerial serial, string baseApkPath, CompanionToken token, CleanMirrorStartOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastSession = new FakeMirrorSession(serial, PacketStreamHandler);
            return Task.FromResult<Result<IMirrorSession>>(Result<IMirrorSession>.Success(LastSession));
        }
    }

    private sealed class FakeMirrorSession(
        DeviceSerial serial,
        Func<Func<MirrorMediaPacket, CancellationToken, ValueTask>, CancellationToken, Task<Result>>? handler) : IMirrorSession
    {
        public DeviceSerial DeviceSerial { get; } = serial;
        public int LocalForwardPort => 55511;
        public List<MirrorControlMessage> SentControls { get; } = [];
        public bool Disposed { get; private set; }

        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default)
        {
            SentControls.Add(message);
            return Task.FromResult(Result.Success());
        }

        public async Task<Result> ReadMediaPacketsAsync(Func<MirrorMediaPacket, CancellationToken, ValueTask> onPacket, CancellationToken cancellationToken = default)
        {
            if (handler is not null)
            {
                return await handler(onPacket, cancellationToken);
            }

            await onPacket(new MirrorMediaPacket(MirrorMediaKind.Video, MirrorMediaFlags.KeyFrame, 0, new byte[] { 0, 0, 0, 1, 0x65 }), cancellationToken);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            return Result.Success();
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
