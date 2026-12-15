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
        var demoRecordPath = Path.Combine(Path.GetTempPath(), "demo.mp4");
        var badVideoPath = Path.Combine(Path.GetTempPath(), "video.exe");
        var ok = launcher.BuildArguments(serial, "Pixel 8\nTest", new ScrcpyLaunchOptions
        {
            MaxSize = 1280,
            MaxFps = 60,
            BitRateMbps = 12,
            StayAwake = true,
            TurnScreenOff = true,
            ReadOnly = true,
            AlwaysOnTop = true,
            DisableAudio = true,
            UseVirtualDisplay = true,
            VirtualDisplaySpec = "1920x1080/240",
            RecordFilePath = demoRecordPath,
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
        Assert.Contains("--no-audio", ok.Value);
        Assert.Contains("--new-display=1920x1080/240", ok.Value);
        Assert.Contains($"--record={demoRecordPath}", ok.Value);
        Assert.Contains("--window-title=Pixel 8 Test", ok.Value);

        var bareDisplay = launcher.BuildArguments(serial, null, new ScrcpyLaunchOptions { UseVirtualDisplay = true });
        Assert.True(bareDisplay.IsSuccess);
        Assert.Contains("--new-display", bareDisplay.Value);

        var badDisplaySpec = launcher.BuildArguments(serial, null, new ScrcpyLaunchOptions
        {
            UseVirtualDisplay = true,
            VirtualDisplaySpec = "1080p;--bad",
        });
        Assert.False(badDisplaySpec.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badDisplaySpec.Error.Code);

        var badRec = launcher.BuildArguments(serial, "Test", new ScrcpyLaunchOptions
        {
            RecordFilePath = @"relative\video.mp4",
        });
        Assert.False(badRec.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badRec.Error.Code);

        var badExt = launcher.BuildArguments(serial, "Test", new ScrcpyLaunchOptions
        {
            RecordFilePath = badVideoPath,
        });
        Assert.False(badExt.IsSuccess);
    }

    [Fact]
    public async Task ScrcpyProcessLauncher_EnforcesDetectedVersionCompatibilityForAudioAndVirtualDisplay()
    {
        var serial = DeviceSerial.Create("ABC12345");
        var tools = new DummyToolRegistry { ScrcpyVersion = "1.25" };
        var launcher = new ScrcpyProcessLauncher(
            tools,
            new ChildProcessRegistry(NullLogger<ChildProcessRegistry>.Instance),
            NullLogger<ScrcpyProcessLauncher>.Instance);

        var v1NoAudio = await launcher.LaunchAsync(serial, null, new ScrcpyLaunchOptions { DisableAudio = true });
        Assert.False(v1NoAudio.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, v1NoAudio.Error.Code);
        Assert.Contains("2.0", v1NoAudio.Error.Message);

        tools.ScrcpyVersion = "2.4";
        var v2NewDisplay = await launcher.LaunchAsync(serial, null, new ScrcpyLaunchOptions { UseVirtualDisplay = true });
        Assert.False(v2NewDisplay.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, v2NewDisplay.Error.Code);
        Assert.Contains("3.0", v2NewDisplay.Error.Message);

        Assert.True(ScrcpyCompatibility.SupportsNoAudio("2.0"));
        Assert.False(ScrcpyCompatibility.SupportsVirtualDisplay("2.7"));
        Assert.True(ScrcpyCompatibility.SupportsVirtualDisplay("3.1"));
        Assert.True(ScrcpyCompatibility.SupportsVirtualDisplay(null));

        // Unknown scrcpy version still validates VirtualDisplaySpec safely
        tools.ScrcpyVersion = null;
        var unknownBadSpec = await launcher.LaunchAsync(serial, null, new ScrcpyLaunchOptions
        {
            DisableAudio = true,
            UseVirtualDisplay = true,
            VirtualDisplaySpec = "bad-spec",
        });
        Assert.False(unknownBadSpec.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, unknownBadSpec.Error.Code);

        // Numeric arguments clamp strictly into safe bounds
        var clamped = launcher.BuildArguments(serial, null, new ScrcpyLaunchOptions
        {
            MaxSize = 100,
            MaxFps = 999,
            BitRateMbps = 500,
        });
        Assert.True(clamped.IsSuccess);
        Assert.Contains("320", clamped.Value);
        Assert.Contains("240", clamped.Value);
        Assert.Contains("100M", clamped.Value);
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
        public string? ScrcpyVersion { get; set; } = "3.1";
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => new()
        {
            Kind = kind,
            Status = ToolStatus.Available,
            Path = kind == ToolKind.Scrcpy
                ? Path.Combine(Path.GetTempPath(), OperatingSystem.IsWindows() ? "scrcpy.exe" : "scrcpy")
                : Path.Combine(Path.GetTempPath(), OperatingSystem.IsWindows() ? "adb.exe" : "adb"),
            Version = kind == ToolKind.Scrcpy ? ScrcpyVersion : "35.0.2",
        };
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
