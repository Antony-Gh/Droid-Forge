using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Protocols;
using DroidForge.Infrastructure.Mirror;
using DroidForge.Infrastructure.Processes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class FfmpegPipeAudioDecoderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dummyFfmpegPath;

    public FfmpegPipeAudioDecoderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"droidforge-audio-decoder-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dummyFfmpegPath = Path.Combine(_tempDir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        File.WriteAllBytes(_dummyFfmpegPath, []);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ffmpeg.exe")]
    [InlineData("tools/ffmpeg")]
    public async Task StartAsync_RejectsEmptyOrRelativeFfmpegPath(string ffmpegPath)
    {
        await using var decoder = CreateDecoder();
        var config = CreateValidAacConfig();

        var result = await decoder.StartAsync(ffmpegPath, config, _ => ValueTask.CompletedTask);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, result.Error.Code);
    }

    [Fact]
    public async Task StartAsync_RejectsMissingAndNulFfmpegPaths()
    {
        await using var decoder = CreateDecoder();
        var config = CreateValidAacConfig();

        var missingResult = await decoder.StartAsync(
            Path.Combine(_tempDir, "does-not-exist-ffmpeg.exe"),
            config,
            _ => ValueTask.CompletedTask);
        Assert.False(missingResult.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, missingResult.Error.Code);

        var nulResult = await decoder.StartAsync(
            _dummyFfmpegPath + "\0extra",
            config,
            _ => ValueTask.CompletedTask);
        Assert.False(nulResult.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, nulResult.Error.Code);
    }

    [Fact]
    public async Task StartAsync_RejectsUnavailableOrUnsupportedAudioStreamConfigs()
    {
        await using var decoder = CreateDecoder();

        var unavailable = new AudioStreamConfig(
            Available: false,
            Codec: AudioCodec.Aac,
            Framing: AudioStreamConfig.AdtsFraming,
            SampleRateHz: 48_000,
            Channels: 2,
            BitsPerSample: 16,
            Reason: "Permission denied");

        var unavailableRes = await decoder.StartAsync(_dummyFfmpegPath, unavailable, _ => ValueTask.CompletedTask);
        Assert.False(unavailableRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, unavailableRes.Error.Code);

        var opusConfig = new AudioStreamConfig(
            Available: true,
            Codec: AudioCodec.Opus,
            Framing: AudioStreamConfig.RawFraming,
            SampleRateHz: 48_000,
            Channels: 2,
            BitsPerSample: 16);

        var opusRes = await decoder.StartAsync(_dummyFfmpegPath, opusConfig, _ => ValueTask.CompletedTask);
        Assert.False(opusRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, opusRes.Error.Code);

        var nonAdtsAac = new AudioStreamConfig(
            Available: true,
            Codec: AudioCodec.Aac,
            Framing: AudioStreamConfig.RawFraming,
            SampleRateHz: 48_000,
            Channels: 2,
            BitsPerSample: 16);

        var nonAdtsRes = await decoder.StartAsync(_dummyFfmpegPath, nonAdtsAac, _ => ValueTask.CompletedTask);
        Assert.False(nonAdtsRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, nonAdtsRes.Error.Code);
    }

    [Fact]
    public async Task StartAsync_ReturnsToolStartFailedForInvalidExecutableWithoutLeavingDirtyState()
    {
        await using var decoder = CreateDecoder();
        var config = CreateValidAacConfig();

        var first = await decoder.StartAsync(_dummyFfmpegPath, config, _ => ValueTask.CompletedTask);
        Assert.False(first.IsSuccess);
        Assert.Equal(ErrorCode.ToolStartFailed, first.Error.Code);

        var second = await decoder.StartAsync(_dummyFfmpegPath, config, _ => ValueTask.CompletedTask);
        Assert.False(second.IsSuccess);
        Assert.Equal(ErrorCode.ToolStartFailed, second.Error.Code);
    }

    [Fact]
    public async Task FeedEncodedPacketAsync_AndStartAsync_ReturnCancelledBeforeStartOrAfterDispose()
    {
        var decoder = CreateDecoder();

        var beforeStartNonEmpty = await decoder.FeedEncodedPacketAsync(new byte[] { 0xFF, 0xF1, 0x50, 0x80 });
        Assert.False(beforeStartNonEmpty.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, beforeStartNonEmpty.Error.Code);

        var beforeStartEmpty = await decoder.FeedEncodedPacketAsync(ReadOnlyMemory<byte>.Empty);
        Assert.False(beforeStartEmpty.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, beforeStartEmpty.Error.Code);

        await decoder.DisposeAsync();
        await decoder.DisposeAsync(); // Idempotent double-dispose

        var afterDisposeFeed = await decoder.FeedEncodedPacketAsync(new byte[] { 0xFF, 0xF1 });
        Assert.False(afterDisposeFeed.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, afterDisposeFeed.Error.Code);

        var afterDisposeStart = await decoder.StartAsync(_dummyFfmpegPath, CreateValidAacConfig(), _ => ValueTask.CompletedTask);
        Assert.False(afterDisposeStart.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, afterDisposeStart.Error.Code);
    }

    [Fact]
    public void BuildFfmpegArguments_ProducesCanonicalLowDelayAacToS16LePipeArgsWithoutShellCommands()
    {
        var args = FfmpegPipeAudioDecoder.BuildFfmpegArguments(CreateValidAacConfig());

        string[] expected =
        [
            "-hide_banner",
            "-loglevel", "error",
            "-fflags", "nobuffer",
            "-flags", "low_delay",
            "-probesize", "32",
            "-analyzeduration", "0",
            "-f", "aac",
            "-i", "pipe:0",
            "-vn",
            "-sn",
            "-dn",
            "-f", "s16le",
            "-acodec", "pcm_s16le",
            "-ar", "48000",
            "-ac", "2",
            "pipe:1",
        ];

        Assert.Equal(expected, args);

        string[] forbiddenTokens = ["cmd", "cmd.exe", "sh", "bash", "pwsh", "powershell", "&&", "||", ";", "|", ">"];
        foreach (var arg in args)
        {
            foreach (var forbidden in forbiddenTokens)
            {
                Assert.DoesNotContain(forbidden, arg, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Throws<NotSupportedException>(() =>
            FfmpegPipeAudioDecoder.BuildFfmpegArguments(new AudioStreamConfig(
                Available: true,
                Codec: AudioCodec.Opus,
                Framing: AudioStreamConfig.RawFraming,
                SampleRateHz: 48_000,
                Channels: 2,
                BitsPerSample: 16)));
    }

    [Theory]
    [InlineData(FfmpegPipeAudioDecoder.DefaultChunkFrames)]
    [InlineData(3)]
    public async Task ReadPcmStreamAsync_Maintains4ByteAlignmentAcrossFragmentedReadsAndDiscardsIncompleteEofBytes(int chunkFrames)
    {
        const int alignedByteCount = 9_600;
        const int trailingIncompleteBytes = 2;
        var inputBytes = new byte[alignedByteCount + trailingIncompleteBytes];
        for (var i = 0; i < inputBytes.Length; i++)
        {
            inputBytes[i] = unchecked((byte)((i * 37 + 13) & 0xFF));
        }

        await using var stream = new TrickleReadStream(inputBytes, [1, 3, 5, 7]);
        var emittedChunks = new List<DecodedAudioChunk>();

        await FfmpegPipeAudioDecoder.ReadPcmStreamAsync(
            stream,
            FfmpegPipeAudioDecoder.OutputSampleRateHz,
            FfmpegPipeAudioDecoder.OutputChannels,
            FfmpegPipeAudioDecoder.OutputBitsPerSample,
            chunk =>
            {
                emittedChunks.Add(chunk);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None,
            chunkFrames);

        Assert.NotEmpty(emittedChunks);
        foreach (var chunk in emittedChunks)
        {
            Assert.Equal(48_000, chunk.SampleRateHz);
            Assert.Equal(2, chunk.Channels);
            Assert.Equal(16, chunk.BitsPerSample);
            Assert.True(chunk.PcmBytes.Length > 0);
            Assert.Equal(0, chunk.PcmBytes.Length % 4);
        }

        using var reassembled = new MemoryStream(alignedByteCount);
        foreach (var chunk in emittedChunks)
        {
            reassembled.Write(chunk.PcmBytes.Span);
        }

        var actualBytes = reassembled.ToArray();
        Assert.Equal(alignedByteCount, actualBytes.Length);
        Assert.Equal(inputBytes.AsSpan(0, alignedByteCount).ToArray(), actualBytes);
    }

    [Fact]
    public async Task ReadPcmStreamAsync_StopsCleanlyWhenCancelled()
    {
        await using var blockingStream = new BlockingReadStream();
        using var cts = new CancellationTokenSource();
        var chunks = 0;

        var readTask = FfmpegPipeAudioDecoder.ReadPcmStreamAsync(
            blockingStream,
            FfmpegPipeAudioDecoder.OutputSampleRateHz,
            FfmpegPipeAudioDecoder.OutputChannels,
            FfmpegPipeAudioDecoder.OutputBitsPerSample,
            _ =>
            {
                Interlocked.Increment(ref chunks);
                return ValueTask.CompletedTask;
            },
            cts.Token);

        await blockingStream.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        await readTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, chunks);
    }

    [Fact]
    public async Task ReadPcmStreamAsync_ValidatesParameters()
    {
        await using var stream = new MemoryStream([]);

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            FfmpegPipeAudioDecoder.ReadPcmStreamAsync(null!, 48_000, 2, 16, _ => ValueTask.CompletedTask, CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            FfmpegPipeAudioDecoder.ReadPcmStreamAsync(stream, 48_000, 2, 16, null!, CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            FfmpegPipeAudioDecoder.ReadPcmStreamAsync(stream, 0, 2, 16, _ => ValueTask.CompletedTask, CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            FfmpegPipeAudioDecoder.ReadPcmStreamAsync(stream, 48_000, 0, 16, _ => ValueTask.CompletedTask, CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            FfmpegPipeAudioDecoder.ReadPcmStreamAsync(stream, 48_000, 2, 12, _ => ValueTask.CompletedTask, CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            FfmpegPipeAudioDecoder.ReadPcmStreamAsync(stream, 48_000, 2, 16, _ => ValueTask.CompletedTask, CancellationToken.None, chunkFrames: 0));
    }

    [Fact]
    public async Task FfmpegPipeAudioDecoderFactory_CreatesWorkingDecoderAndDisposesCleanly()
    {
        Assert.Throws<ArgumentNullException>(() => new FfmpegPipeAudioDecoderFactory(null!));

        await using var registry = new ChildProcessRegistry(NullLogger<ChildProcessRegistry>.Instance);
        var factory = new FfmpegPipeAudioDecoderFactory(NullLoggerFactory.Instance, registry);

        var decoder = factory.Create();
        Assert.IsType<FfmpegPipeAudioDecoder>(decoder);

        var feedBeforeStart = await decoder.FeedEncodedPacketAsync(new byte[] { 1, 2, 3, 4 });
        Assert.False(feedBeforeStart.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, feedBeforeStart.Error.Code);

        await Task.WhenAll(
            decoder.DisposeAsync().AsTask(),
            decoder.DisposeAsync().AsTask(),
            decoder.FeedEncodedPacketAsync(new byte[] { 5, 6, 7, 8 }));
    }

    private static FfmpegPipeAudioDecoder CreateDecoder(IChildProcessRegistry? registry = null) =>
        new(NullLogger<FfmpegPipeAudioDecoder>.Instance, registry);

    private static AudioStreamConfig CreateValidAacConfig() =>
        new(
            Available: true,
            Codec: AudioCodec.Aac,
            Framing: AudioStreamConfig.AdtsFraming,
            SampleRateHz: 48_000,
            Channels: 2,
            BitsPerSample: 16);

    private sealed class TrickleReadStream(byte[] data, int[] sliceSizes) : Stream
    {
        private int _offset;
        private int _sliceIndex;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset >= data.Length || buffer.IsEmpty)
            {
                return ValueTask.FromResult(0);
            }

            var maxSlice = sliceSizes[_sliceIndex % sliceSizes.Length];
            _sliceIndex++;
            var count = Math.Min(Math.Min(maxSlice, buffer.Length), data.Length - _offset);
            data.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingReadStream : Stream
    {
        private readonly TaskCompletionSource _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReadStarted => _readStarted.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _readStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
