using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using DroidForge.Infrastructure.Companion;
using DroidForge.Infrastructure.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class AdbCompanionRpcClientTests
{
    [Fact]
    public async Task AdbClient_ForwardLocalAbstractAndLaunchCompanion_EnforceValidationAndRedactToken()
    {
        var runner = new CapturingProcessRunner();
        var client = new AdbClient(new StaticToolRegistry(), runner, new StaticSettingsService());
        var serial = DeviceSerial.Create("PIX9USB01");
        var pkg = AndroidPackageName.Create("com.droidforge.companion");
        var token = CompanionToken.Generate();

        // Invalid socket name rejected
        var badSocket = await client.ForwardLocalAbstractAsync(serial, "bad;socket");
        Assert.False(badSocket.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badSocket.Error.Code);

        // Valid loopback forward returns parsed port
        runner.NextStdout = "54321\n";
        var fwd = await client.ForwardLocalAbstractAsync(serial, "droidforge_companion");
        Assert.True(fwd.IsSuccess);
        Assert.Equal(54321, fwd.Value);
        Assert.Equal(["-s", "PIX9USB01", "forward", "tcp:0", "localabstract:droidforge_companion"], runner.LastRequest!.Arguments);

        // Invalid service class rejected
        var badLaunch = await client.LaunchCompanionServiceAsync(serial, pkg, "bad/class", token);
        Assert.False(badLaunch.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, badLaunch.Error.Code);

        // Valid launch puts token in ArgumentList and redacts LogDescription
        runner.NextStdout = "Starting service: Intent { cmp=com.droidforge.companion/.service.CompanionForegroundService }\n";
        var launch = await client.LaunchCompanionServiceAsync(serial, pkg, ".service.CompanionForegroundService", token);
        Assert.True(launch.IsSuccess);
        Assert.DoesNotContain(token.ExposeSecret(), runner.LastRequest.LogDescription ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(token.ExposeSecret(), runner.LastRequest.Arguments);
    }

    [Fact]
    public async Task OpenSessionAsync_AuthenticatesOverRealTcpLoopback_ExecutesRpcsAndVerifiesBackupSha256()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var token = CompanionToken.Generate();
            var serverTask = RunMockCompanionServerAsync(listener, token, tamperMutualAuth: false);

            var adbStub = new LoopbackForwardAdbStub(port);
            var rpcClient = new AdbCompanionRpcClient(adbStub, NullLogger<AdbCompanionRpcClient>.Instance);
            var sessionRes = await rpcClient.OpenSessionAsync(
                DeviceSerial.Create("PIX9USB01"),
                AndroidPackageName.Create("com.droidforge.companion"),
                token);

            Assert.True(sessionRes.IsSuccess, sessionRes.IsSuccess ? "" : sessionRes.Error.Message);
            await using (var session = sessionRes.Value)
            {
                Assert.Equal(port, session.LocalForwardPort);

                var ping = await session.PingAsync();
                Assert.True(ping.IsSuccess);

                var caps = await session.GetCapabilitiesAsync();
                Assert.True(caps.IsSuccess);
                Assert.True(caps.Value.ContactsGranted);
                Assert.Equal(["h264"], caps.Value.SupportedVideoCodecs);

                var companionLogs = await session.GetLogsAsync();
                Assert.True(companionLogs.IsSuccess);
                Assert.Contains("DFCP mutual authentication succeeded", Assert.Single(companionLogs.Value), StringComparison.Ordinal);

                var contacts = await session.ExportContactsAsync();
                Assert.True(contacts.IsSuccess);
                Assert.Equal("Alice Helper", Assert.Single(contacts.Value).DisplayName);

                var callLogs = await session.ExportCallLogsAsync();
                Assert.True(callLogs.IsSuccess);
                Assert.Equal("+15550101", Assert.Single(callLogs.Value).Number);

                var sms = await session.ExportSmsAsync();
                Assert.True(sms.IsSuccess);
                Assert.Equal("Verify code 0000", Assert.Single(sms.Value).Body);

                var roots = await session.GetBackupRootsAsync();
                Assert.True(roots.IsSuccess);
                Assert.Equal("/storage/emulated/0", Assert.Single(roots.Value).RootPath);

                await using var dest = new MemoryStream();
                var streamRes = await session.StreamBackupFileAsync("/sdcard/Download/sample.bin", dest);
                Assert.True(streamRes.IsSuccess);
                Assert.Equal(10, streamRes.Value);
                Assert.Equal("HELLO-BACK"u8.ToArray(), dest.ToArray());

                var telemetry = await session.GetTelemetryAsync();
                Assert.True(telemetry.IsSuccess);
                Assert.Equal(88, telemetry.Value.BatteryLevelPercent);
                Assert.Equal("Charging", telemetry.Value.BatteryStatus);
                Assert.Equal("USB", telemetry.Value.PluggedSource);
                Assert.Equal("Nominal", telemetry.Value.ThermalStatusLabel);
                Assert.True(telemetry.Value.BatteryOptimizationExempt);

                var setClip = await session.SetClipboardAsync("مرحبا DroidForge 7.9");
                Assert.True(setClip.IsSuccess);

                var getClip = await session.GetClipboardAsync();
                Assert.True(getClip.IsSuccess);
                Assert.True(getClip.Value.HasText);
                Assert.Equal("مرحبا DroidForge 7.9", getClip.Value.Text);

                var oversizedClip = await session.SetClipboardAsync(new string('A', CompanionProtocolConstants.MaxControlTextBytes + 1));
                Assert.False(oversizedClip.IsSuccess);
                Assert.Equal(ErrorCode.ValidationFailed, oversizedClip.Error.Code);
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
    public async Task OpenSessionAsync_RejectsTamperedServerAuthProof_AndCleansUpPortForward()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var token = CompanionToken.Generate();
            var serverTask = RunMockCompanionServerAsync(listener, token, tamperMutualAuth: true);

            var adbStub = new LoopbackForwardAdbStub(port);
            var rpcClient = new AdbCompanionRpcClient(adbStub, NullLogger<AdbCompanionRpcClient>.Instance);
            var sessionRes = await rpcClient.OpenSessionAsync(
                DeviceSerial.Create("PIX9USB01"),
                AndroidPackageName.Create("com.droidforge.companion"),
                token);

            Assert.False(sessionRes.IsSuccess);
            Assert.Equal(ErrorCode.VerificationFailed, sessionRes.Error.Code);
            Assert.True(adbStub.RemoveForwardCalled);

            await serverTask;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task OpenSessionAsync_RejectsOmittedServerAuthProof_AndCleansUpPortForward()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var token = CompanionToken.Generate();
            var serverTask = RunMockCompanionServerAsync(listener, token, tamperMutualAuth: false, omitServerProof: true);

            var adbStub = new LoopbackForwardAdbStub(port);
            var rpcClient = new AdbCompanionRpcClient(adbStub, NullLogger<AdbCompanionRpcClient>.Instance);
            var sessionRes = await rpcClient.OpenSessionAsync(
                DeviceSerial.Create("PIX9USB01"),
                AndroidPackageName.Create("com.droidforge.companion"),
                token);

            Assert.False(sessionRes.IsSuccess);
            Assert.Equal(ErrorCode.VerificationFailed, sessionRes.Error.Code);
            Assert.True(adbStub.RemoveForwardCalled);

            await serverTask;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task OpenSessionAsync_RetriesPrematureAdbForwardEof_AndLogsLifecycleWithoutSecretLeak()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var token = CompanionToken.Generate();
            var attempts = 0;

            // Simulate ADB port-forward accepting TCP twice while Android LocalServerSocket is still starting (immediate EOF),
            // then accepting normally on the 3rd attempt.
            var serverTask = Task.Run(async () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    using var prematureClient = await listener.AcceptTcpClientAsync();
                }

                await RunMockCompanionServerAsync(listener, token, tamperMutualAuth: false);
            });

            var logger = new RecordingRpcLogger<AdbCompanionRpcClient>();
            var adbStub = new LoopbackForwardAdbStub(port);
            var rpcClient = new AdbCompanionRpcClient(adbStub, logger);

            var sessionRes = await rpcClient.OpenSessionAsync(
                DeviceSerial.Create("PIX9USB01"),
                AndroidPackageName.Create("com.droidforge.companion"),
                token);

            Assert.True(sessionRes.IsSuccess, sessionRes.IsSuccess ? "" : sessionRes.Error.Message);
            await using (var session = sessionRes.Value)
            {
                var ping = await session.PingAsync();
                Assert.True(ping.IsSuccess);
                attempts++;
            }

            await serverTask;
            Assert.Equal(1, attempts);

            var logs = logger.Snapshot();
            var masked = SerialMasker.Mask("PIX9USB01");
            Assert.Contains(logs, l => l.Contains("retrying", StringComparison.OrdinalIgnoreCase) && l.Contains(masked, StringComparison.Ordinal));
            Assert.Contains(logs, l => l.Contains("authenticated", StringComparison.OrdinalIgnoreCase) && l.Contains(masked, StringComparison.Ordinal));
            foreach (var entry in logs)
            {
                Assert.DoesNotContain(token.ExposeSecret(), entry, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("PIX9USB01", entry, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task RunMockCompanionServerAsync(
        TcpListener listener,
        CompanionToken token,
        bool tamperMutualAuth,
        bool omitServerProof = false)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();

        var serverNonce = RandomNumberGenerator.GetBytes(32);
        var challenge = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = CompanionProtocolConstants.ProtocolVersion,
            serverNonce = Convert.ToBase64String(serverNonce),
        });
        await WriteFrameAsync(stream, CompanionFrameType.HelloChallenge, challenge);

        var proofFrame = await ReadFrameAsync(stream);
        Assert.Equal(CompanionFrameType.AuthProof, proofFrame.Type);

        using var proofDoc = JsonDocument.Parse(proofFrame.Payload);
        var clientNonce = Convert.FromBase64String(proofDoc.RootElement.GetProperty("clientNonce").GetString()!);
        var clientProof = Convert.FromBase64String(proofDoc.RootElement.GetProperty("proof").GetString()!);
        Assert.True(token.VerifyAuthProof(serverNonce, clientNonce, "companion", clientProof));

        var ackProof = token.ComputeAuthProof(serverNonce, clientNonce, "companion-ack");
        if (tamperMutualAuth)
        {
            ackProof[0] ^= 0xFF;
        }

        var ack = omitServerProof
            ? JsonSerializer.SerializeToUtf8Bytes(new { authenticated = true })
            : JsonSerializer.SerializeToUtf8Bytes(new
            {
                authenticated = true,
                serverProof = Convert.ToBase64String(ackProof),
            });
        await WriteFrameAsync(stream, CompanionFrameType.AuthAck, ack);

        if (tamperMutualAuth || omitServerProof)
        {
            return;
        }

        var syncedClipboardText = string.Empty;
        while (true)
        {
            var frame = await ReadFrameAsync(stream);
            if (frame.Type == CompanionFrameType.Close)
            {
                break;
            }

            Assert.Equal(CompanionFrameType.RpcRequest, frame.Type);
            using var reqDoc = JsonDocument.Parse(frame.Payload);
            var id = reqDoc.RootElement.GetProperty("id").GetString()!;
            var method = reqDoc.RootElement.GetProperty("method").GetString()!;

            if (method == "backup.stream")
            {
                await WriteFrameAsync(stream, CompanionFrameType.BinaryChunk, "HELLO-"u8.ToArray());
                await WriteFrameAsync(stream, CompanionFrameType.BinaryChunk, "BACK"u8.ToArray());
                var sha = Convert.ToHexString(SHA256.HashData("HELLO-BACK"u8.ToArray())).ToLowerInvariant();
                var done = JsonSerializer.SerializeToUtf8Bytes(new { id, ok = true, result = new { byteCount = 10, sha256 = sha } });
                await WriteFrameAsync(stream, CompanionFrameType.RpcResponse, done);
                continue;
            }

            if (method == "clipboard.set")
            {
                syncedClipboardText = reqDoc.RootElement.GetProperty("params").GetProperty("text").GetString() ?? string.Empty;
            }

            object resultObj = method switch
            {
                "companion.ping" => new { pong = true },
                "companion.logs" => new { items = new[] { "12:00:00.000 [I] DFCP mutual authentication succeeded" } },
                "companion.telemetry" => new
                {
                    batteryLevelPercent = 88,
                    batteryTemperatureCelsius = 31.5,
                    batteryVoltageMillivolts = 4150,
                    batteryStatus = "Charging",
                    pluggedSource = "USB",
                    thermalStatusCode = 0,
                    thermalStatusLabel = "Nominal",
                    storageAvailableBytes = 32_000_000_000L,
                    storageTotalBytes = 128_000_000_000L,
                    screenInteractive = true,
                    batteryOptimizationExempt = true,
                    timestampUtcMs = 1_760_000_000_000L,
                },
                "clipboard.get" => new
                {
                    text = syncedClipboardText,
                    hasText = syncedClipboardText.Length > 0,
                    capturedAtUtcMs = 1_760_000_000_000L,
                    note = (string?)null,
                },
                "clipboard.set" => new { writtenBytes = System.Text.Encoding.UTF8.GetByteCount(syncedClipboardText), timestampUtcMs = 1_760_000_000_000L },
                "companion.capabilities" => new
                {
                    sdkInt = 35,
                    versionName = "2.0.0",
                    versionCode = 1L,
                    contactsGranted = true,
                    callLogGranted = true,
                    smsGranted = true,
                    storageGranted = true,
                    supportedVideoCodecs = new[] { "h264" },
                    supportedAudioCodecs = new[] { "opus" },
                },
                "pim.contacts.export" => new { items = new[] { new { displayName = "Alice Helper", phoneNumber = "+15550101", accountName = "Local" } } },
                "pim.calllog.export" => new { items = new[] { new { number = "+15550101", cachedName = "Alice", dateUnixMs = 1_760_000_000_000L, durationSeconds = 42L, callType = "Incoming" } } },
                "pim.sms.export" => new { items = new[] { new { address = "+15550101", body = "Verify code 0000", dateUnixMs = 1_760_000_000_000L, messageType = "Inbox" } } },
                "backup.roots" => new { items = new[] { new { id = "primary", label = "Internal Storage", rootPath = "/storage/emulated/0", freeBytes = 1024L, totalBytes = 2048L, requiresSafConsent = false } } },
                _ => throw new InvalidOperationException($"Unexpected method {method}"),
            };

            var resp = JsonSerializer.SerializeToUtf8Bytes(new { id, ok = true, result = resultObj });
            await WriteFrameAsync(stream, CompanionFrameType.RpcResponse, resp);
        }
    }

    private static async Task WriteFrameAsync(Stream stream, CompanionFrameType type, byte[] payload)
    {
        var encoded = CompanionFrameCodec.Encode(new CompanionFrame(type, payload));
        await stream.WriteAsync(encoded.Value);
        await stream.FlushAsync();
    }

    private static async Task<CompanionFrame> ReadFrameAsync(Stream stream)
    {
        var header = new byte[5];
        var read = 0;
        while (read < header.Length)
        {
            var n = await stream.ReadAsync(header.AsMemory(read));
            Assert.True(n > 0);
            read += n;
        }

        var total = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var payload = new byte[total - 1];
        read = 0;
        while (read < payload.Length)
        {
            var n = await stream.ReadAsync(payload.AsMemory(read));
            Assert.True(n > 0);
            read += n;
        }

        return new CompanionFrame((CompanionFrameType)header[4], payload);
    }

    private sealed class LoopbackForwardAdbStub(int port) : IAdbClient
    {
        public bool RemoveForwardCalled { get; private set; }

        public Task<Result> LaunchCompanionServiceAsync(
            DeviceSerial serial,
            AndroidPackageName packageName,
            string serviceClassName,
            CompanionToken sessionToken,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result<int>> ForwardLocalAbstractAsync(
            DeviceSerial serial,
            string abstractSocketName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<int>.Success(port));

        public Task<Result> RemovePortForwardAsync(
            DeviceSerial serial,
            AdbPortForwardRule rule,
            CancellationToken cancellationToken = default)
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

    private sealed class CapturingProcessRunner : IProcessRunner
    {
        public ProcessRequest? LastRequest { get; private set; }
        public string NextStdout { get; set; } = string.Empty;

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new ProcessResult { ExitCode = 0, StandardOutput = NextStdout });
        }
    }

    private sealed class StaticToolRegistry : IToolRegistry
    {
        public ToolInfo Adb { get; } = new() { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = OperatingSystem.IsWindows() ? @"C:\Sdk\adb.exe" : "/usr/bin/adb", Version = "35.0.2" };
        public ToolInfo Fastboot { get; } = ToolInfo.NotChecked(ToolKind.Fastboot);
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => kind == ToolKind.Adb ? Adb : Fastboot;
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolInfo>>([Adb, Fastboot]);
    }

    private sealed class RecordingRpcLogger<T> : ILogger<T>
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
            var msg = formatter(state, exception);
            lock (_sync)
            {
                _entries.Add($"[{logLevel}] {msg}");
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

    private sealed class StaticSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }
}
