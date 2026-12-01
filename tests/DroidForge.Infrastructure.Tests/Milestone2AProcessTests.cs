using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Processes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class Milestone2AProcessTests
{
    private static string ResolvePythonPath()
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[] { "python.exe", "python3.exe" }
            : new[] { "python3", "python" };

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in candidates)
            {
                var full = Path.Combine(dir.Trim(), candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        throw new InvalidOperationException("Python interpreter not found on PATH for SafeProcessRunner process tests.");
    }

    [Fact]
    public void ProcessRequest_ToString_NeverExposesStandardInputSecret()
    {
        const string secret = "847291";
        var req = new ProcessRequest
        {
            FileName = OperatingSystem.IsWindows() ? @"C:\Sdk\adb.exe" : "/usr/bin/adb",
            Arguments = ["pair", "192.168.1.50:37123"],
            StandardInputText = $"{secret}\n",
            LogDescription = "adb pair 192.168.1.50:37123",
        };

        var text = req.ToString();
        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.Contains("HasStandardInput = True", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SafeProcessRunner_RejectsShellIntermediariesAndNulInStdinAcrossAllModes()
    {
        var runner = new SafeProcessRunner(NullLogger<SafeProcessRunner>.Instance);
        var shellPath = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

        var shellStream = await runner.RunStreamingAsync(
            new ProcessRequest { FileName = shellPath, Arguments = ["/c", "echo hi"] },
            new ProcessStreamHandlers());
        Assert.True(shellStream.StartFailed);
        Assert.Contains("prohibited", shellStream.StartError, StringComparison.OrdinalIgnoreCase);

        var shellBinary = await runner.RunBinaryAsync(new ProcessRequest { FileName = shellPath });
        Assert.True(shellBinary.StartFailed);
        Assert.Contains("prohibited", shellBinary.StartError, StringComparison.OrdinalIgnoreCase);

        var nulStdin = await runner.RunAsync(new ProcessRequest
        {
            FileName = ResolvePythonPath(),
            Arguments = ["-c", "pass"],
            StandardInputText = "abc\0def",
        });
        Assert.True(nulStdin.StartFailed);
        Assert.Contains("NUL", nulStdin.StartError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SafeProcessRunner_RunStreamingAsync_SplitsCarriageReturnAndNewlineInRealTime()
    {
        using var registry = new ChildProcessRegistry(NullLogger<ChildProcessRegistry>.Instance);
        var runner = new SafeProcessRunner(NullLogger<SafeProcessRunner>.Instance, registry);

        var stdoutLines = new List<string>();
        var stderrLines = new List<string>();
        var callbackCount = 0;

        const string script = """
            import sys
            sys.stdout.buffer.write(b"line1\nline2\r\nline3\r\r\nline4")
            sys.stdout.buffer.flush()
            sys.stderr.buffer.write(b"[ 10%] /sdcard/a.bin\r[ 55%] /sdcard/a.bin\r[100%] /sdcard/a.bin\r\n")
            sys.stderr.buffer.flush()
            """;

        var result = await runner.RunStreamingAsync(
            new ProcessRequest
            {
                FileName = ResolvePythonPath(),
                Arguments = ["-u", "-c", script],
                Timeout = TimeSpan.FromSeconds(10),
                LogDescription = "stream-cr-lf-test",
            },
            new ProcessStreamHandlers
            {
                SplitOnCarriageReturn = true,
                OnStdoutLine = line =>
                {
                    lock (stdoutLines)
                    {
                        stdoutLines.Add(line);
                    }

                    // Ensure a throwing subscriber never breaks pipe draining.
                    if (Interlocked.Increment(ref callbackCount) == 1)
                    {
                        throw new InvalidOperationException("Simulated subscriber error");
                    }
                },
                OnStderrLine = line =>
                {
                    lock (stderrLines)
                    {
                        stderrLines.Add(line);
                    }
                },
            });

        Assert.True(result.Succeeded);
        Assert.Equal(["line1", "line2", "line3", "line4"], stdoutLines);
        Assert.Equal(["[ 10%] /sdcard/a.bin", "[ 55%] /sdcard/a.bin", "[100%] /sdcard/a.bin"], stderrLines);
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task SafeProcessRunner_RunStreamingAsync_MidStreamCancellationCleansUpWithoutOrphans()
    {
        using var registry = new ChildProcessRegistry(NullLogger<ChildProcessRegistry>.Instance);
        var runner = new SafeProcessRunner(NullLogger<SafeProcessRunner>.Instance, registry);
        using var cts = new CancellationTokenSource();

        const string script = """
            import sys, time
            for i in range(1, 200):
                sys.stderr.write(f"[{i:3d}%] transfer\r")
                sys.stderr.flush()
                time.sleep(0.02)
            """;

        var ticks = 0;
        var result = await runner.RunStreamingAsync(
            new ProcessRequest
            {
                FileName = ResolvePythonPath(),
                Arguments = ["-u", "-c", script],
                Timeout = TimeSpan.FromSeconds(15),
                LogDescription = "stream-cancel-test",
            },
            new ProcessStreamHandlers
            {
                SplitOnCarriageReturn = true,
                OnStderrLine = _ =>
                {
                    if (Interlocked.Increment(ref ticks) >= 5)
                    {
                        cts.Cancel();
                    }
                },
            },
            cts.Token);

        Assert.True(result.Cancelled);
        Assert.False(result.TimedOut);
        Assert.True(ticks >= 5);
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task SafeProcessRunner_DeliversStandardInputWithoutBomAndClosesEof()
    {
        var runner = new SafeProcessRunner(NullLogger<SafeProcessRunner>.Instance);

        // Emit raw hex of stdin bytes so we prove exact UTF-8 delivery with ZERO BOM prefix.
        const string script = "import sys; data = sys.stdin.buffer.read(); sys.stdout.write(data.hex())";
        var result = await runner.RunAsync(new ProcessRequest
        {
            FileName = ResolvePythonPath(),
            Arguments = ["-c", script],
            StandardInputText = "918273\n",
            Timeout = TimeSpan.FromSeconds(10),
            LogDescription = "stdin-no-bom-test",
        });

        Assert.True(result.Succeeded);
        // ASCII "918273\n" in hex is 3931383237330a (no EFBBBF BOM).
        Assert.Equal("3931383237330a", result.StandardOutput.Trim());
    }

    [Fact]
    public async Task SafeProcessRunner_RunBinaryAsync_PreservesExactRawBytesAndEnforcesMaxOutputBytes()
    {
        var runner = new SafeProcessRunner(NullLogger<SafeProcessRunner>.Instance);

        // 1. Exact PNG signature + arbitrary non-UTF-8 bytes including NUL and 0xFF.
        const string pngScript = "import sys; sys.stdout.buffer.write(bytes([0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A,0x00,0xFF,0xFE,0x80])); sys.stdout.buffer.flush()";
        var exact = await runner.RunBinaryAsync(new ProcessRequest
        {
            FileName = ResolvePythonPath(),
            Arguments = ["-c", pngScript],
            Timeout = TimeSpan.FromSeconds(10),
            LogDescription = "binary-exact-test",
        });

        Assert.True(exact.Succeeded);
        Assert.False(exact.StandardOutputTruncated);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF, 0xFE, 0x80 }, exact.StandardOutputBytes);
        Assert.Equal(12, exact.BytesCaptured);

        // 2. Output exceeding MaxOutputBytes (minimum cap is 1024 bytes) must truncate cleanly without pipe deadlock.
        const string overflowScript = "import sys; sys.stdout.buffer.write(b'\\xAB' * 8192); sys.stdout.buffer.flush()";
        var capped = await runner.RunBinaryAsync(new ProcessRequest
        {
            FileName = ResolvePythonPath(),
            Arguments = ["-c", overflowScript],
            MaxOutputBytes = 2048,
            Timeout = TimeSpan.FromSeconds(10),
            LogDescription = "binary-cap-test",
        });

        Assert.True(capped.Succeeded);
        Assert.True(capped.StandardOutputTruncated);
        Assert.Equal(2048, capped.BytesCaptured);
        Assert.Equal(2048, capped.StandardOutputBytes.Length);
    }

    [Fact]
    public async Task ChildProcessRegistry_TracksLiveProcessAndTerminatesCleanlyOnShutdown()
    {
        await using var registry = new ChildProcessRegistry(NullLogger<ChildProcessRegistry>.Instance);
        var runner = new SafeProcessRunner(NullLogger<SafeProcessRunner>.Instance, registry);

        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = "import sys, time; print('READY', flush=True); time.sleep(30)";

        var runTask = runner.RunStreamingAsync(
            new ProcessRequest
            {
                FileName = ResolvePythonPath(),
                Arguments = ["-u", "-c", script],
                Timeout = TimeSpan.FromSeconds(35),
                LogDescription = "long-running-child",
            },
            new ProcessStreamHandlers
            {
                OnStdoutLine = line =>
                {
                    if (line.Contains("READY", StringComparison.Ordinal))
                    {
                        startedTcs.TrySetResult();
                    }
                },
            });

        await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, registry.ActiveCount);
        var active = registry.GetActiveProcesses();
        Assert.Single(active);
        Assert.Equal("long-running-child", active[0].Description);

        var terminated = await registry.TerminateAllAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, terminated);

        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Succeeded);
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task AdbClient_PairWirelessAsync_PassesSecretOnlyViaStdinNeverInArguments()
    {
        var capturingRunner = new CapturingPairingRunner();
        var toolRegistry = new StaticToolRegistry(OperatingSystem.IsWindows() ? @"C:\Sdk\adb.exe" : "/usr/bin/adb");
        var settings = new StaticSettingsService();
        var adbClient = new AdbClient(toolRegistry, capturingRunner, settings);

        var endpoint = NetworkEndpoint.Create("192.168.1.42:37123", allowDefaultPort: false);
        var pairingCode = PairingCode.Create("482916");

        var result = await adbClient.PairWirelessAsync(endpoint, pairingCode);

        Assert.True(result.IsSuccess);
        Assert.Equal("Successfully paired to 192.168.1.42:37123 [guid=adb-test]", result.Value);

        Assert.NotNull(capturingRunner.LastRequest);
        Assert.Equal(["pair", "192.168.1.42:37123"], capturingRunner.LastRequest!.Arguments);
        Assert.DoesNotContain(capturingRunner.LastRequest.Arguments, a => a.Contains("482916", StringComparison.Ordinal));
        Assert.DoesNotContain("482916", capturingRunner.LastRequest.LogDescription ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("482916\n", capturingRunner.LastRequest.StandardInputText);
    }

    private sealed class CapturingPairingRunner : IProcessRunner
    {
        public ProcessRequest? LastRequest { get; private set; }

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new ProcessResult
            {
                ExitCode = 0,
                StandardOutput = "Enter pairing code: Successfully paired to 192.168.1.42:37123 [guid=adb-test]\n",
            });
        }
    }

    private sealed class StaticToolRegistry(string adbPath) : IToolRegistry
    {
        public ToolInfo Adb { get; } = new() { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = adbPath, Version = "37.0.0" };
        public ToolInfo Fastboot { get; } = ToolInfo.NotChecked(ToolKind.Fastboot);
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => kind == ToolKind.Adb ? Adb : Fastboot;
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolInfo>>([Adb, Fastboot]);
    }

    private sealed class StaticSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Core.Results.Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) =>
            Task.FromResult(Core.Results.Result.Success());
    }
}
