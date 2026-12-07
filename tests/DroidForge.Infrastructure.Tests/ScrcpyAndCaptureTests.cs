using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Processes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class ScrcpyAndCaptureTests
{
    [Fact]
    public void AdbParsers_ParsesScrcpyVersionBannerCleanly()
    {
        Assert.Equal("3.1", AdbParsers.ParseScrcpyVersion("scrcpy 3.1 <https://github.com/Genymobile/scrcpy>\nDependencies:"));
        Assert.Null(AdbParsers.ParseScrcpyVersion("not a scrcpy tool"));
    }

    [Fact]
    public void ScrcpyProcessLauncher_BuildsStrictArgumentsAndRejectsInvalidRecordingPath()
    {
        var launcher = new ScrcpyProcessLauncher(
            new DummyToolRegistry(),
            new ChildProcessRegistry(NullLogger<ChildProcessRegistry>.Instance),
            NullLogger<ScrcpyProcessLauncher>.Instance);

        var serial = DeviceSerial.Create("ABC12345");
        var ok = launcher.BuildArguments(serial, "Pixel 8\nTest", new ScrcpyLaunchOptions
        {
            MaxSize = 1280,
            MaxFps = 60,
            BitRateMbps = 12,
            StayAwake = true,
            TurnScreenOff = true,
            ReadOnly = true,
            AlwaysOnTop = true,
            RecordFilePath = @"C:\Captures\demo.mp4",
        });

        Assert.True(ok.IsSuccess);
        Assert.Contains("--serial", ok.Value);
        Assert.Contains("ABC12345", ok.Value);
        Assert.Contains("--max-size", ok.Value);
        Assert.Contains("1280", ok.Value);
        Assert.Contains("--max-fps", ok.Value);
        Assert.Contains("60", ok.Value);
        Assert.Contains("12M", ok.Value);
        Assert.Contains("--stay-awake", ok.Value);
        Assert.Contains("--turn-screen-off", ok.Value);
        Assert.Contains("--no-control", ok.Value);
        Assert.Contains("--always-on-top", ok.Value);
        Assert.Contains("--record=C:\\Captures\\demo.mp4", ok.Value);
        Assert.Contains("--window-title=Pixel 8 Test", ok.Value);

        var badRec = launcher.BuildArguments(serial, "Test", new ScrcpyLaunchOptions
        {
            RecordFilePath = @"relative\video.mp4",
        });
        Assert.False(badRec.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badRec.Error.Code);

        var badExt = launcher.BuildArguments(serial, "Test", new ScrcpyLaunchOptions
        {
            RecordFilePath = @"C:\Captures\video.exe",
        });
        Assert.False(badExt.IsSuccess);
    }

    [Fact]
    public async Task AdbClient_CaptureScreenshotAsync_ValidatesPngSignature()
    {
        var runner = new FakeBinaryRunner();
        var client = new AdbClient(new DummyToolRegistry(), runner, new DummySettingsService());
        var serial = DeviceSerial.Create("DEV001");

        // Invalid non-PNG stdout rejected cleanly
        runner.NextBinaryResult = new BinaryProcessResult
        {
            ExitCode = 0,
            StandardOutputBytes = "error: closed"u8.ToArray(),
            BytesCaptured = 13,
        };
        var bad = await client.CaptureScreenshotAsync(serial);
        Assert.False(bad.IsSuccess);

        // Valid PNG signature accepted cleanly
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
        runner.NextBinaryResult = new BinaryProcessResult
        {
            ExitCode = 0,
            StandardOutputBytes = png,
            BytesCaptured = png.Length,
        };
        var good = await client.CaptureScreenshotAsync(serial);
        Assert.True(good.IsSuccess);
        Assert.Equal(png, good.Value);
    }

    private sealed class FakeBinaryRunner : IProcessRunner
    {
        public BinaryProcessResult NextBinaryResult { get; set; } = new();
        public Task<ProcessResult> RunAsync(ProcessRequest r, CancellationToken ct = default) => Task.FromResult(new ProcessResult { ExitCode = 0 });
        public Task<ProcessResult> RunStreamingAsync(ProcessRequest r, ProcessStreamHandlers h, CancellationToken ct = default) => Task.FromResult(new ProcessResult { ExitCode = 0 });
        public Task<BinaryProcessResult> RunBinaryAsync(ProcessRequest r, CancellationToken ct = default) => Task.FromResult(NextBinaryResult);
        public Task<BinaryProcessResult> RunBinaryToStreamAsync(ProcessRequest r, Stream d, CancellationToken ct = default) => Task.FromResult(NextBinaryResult);
    }

    private sealed class DummyToolRegistry : IToolRegistry
    {
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => new() { Kind = kind, Status = ToolStatus.Available, Path = @"C:\Tools\adb.exe" };
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ToolInfo>>([]);
    }

    private sealed class DummySettingsService : DroidForge.Application.Services.ISettingsService
    {
        public AppSettings Current { get; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DroidForge.Core.Results.Result> UpdateAsync(AppSettings s, CancellationToken ct = default) => Task.FromResult(DroidForge.Core.Results.Result.Success());
    }
}
