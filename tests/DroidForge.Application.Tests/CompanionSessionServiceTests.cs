using System.Text.Json;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class CompanionSessionServiceTests
{
    private static readonly string SampleSha256 = new('A', 64);

    [Fact]
    public async Task OpenVerifiedSessionAsync_RequiresVerifiedStateBeforeOpeningRpcSocket()
    {
        var verifier = new StubCompanionVerifier();
        var rpc = new StubCompanionRpcClient();
        var settings = new StubSettingsService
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

        var sut = new CompanionSessionService(verifier, rpc, settings);

        // Unverified / Mismatch -> blocked without touching RPC socket
        verifier.NextState = CompanionVerificationState.Mismatch;
        var blocked = await sut.OpenVerifiedSessionAsync("DEV_COMP1");
        Assert.False(blocked.IsSuccess);
        Assert.Equal(ErrorCode.VerificationFailed, blocked.Error.Code);
        Assert.Equal(0, rpc.OpenCalls);

        // Verified -> opens RPC session with a fresh 256-bit token
        verifier.NextState = CompanionVerificationState.Verified;
        var opened = await sut.OpenVerifiedSessionAsync("DEV_COMP1");
        Assert.True(opened.IsSuccess);
        Assert.Equal(1, rpc.OpenCalls);
        Assert.Equal("com.droidforge.companion", rpc.LastPackage?.Value);
        Assert.Equal(CompanionToken.HexLength, rpc.LastToken?.ExposeSecret().Length);
        await opened.Value.DisposeAsync();
    }

    [Fact]
    public async Task PimSyncService_UsesVerifiedCompanionForGrantedDatasetsAndFallsBackToAdbForUngranted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"droidforge-pim-comp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var adb = new StubPimAdbClient();
            var session = new StubCompanionSession
            {
                Capabilities = new CompanionCapabilities(35, "2.0.0", 1, ContactsGranted: true, CallLogGranted: false, SmsGranted: false, StorageGranted: true, ["h264"], ["opus"]),
                Contacts = [new PimContactEntry("Companion Contact", "+15551234", "Google")],
            };
            var sessionSvc = new StubSessionService(session);
            var registry = new StubOnlineUsbRegistry("DEV_USB1");
            var sut = new PimSyncService(adb, registry, new AlwaysConfirm(), TimeProvider.System, sessionSvc);

            var destJson = Path.Combine(tempDir, "pim-export.json");
            var res = await sut.ExportUsbPimBundleAsync("DEV_USB1", destJson, includeContacts: true, includeSms: false, includeCallLogs: true);
            Assert.True(res.IsSuccess);
            Assert.Equal(1, res.Value.ContactCount);
            Assert.Equal(1, res.Value.CallLogCount);
            // Contacts came from companion, so ADB content query ran ONLY for CallLogs (CallLogGranted = false fallback)
            Assert.DoesNotContain(PimDataKind.Contacts, adb.QueriedKinds);
            Assert.Contains(PimDataKind.CallLogs, adb.QueriedKinds);

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(destJson));
            Assert.Equal("Companion Contact", json.RootElement.GetProperty("contacts")[0].GetProperty("displayName").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class StubCompanionVerifier : ICompanionVerificationService
    {
        public CompanionVerificationState NextState { get; set; } = CompanionVerificationState.Verified;

        public Task<Result<CompanionVerificationResult>> InspectCompanionAsync(
            string serial,
            CompanionHelperProfile? profile,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                NextState,
                CompanionVerificationSource.DumpsysSignatures,
                "Stub verification",
                [])));
    }

    private sealed class StubCompanionRpcClient : ICompanionRpcClient
    {
        public int OpenCalls { get; private set; }
        public AndroidPackageName? LastPackage { get; private set; }
        public CompanionToken? LastToken { get; private set; }

        public Task<Result<ICompanionSession>> OpenSessionAsync(
            DeviceSerial serial,
            AndroidPackageName packageName,
            CompanionToken token,
            string? serviceClassName = null,
            CancellationToken cancellationToken = default)
        {
            OpenCalls++;
            LastPackage = packageName;
            LastToken = token;
            return Task.FromResult(Result<ICompanionSession>.Success(new StubCompanionSession()));
        }
    }

    private sealed class StubSessionService(ICompanionSession session) : ICompanionSessionService
    {
        public Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(
            string serial,
            CompanionHelperProfile? profileOverride = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ICompanionSession>.Success(session));
    }

    private sealed class StubCompanionSession : ICompanionSession
    {
        public DeviceSerial DeviceSerial { get; } = DeviceSerial.Create("DEV_USB1");
        public int LocalForwardPort => 50111;
        public CompanionCapabilities Capabilities { get; init; } = new(35, "2.0.0", 1, true, true, true, true, [], []);
        public IReadOnlyList<PimContactEntry> Contacts { get; init; } = [];

        public Task<Result<long>> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<long>.Success(1));
        public Task<Result<CompanionCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<CompanionCapabilities>.Success(Capabilities));
        public Task<Result<IReadOnlyList<PimContactEntry>>> ExportContactsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<PimContactEntry>>.Success(Contacts));
        public Task<Result<IReadOnlyList<PimCallLogEntry>>> ExportCallLogsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<PimCallLogEntry>>.Success([]));
        public Task<Result<IReadOnlyList<PimSmsEntry>>> ExportSmsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<PimSmsEntry>>.Success([]));
        public Task<Result<IReadOnlyList<CompanionBackupRoot>>> GetBackupRootsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<IReadOnlyList<CompanionBackupRoot>>.Success([]));
        public Task<Result<long>> StreamBackupFileAsync(string remotePath, Stream destination, IProgress<long>? bytesProgress = null, CancellationToken cancellationToken = default) => Task.FromResult(Result<long>.Success(0));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubPimAdbClient : IAdbClient
    {
        public List<PimDataKind> QueriedKinds { get; } = [];

        public Task<Result<string>> QueryContentProviderAsync(DeviceSerial serial, PimDataKind kind, CancellationToken cancellationToken = default)
        {
            QueriedKinds.Add(kind);
            var raw = kind == PimDataKind.CallLogs
                ? "Row: 0 number=+15559999, name=ADB Fallback, date=1760000000000, duration=15, type=2\n"
                : string.Empty;
            return Task.FromResult(Result<string>.Success(raw));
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

    private sealed class StubOnlineUsbRegistry(string serial) : IDeviceRegistry
    {
        private readonly AndroidDevice _device = new()
        {
            Serial = serial,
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

    private sealed class AlwaysConfirm : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default)
        {
            Current = updated;
            return Task.FromResult(Result.Success());
        }
    }
}
