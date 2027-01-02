using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Mirror;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class FfmpegMirrorDecoderTests : IDisposable
{
    private readonly string _tempDir;

    public FfmpegMirrorDecoderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"droidforge-ffmpeg-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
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

    [Fact]
    public async Task FfmpegToolManager_EnforcesLicenseSha256ZipSlipAndInstallsCleanly()
    {
        var platform = new TempPlatformService(_tempDir);
        var exeName = platform.GetExecutableFileName("ffmpeg");
        var zipBytes = CreateZip([($"ffmpeg-7.1/bin/{exeName}", "MOCK-LGPL-FFMPEG"u8.ToArray())]);
        var sha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();

        var handler = new StubHttpHandler(zipBytes);
        using var mgr = new FfmpegToolManager(platform, NullLogger<FfmpegToolManager>.Instance, handler);

        Assert.False(mgr.DetectInstalled().IsAvailable);

        var release = new FfmpegReleaseDescriptor("7.1-lgpl", "https://example.invalid/ffmpeg.zip", sha, "LGPL-2.1");

        // License rejected
        var declined = await mgr.DownloadAndInstallAsync(lgplLicenseAccepted: false, release);
        Assert.False(declined.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declined.Error.Code);

        // HTTP scheme rejected
        var badUrl = await mgr.DownloadAndInstallAsync(true, release with { DownloadUrl = "http://example.invalid/ffmpeg.zip" });
        Assert.False(badUrl.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badUrl.Error.Code);

        // Wrong SHA-256 rejected without creating target install dir
        var badSha = await mgr.DownloadAndInstallAsync(true, release with { Sha256Hex = new string('0', 64) });
        Assert.False(badSha.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, badSha.Error.Code);
        Assert.False(Directory.Exists(mgr.InstallDirectory));

        // Zip-slip rejected
        handler.Payload = CreateZip([("../../evil.txt", "bad"u8.ToArray())]);
        var badZipSha = Convert.ToHexString(SHA256.HashData(handler.Payload)).ToLowerInvariant();
        var zipSlip = await mgr.DownloadAndInstallAsync(true, release with { Sha256Hex = badZipSha });
        Assert.False(zipSlip.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, zipSlip.Error.Code);

        // Valid archive installs atomically and DetectInstalled finds it
        handler.Payload = zipBytes;
        var ok = await mgr.DownloadAndInstallAsync(true, release);
        Assert.True(ok.IsSuccess, ok.IsSuccess ? "" : ok.Error.Message);
        Assert.True(ok.Value.IsAvailable);
        Assert.True(File.Exists(ok.Value.ExecutablePath));
        Assert.True(mgr.DetectInstalled().IsAvailable);
    }

    [Fact]
    public async Task ReadBmpStreamAsync_DecodesBottomUpAndTopDown32BitBgraFrames()
    {
        // 2x2 image: top row = Red, Blue; bottom row = Green, White
        byte[] topRow = [0, 0, 255, 255, 255, 0, 0, 255];
        byte[] bottomRow = [0, 255, 0, 255, 255, 255, 255, 255];

        var bottomUpBmp = BuildBgraBmp(2, 2, topDown: false, [.. bottomRow, .. topRow]);
        var topDownBmp = BuildBgraBmp(2, 2, topDown: true, [.. topRow, .. bottomRow]);

        await using var stream = new MemoryStream([.. bottomUpBmp, .. topDownBmp]);
        var frames = new List<(int W, int H, byte[] Pixels)>();

        await FfmpegPipeVideoDecoder.ReadBmpStreamAsync(
            stream,
            frame =>
            {
                frames.Add((frame.Width, frame.Height, frame.BgraPixels.ToArray()));
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(2, frames.Count);
        Assert.Equal((2, 2), (frames[0].W, frames[0].H));
        Assert.Equal((2, 2), (frames[1].W, frames[1].H));
        // Both frames must yield identical top-down pixel ordering (topRow first, then bottomRow)
        byte[] expectedTopDown = [.. topRow, .. bottomRow];
        Assert.Equal(expectedTopDown, frames[0].Pixels);
        Assert.Equal(expectedTopDown, frames[1].Pixels);
    }

    [Fact]
    public async Task ReadBmpStreamAsync_FlipsOddHeightBottomUpInPlace_AndDisposePreventsPostDisposeStartOrFeed()
    {
        // 1x3 image (odd height tests middle-row invariance in in-place bottom-up swap)
        byte[] top = [10, 20, 30, 255];
        byte[] mid = [40, 50, 60, 255];
        byte[] bot = [70, 80, 90, 255];

        var bottomUp = BuildBgraBmp(1, 3, topDown: false, [.. bot, .. mid, .. top]);
        await using var stream = new MemoryStream(bottomUp);
        DecodedVideoFrame? decoded = null;
        await FfmpegPipeVideoDecoder.ReadBmpStreamAsync(
            stream,
            frame =>
            {
                decoded = frame;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        Assert.NotNull(decoded);
        Assert.Equal((1, 3, 4), (decoded.Value.Width, decoded.Value.Height, decoded.Value.StrideBytes));
        Assert.Equal([.. top, .. mid, .. bot], decoded.Value.BgraPixels.ToArray());

        var fakeFfmpeg = Path.Combine(_tempDir, OperatingSystem.IsWindows() ? "ffmpeg-dummy.exe" : "ffmpeg-dummy");
        await File.WriteAllTextAsync(fakeFfmpeg, "stub");

        var videoDecoder = new FfmpegPipeVideoDecoderFactory(NullLoggerFactory.Instance).Create();
        await videoDecoder.DisposeAsync();
        await videoDecoder.DisposeAsync();

        var postStart = await videoDecoder.StartAsync(fakeFfmpeg, "h264", _ => ValueTask.CompletedTask);
        Assert.False(postStart.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, postStart.Error.Code);

        var postFeed = await videoDecoder.FeedEncodedPacketAsync(new byte[] { 0, 0, 0, 1, 0x65 });
        Assert.False(postFeed.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, postFeed.Error.Code);
    }

    [Fact]
    public void BuildFfmpegArguments_OmitsNobufferWhichDropsRawAnnexBFramesOnPipe_AndEnablesLowDelayFlushing()
    {
        var args = FfmpegPipeVideoDecoder.BuildFfmpegArguments("h264");

        // Regression: "-fflags nobuffer" + "-probesize 32" causes FFmpeg Lavf62+ to stall/freeze on pipe:0 raw H264/HEVC streams.
        Assert.DoesNotContain("nobuffer", args);
        Assert.Contains("-flags", args);
        Assert.Contains("low_delay", args);
        Assert.Contains("-flush_packets", args);
        Assert.Contains("1", args);
        Assert.Contains("-probesize", args);
        Assert.Contains("2048", args);
        Assert.Contains("h264", args);
    }

    [Fact]
    public async Task FfmpegMirrorRecorder_BuildsCorrectArgumentsAndValidatesInputs()
    {
        var mp4Path = Path.Combine(_tempDir, "capture.mp4");
        var mkvPath = Path.Combine(_tempDir, "capture.mkv");

        var mp4Args = FfmpegMirrorRecorder.BuildFfmpegArguments("h264", mp4Path);
        Assert.Contains("mp4", mp4Args);
        Assert.Contains("+frag_keyframe+empty_moov+default_base_moof", mp4Args);
        Assert.Contains("-c:v", mp4Args);
        Assert.Contains("copy", mp4Args);
        Assert.Equal(mp4Path, mp4Args[^1]);

        var mkvArgs = FfmpegMirrorRecorder.BuildFfmpegArguments("hevc", mkvPath);
        Assert.Contains("matroska", mkvArgs);
        Assert.Contains("hevc", mkvArgs);
        Assert.Equal(mkvPath, mkvArgs[^1]);

        var fakeFfmpeg = Path.Combine(_tempDir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        await File.WriteAllTextAsync(fakeFfmpeg, "stub");

        await using var recorder = new FfmpegMirrorRecorderFactory(NullLoggerFactory.Instance).Create();

        var badCodec = await recorder.StartAsync(fakeFfmpeg, "vp9", mp4Path);
        Assert.False(badCodec.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badCodec.Error.Code);

        var badExt = await recorder.StartAsync(fakeFfmpeg, "h264", Path.Combine(_tempDir, "capture.avi"));
        Assert.False(badExt.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badExt.Error.Code);

        var missingTool = await recorder.StartAsync(Path.Combine(_tempDir, "missing.exe"), "h264", mp4Path);
        Assert.False(missingTool.IsSuccess);
        Assert.Equal(ErrorCode.ToolNotFound, missingTool.Error.Code);
    }

    private static byte[] BuildBgraBmp(int width, int height, bool topDown, byte[] pixelBytes)
    {
        var totalSize = 54 + pixelBytes.Length;
        var buf = new byte[totalSize];
        buf[0] = (byte)'B';
        buf[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(2, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(10, 4), 54u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(14, 4), 40u);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(22, 4), topDown ? -height : height);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(28, 2), 32);
        Buffer.BlockCopy(pixelBytes, 0, buf, 54, pixelBytes.Length);
        return buf;
    }

    private static byte[] CreateZip((string Path, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = zip.CreateEntry(path);
                using var s = entry.Open();
                s.Write(content);
            }
        }

        return ms.ToArray();
    }

    private sealed class StubHttpHandler(byte[] payload) : HttpMessageHandler
    {
        public byte[] Payload { get; set; } = payload;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Payload),
            });
    }

    private sealed class TempPlatformService(string dir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => System.OperatingSystem.IsWindows() ? OperatingSystemKind.Windows : OperatingSystemKind.Linux;
        public string OperatingSystemDescription => "Test";
        public string ApplicationDataDirectory => dir;
        public string LogDirectory => Path.Combine(dir, "logs");
        public string DatabasePath => Path.Combine(dir, "test.db");
        public string SettingsPath => Path.Combine(dir, "settings.json");
        public string GetExecutableFileName(string baseName) => System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) => [];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }
}
