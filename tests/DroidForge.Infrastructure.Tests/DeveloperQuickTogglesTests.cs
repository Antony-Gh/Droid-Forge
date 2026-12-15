using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class DeveloperQuickTogglesTests
{
    [Fact]
    public void AdbParsers_ParsesTopResumedActivityAndDisplayGeometryWithOverrides()
    {
        const string dumpsys = """
            ACTIVITY MANAGER ACTIVITIES (dumpsys activity activities)
              Display #0 (activities from top to bottom):
                * Task{123 #45 type=standard A=10123:com.android.settings}
                  topResumedActivity=ActivityRecord{abc u0 com.android.settings/.Settings t45}
            """;

        var top = AdbParsers.ParseTopResumedActivity(dumpsys);
        Assert.Contains("com.android.settings/.Settings", top);

        var geo = AdbParsers.ParseDisplayGeometry(
            "Physical size: 1080x2400\nOverride size: 1080x1920",
            "Physical density: 420");
        Assert.Equal("1080x1920 (override) @ 420 dpi", geo);
    }

    [Fact]
    public async Task AdbClient_DeveloperQuickTogglesUseStrictAllowlistedArgumentLists()
    {
        var runner = new RecordingProcessRunner();
        var client = new AdbClient(new StubToolRegistry(), runner, new StubSettingsService());
        var serial = DeviceSerial.Create("PIX8PRO");

        var stateRes = await client.GetDeveloperQuickStateAsync(serial);
        Assert.True(stateRes.IsSuccess);
        Assert.True(stateRes.Value.StayAwakeOnUsb);
        Assert.Equal("0.5x", stateRes.Value.AnimationScaleDisplay);
        Assert.True(stateRes.Value.ShowLayoutBounds);
        Assert.Contains("com.example.app/.MainActivity", stateRes.Value.TopActivitySummary);
        Assert.Equal("1080x2400 @ 420 dpi", stateRes.Value.DisplayGeometrySummary);

        runner.Calls.Clear();
        Assert.True((await client.SetAnimationScalesAsync(serial, DeveloperAnimationScale.Half)).IsSuccess);
        Assert.Equal(3, runner.Calls.Count);
        Assert.Contains(runner.Calls, c => c.SequenceEqual(["-s", "PIX8PRO", "shell", "settings", "put", "global", "window_animation_scale", "0.5"]));
        Assert.Contains(runner.Calls, c => c.SequenceEqual(["-s", "PIX8PRO", "shell", "settings", "put", "global", "transition_animation_scale", "0.5"]));
        Assert.Contains(runner.Calls, c => c.SequenceEqual(["-s", "PIX8PRO", "shell", "settings", "put", "global", "animator_duration_scale", "0.5"]));

        runner.Calls.Clear();
        Assert.True((await client.SetStayAwakeWhilePluggedAsync(serial, true)).IsSuccess);
        Assert.True(runner.Calls[0].SequenceEqual(["-s", "PIX8PRO", "shell", "settings", "put", "global", "stay_on_while_plugged_in", "3"]));

        runner.Calls.Clear();
        Assert.True((await client.SetLayoutBoundsAsync(serial, true)).IsSuccess);
        Assert.Contains(runner.Calls, c => c.SequenceEqual(["-s", "PIX8PRO", "shell", "setprop", "debug.layout", "true"]));

        runner.Calls.Clear();
        Assert.True((await client.ResetDisplaySizeAndDensityAsync(serial)).IsSuccess);
        Assert.Contains(runner.Calls, c => c.SequenceEqual(["-s", "PIX8PRO", "shell", "wm", "size", "reset"]));
        Assert.Contains(runner.Calls, c => c.SequenceEqual(["-s", "PIX8PRO", "shell", "wm", "density", "reset"]));
    }

    [Fact]
    public async Task AdbClient_PortForwardingValidatesTcpPortsAndParsesForwardReverseLists()
    {
        var runner = new RecordingProcessRunner();
        var client = new AdbClient(new StubToolRegistry(), runner, new StubSettingsService());
        var serial = DeviceSerial.Create("PIX8PRO");

        var rulesRes = await client.ListPortForwardsAsync(serial);
        Assert.True(rulesRes.IsSuccess);
        Assert.Equal(2, rulesRes.Value.Count);

        var fwd = Assert.Single(rulesRes.Value, r => r.Direction == AdbForwardDirection.Forward);
        Assert.Equal(8080, fwd.HostPort);
        Assert.Equal(8081, fwd.DevicePort);
        Assert.True(fwd.CanRemoveByPort);

        var rev = Assert.Single(rulesRes.Value, r => r.Direction == AdbForwardDirection.Reverse);
        Assert.Equal(3000, rev.DevicePort);
        Assert.Equal(3001, rev.HostPort);
        Assert.True(rev.CanRemoveByPort);

        runner.Calls.Clear();
        Assert.True((await client.AddPortForwardAsync(serial, AdbForwardDirection.Forward, 9000, 9090)).IsSuccess);
        Assert.True(runner.Calls[0].SequenceEqual(["-s", "PIX8PRO", "forward", "tcp:9000", "tcp:9090"]));

        runner.Calls.Clear();
        Assert.True((await client.AddPortForwardAsync(serial, AdbForwardDirection.Reverse, 4000, 4001)).IsSuccess);
        Assert.True(runner.Calls[0].SequenceEqual(["-s", "PIX8PRO", "reverse", "tcp:4001", "tcp:4000"]));

        runner.Calls.Clear();
        Assert.True((await client.RemovePortForwardAsync(serial, rev)).IsSuccess);
        Assert.True(runner.Calls[0].SequenceEqual(["-s", "PIX8PRO", "reverse", "--remove", "tcp:3000"]));

        var badPort = await client.AddPortForwardAsync(serial, AdbForwardDirection.Forward, 70000, 8080);
        Assert.False(badPort.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badPort.Error.Code);

        runner.Calls.Clear();
        var tcpRes = await client.EnableTcpIpModeAsync(serial, 5555);
        Assert.True(tcpRes.IsSuccess);
        Assert.Contains("5555", tcpRes.Value);
        Assert.True(runner.Calls[0].SequenceEqual(["-s", "PIX8PRO", "tcpip", "5555"]));

        var lowTcpPort = await client.EnableTcpIpModeAsync(serial, 80);
        Assert.False(lowTcpPort.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, lowTcpPort.Error.Code);

        runner.Calls.Clear();
        var usbRes = await client.SwitchToUsbModeAsync(serial);
        Assert.True(usbRes.IsSuccess);
        Assert.Contains("USB", usbRes.Value, StringComparison.OrdinalIgnoreCase);
        Assert.True(runner.Calls[0].SequenceEqual(["-s", "PIX8PRO", "usb"]));

        var highTcpPort = await client.EnableTcpIpModeAsync(serial, 65536);
        Assert.False(highTcpPort.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, highTcpPort.Error.Code);

        runner.NextOutputOverride = string.Empty;
        var emptyTcpOk = await client.EnableTcpIpModeAsync(serial, 5555);
        Assert.True(emptyTcpOk.IsSuccess);
        Assert.Equal("restarting in TCP mode port: 5555", emptyTcpOk.Value);

        runner.NextOutputOverride = "error: device unauthorized";
        var tcpErr = await client.EnableTcpIpModeAsync(serial, 5555);
        Assert.False(tcpErr.IsSuccess);
        Assert.Equal(ErrorCode.CommandFailed, tcpErr.Error.Code);

        runner.NextOutputOverride = "error: closed";
        var usbErr = await client.SwitchToUsbModeAsync(serial);
        Assert.False(usbErr.IsSuccess);
        Assert.Equal(ErrorCode.CommandFailed, usbErr.Error.Code);
    }

    private sealed class RecordingProcessRunner : IProcessRunner
    {
        public List<string[]> Calls { get; } = [];
        public string? NextOutputOverride { get; set; }

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var args = request.Arguments.ToArray();
            Calls.Add(args);
            var joined = string.Join(' ', args);

            var stdout = NextOutputOverride ?? (joined switch
            {
                var s when s.Contains("stay_on_while_plugged_in") && s.Contains("get") => "3\n",
                var s when s.Contains("window_animation_scale") && s.Contains("get") => "0.5\n",
                var s when s.Contains("getprop debug.layout") => "true\n",
                var s when s.Contains("dumpsys activity activities") => "  mResumedActivity: ActivityRecord{1 u0 com.example.app/.MainActivity t9}\n",
                var s when s.Contains("wm size") && !s.Contains("reset") => "Physical size: 1080x2400\n",
                var s when s.Contains("wm density") && !s.Contains("reset") => "Physical density: 420\n",
                var s when s.Contains("forward --list") => "PIX8PRO tcp:8080 tcp:8081\nOTHERDEV tcp:7777 tcp:7778\n",
                var s when s.Contains("reverse --list") => "UsbFfs tcp:3000 tcp:3001\n",
                var s when s.Contains("tcpip 5555") => "restarting in TCP mode port: 5555\n",
                var s when s.EndsWith(" usb") => "restarting in USB mode\n",
                _ => string.Empty,
            });

            return Task.FromResult(new ProcessResult
            {
                ExitCode = 0,
                StandardOutput = stdout,
                StandardError = string.Empty,
                Duration = TimeSpan.FromMilliseconds(5),
            });
        }
    }

    private sealed class StubToolRegistry : IToolRegistry
    {
        public ToolInfo Get(ToolKind kind) => new()
        {
            Kind = kind,
            Status = kind == ToolKind.Adb ? ToolStatus.Available : ToolStatus.NotFound,
            Path = kind == ToolKind.Adb ? "/usr/bin/adb" : null,
        };
        public event EventHandler? ToolsChanged { add { } remove { } }
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolInfo>>([Get(ToolKind.Adb)]);
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new() { CommandTimeoutSeconds = 10 };
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Core.Results.Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) =>
            Task.FromResult(Core.Results.Result.Success());
    }
}
