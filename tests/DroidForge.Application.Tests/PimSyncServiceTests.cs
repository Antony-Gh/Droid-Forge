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

public sealed class PimSyncServiceTests : IDisposable
{
    private readonly string _tempDir;

    public PimSyncServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-pim-tests-" + Guid.NewGuid().ToString("N"));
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
    public void PimContentQueryParser_ParsesContactsSmsWithCommasAndCallLogsCleanly()
    {
        const string contactsRaw = """
            Row: 0 _id=1, display_name=Alice Smith, number=+1-555-0100, account_name=user@example.com
            Row: 1 _id=2, display_name=NULL, number=+1-555-0199
            """;

        var contacts = PimContentQueryParser.ParseContacts(contactsRaw);
        Assert.Equal(2, contacts.Count);
        Assert.Equal("Alice Smith", contacts[0].DisplayName);
        Assert.Equal("+1-555-0100", contacts[0].PhoneNumber);
        Assert.Equal("user@example.com", contacts[0].AccountName);
        Assert.Null(contacts[1].DisplayName);
        Assert.Equal("+1-555-0199", contacts[1].PhoneNumber);

        const string smsRaw = """
            Row: 0 _id=10, address=+15550100, date=1733550000000, type=1, body=Hey, see you at 5pm!
            Row: 1 _id=11, address=+15550101, date=1733550060000, type=2, body=On my way
            """;

        var sms = PimContentQueryParser.ParseSmsMessages(smsRaw);
        Assert.Equal(2, sms.Count);
        Assert.Equal("Inbox", sms[0].MessageType);
        Assert.Equal("Hey, see you at 5pm!", sms[0].Body);
        Assert.Equal("Sent", sms[1].MessageType);

        const string callsRaw = """
            Row: 0 _id=4, number=+15550100, name=Alice, date=1733550000000, duration=42, type=3
            """;

        var calls = PimContentQueryParser.ParseCallLogs(callsRaw);
        var call = Assert.Single(calls);
        Assert.Equal("Missed", call.CallType);
        Assert.Equal(42, call.DurationSeconds);

        Assert.Empty(PimContentQueryParser.ParseContacts("No result found.\n"));
    }

    [Fact]
    public async Task PimSyncService_EnforcesUsbOnlyPolicyAndConfirmationGateBeforeWritingAtomicJson()
    {
        var usbDevice = new AndroidDevice
        {
            Serial = "PIX8USB",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };

        var wirelessDevice = usbDevice with { Serial = "192.168.1.50:5555", ConnectionType = ConnectionType.WirelessTls };
        var registry = new StubRegistry([usbDevice, wirelessDevice]);
        var confirmation = new StubConfirmation();
        var service = new PimSyncService(new StubAdbClient(), registry, confirmation);

        var outPath = Path.Combine(_tempDir, "pim-export.json");

        // 1. Wireless connection must be refused by USB-only policy
        var wirelessRes = await service.ExportUsbPimBundleAsync(wirelessDevice.Serial, outPath);
        Assert.False(wirelessRes.IsSuccess);
        Assert.Equal(ErrorCode.PermissionDenied, wirelessRes.Error.Code);

        // 2. Declined confirmation must not read/write PII
        confirmation.NextApprove = false;
        var declinedRes = await service.ExportUsbPimBundleAsync(usbDevice.Serial, outPath);
        Assert.False(declinedRes.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, declinedRes.Error.Code);
        Assert.False(File.Exists(outPath));

        // 3. Approved USB export writes atomic verified JSON + companion RFC-4180 CSVs
        confirmation.NextApprove = true;
        var okRes = await service.ExportUsbPimBundleWithCsvAsync(usbDevice.Serial, outPath, maskSerialInOutput: true);
        Assert.True(okRes.IsSuccess);
        Assert.Equal(1, okRes.Value.ContactCount);
        Assert.Equal(1, okRes.Value.SmsCount);
        Assert.Equal(1, okRes.Value.CallLogCount);
        Assert.True(File.Exists(outPath));
        Assert.NotNull(okRes.Value.CsvPaths);
        Assert.Equal(3, okRes.Value.CsvPaths!.Count);
        Assert.All(okRes.Value.CsvPaths!, path => Assert.True(File.Exists(path)));

        var smsCsvText = await File.ReadAllTextAsync(okRes.Value.CsvPaths![1]);
        Assert.Contains("Address,TimestampUtc,Type,Body", smsCsvText);
        Assert.Contains("Hello", smsCsvText);

        using var jsonDoc = JsonDocument.Parse(await File.ReadAllTextAsync(outPath));
        Assert.Equal(SerialMasker.Mask("PIX8USB"), jsonDoc.RootElement.GetProperty("deviceSerial").GetString());
    }

    [Fact]
    public async Task ExportUsbPimBundleAsync_RejectsReservedHostFileName()
    {
        var usbDevice = new AndroidDevice
        {
            Serial = "PIX8USB",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        var service = new PimSyncService(new StubAdbClient(), new StubRegistry([usbDevice]), new StubConfirmation { NextApprove = true });
        var reservedPath = Path.Combine(_tempDir, "CON.json");

        var res = await service.ExportUsbPimBundleAsync(usbDevice.Serial, reservedPath);
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
        Assert.False(File.Exists(reservedPath));
    }

    [Fact]
    public async Task PimSyncService_BlocksCompanionCsvSymlinkEscapeBeforeWriting()
    {
        var usbDevice = new AndroidDevice
        {
            Serial = "PIX8USB",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        var outsideTarget = Path.Combine(_tempDir, "outside.csv");
        await File.WriteAllTextAsync(outsideTarget, "ORIGINAL");

        var csvDir = Path.Combine(_tempDir, "pim-out");
        Directory.CreateDirectory(csvDir);
        var contactsCsvSymlink = Path.Combine(csvDir, "bundle-contacts.csv");
        var createdSymlink = false;
        try
        {
            File.CreateSymbolicLink(contactsCsvSymlink, outsideTarget);
            createdSymlink = true;
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }

        if (!createdSymlink)
        {
            return;
        }

        var service = new PimSyncService(new StubAdbClient(), new StubRegistry([usbDevice]), new StubConfirmation { NextApprove = true });
        var jsonPath = Path.Combine(csvDir, "bundle.json");
        var res = await service.ExportUsbPimBundleWithCsvAsync(usbDevice.Serial, jsonPath);

        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, res.Error.Code);
        Assert.Equal("ORIGINAL", await File.ReadAllTextAsync(outsideTarget));
    }

    private sealed class StubConfirmation : IConfirmationService
    {
        public bool NextApprove { get; set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(NextApprove);
    }

    private sealed class StubRegistry(IReadOnlyList<AndroidDevice> devices) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => devices;
        public AndroidDevice? SelectedDevice => devices.FirstOrDefault();
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class StubAdbClient : IAdbClient
    {
        public Task<Result<string>> QueryContentProviderAsync(DeviceSerial serial, PimDataKind kind, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success(kind switch
            {
                PimDataKind.Contacts => "Row: 0 display_name=Bob, number=+15551234",
                PimDataKind.SmsMessages => "Row: 0 address=+15551234, date=1733550000000, type=1, body=Hello",
                PimDataKind.CallLogs => "Row: 0 number=+15551234, name=Bob, date=1733550000000, duration=15, type=1",
                _ => "No result found.",
            }));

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
