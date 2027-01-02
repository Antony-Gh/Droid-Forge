using System.Text.Json;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Cli.Tests;

public sealed class CliCommandDispatcherTests : IDisposable
{
    private readonly string _tempDir;

    public CliCommandDispatcherTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-cli-tests-" + Guid.NewGuid().ToString("N"));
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
    public async Task ExecuteAsync_HelpAndUnknownVerbsReturnDeterministicExitCodes()
    {
        var (dispatcher, stdout, stderr) = CreateDispatcher(adbAvailable: true, devices: []);

        Assert.Equal(0, await dispatcher.ExecuteAsync(["--help"]));
        Assert.Contains("droidforge-cli", stdout.ToString());

        Assert.Equal(2, await dispatcher.ExecuteAsync(["nonsense-verb"]));
        Assert.Contains("Unknown command", stderr.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_DevicesAndHealthJsonEmitValidStructuredJson()
    {
        var sample = new AndroidDevice
        {
            Serial = "PIX9CLI",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 9", AndroidVersion = "15", SdkLevel = 35 },
        };

        var (dispatcher, stdout, _) = CreateDispatcher(adbAvailable: true, devices: [sample]);

        Assert.Equal(0, await dispatcher.ExecuteAsync(["devices", "--json"]));
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal("PIX9CLI", doc.RootElement[0].GetProperty("serial").GetString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await dispatcher.ExecuteAsync(["health", "--json"]));
        using var healthDoc = JsonDocument.Parse(stdout.ToString());
        Assert.True(healthDoc.RootElement.GetProperty("adb").GetProperty("isAvailable").GetBoolean());
        Assert.Equal(1, healthDoc.RootElement.GetProperty("authorizedDevices").GetInt32());
    }

    [Fact]
    public async Task ExecuteAsync_FleetRunRequiresYesAndWritesReportWhenApproved()
    {
        var sample = new AndroidDevice
        {
            Serial = "CLI1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };

        var profilePath = Path.Combine(_tempDir, "profile.json");
        var reportOutPath = Path.Combine(_tempDir, "report.json");
        await File.WriteAllTextAsync(profilePath, DeviceProfileSerializer.Serialize(new DeviceProfile
        {
            SchemaVersion = 1,
            Name = "CLI Profile",
            DisablePackages = ["com.google.android.feedback"],
        }));

        var (dispatcher1, _, stderr1) = CreateDispatcher(adbAvailable: true, devices: [sample]);
        Assert.Equal(2, await dispatcher1.ExecuteAsync(["fleet-run", "--profile", profilePath]));
        Assert.Contains("--yes", stderr1.ToString());

        var (dispatcher2, stdout2, _) = CreateDispatcher(adbAvailable: true, devices: [sample]);
        var code = await dispatcher2.ExecuteAsync(["fleet-run", "--profile", profilePath, "--out", reportOutPath, "--yes"]);
        Assert.Equal(0, code);
        Assert.True(File.Exists(reportOutPath));
        Assert.Contains("CLI Profile", stdout2.ToString());

        var (dispatcher3, _, stderr3) = CreateDispatcher(adbAvailable: true, devices: [sample]);
        var errCode = await dispatcher3.ExecuteAsync(["fleet-run", "--profile", profilePath, "--out", _tempDir, "--yes"]);
        Assert.Equal(4, errCode);
        Assert.Contains("Error writing fleet report", stderr3.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_JsonModeErrorsEmitStructuredJsonToStdoutAndLeaveStderrEmpty()
    {
        // 1. devices --json when refresh fails
        var (devDisp, devOut, devErr) = CreateDispatcher(adbAvailable: false, devices: [], refreshFailure: true);
        Assert.Equal(3, await devDisp.ExecuteAsync(["devices", "--json"]));
        Assert.Equal(string.Empty, devErr.ToString());
        using (var doc = JsonDocument.Parse(devOut.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("ToolNotFound", err.GetProperty("code").GetString());
            Assert.Equal("devices", err.GetProperty("command").GetString());
            Assert.Equal(3, err.GetProperty("exitCode").GetInt32());
        }

        // 2. info --json missing --serial & missing device
        var (infoDisp1, infoOut1, infoErr1) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await infoDisp1.ExecuteAsync(["info", "--json"]));
        Assert.Equal(string.Empty, infoErr1.ToString());
        using (var doc = JsonDocument.Parse(infoOut1.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("InvalidUsage", err.GetProperty("code").GetString());
            Assert.Equal("info", err.GetProperty("command").GetString());
            Assert.Equal(2, err.GetProperty("exitCode").GetInt32());
        }

        var (infoDisp2, infoOut2, infoErr2) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(3, await infoDisp2.ExecuteAsync(["info", "--serial", "MISSING1", "--json"]));
        Assert.Equal(string.Empty, infoErr2.ToString());
        using (var doc = JsonDocument.Parse(infoOut2.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("DeviceNotFound", err.GetProperty("code").GetString());
            Assert.Equal("info", err.GetProperty("command").GetString());
            Assert.Equal(3, err.GetProperty("exitCode").GetInt32());
            Assert.Equal("MISSING1", err.GetProperty("serial").GetString());
        }

        // 3. health --json preserves diagnostic JSON output even when ADB unavailable (exit 3, empty stderr)
        var (healthDisp, healthOut, healthErr) = CreateDispatcher(adbAvailable: false, devices: []);
        Assert.Equal(3, await healthDisp.ExecuteAsync(["health", "--json"]));
        Assert.Equal(string.Empty, healthErr.ToString());
        using (var doc = JsonDocument.Parse(healthOut.ToString()))
        {
            Assert.False(doc.RootElement.GetProperty("adb").GetProperty("isAvailable").GetBoolean());
        }

        // 4. fleet-run --json error paths emit structured JSON with empty stderr
        var (fleetDisp, fleetOut, fleetErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await fleetDisp.ExecuteAsync(["fleet-run", "--profile", "p.json", "--json"]));
        Assert.Equal(string.Empty, fleetErr.ToString());
        using (var doc = JsonDocument.Parse(fleetOut.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("ConfirmationRequired", err.GetProperty("code").GetString());
            Assert.Equal("fleet-run", err.GetProperty("command").GetString());
            Assert.Equal(2, err.GetProperty("exitCode").GetInt32());
        }
    }

    [Fact]
    public async Task ExecuteAsync_ScreenshotBugreportAndInstallJsonSupportSuccessAndErrorEnvelopes()
    {
        var shotPath = Path.Combine(_tempDir, "screen.png");
        var bugPath = Path.Combine(_tempDir, "bugreport.zip");
        var apkPath = Path.Combine(_tempDir, "app.apk");
        await File.WriteAllBytesAsync(apkPath, "PK-APK"u8.ToArray());

        // 1. screenshot --json success & error
        var (shotDisp, shotOut, shotErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await shotDisp.ExecuteAsync(["screenshot", "--serial", "SER1", "--out", shotPath, "--json"]));
        Assert.Equal(string.Empty, shotErr.ToString());
        using (var doc = JsonDocument.Parse(shotOut.ToString()))
        {
            Assert.Equal("screenshot", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal("SER1", doc.RootElement.GetProperty("serial").GetString());
            Assert.Equal(Path.GetFullPath(shotPath), doc.RootElement.GetProperty("outputPath").GetString());
            Assert.Equal(3L, doc.RootElement.GetProperty("sizeBytes").GetInt64());
        }

        var (shotUsageDisp, shotUsageOut, shotUsageErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await shotUsageDisp.ExecuteAsync(["screenshot", "--json"]));
        Assert.Equal(string.Empty, shotUsageErr.ToString());
        using (var doc = JsonDocument.Parse(shotUsageOut.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("InvalidUsage", err.GetProperty("code").GetString());
            Assert.Equal("screenshot", err.GetProperty("command").GetString());
            Assert.Equal(2, err.GetProperty("exitCode").GetInt32());
        }

        // 2. bugreport --json success & failure
        var (bugDisp, bugOut, bugErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await bugDisp.ExecuteAsync(["bugreport", "--serial", "SER1", "--out", bugPath, "--yes", "--json"]));
        Assert.Equal(string.Empty, bugErr.ToString());
        using (var doc = JsonDocument.Parse(bugOut.ToString()))
        {
            Assert.Equal("bugreport", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal("SER1", doc.RootElement.GetProperty("serial").GetString());
            Assert.Equal(Path.GetFullPath(bugPath), doc.RootElement.GetProperty("outputPath").GetString());
            Assert.Equal(3L, doc.RootElement.GetProperty("sizeBytes").GetInt64());
        }

        var (bugFailDisp, bugFailOut, bugFailErr) = CreateDispatcher(adbAvailable: true, devices: [], bugreportFailure: true);
        Assert.Equal(3, await bugFailDisp.ExecuteAsync(["bugreport", "--serial", "SER1", "--out", bugPath, "--yes", "--json"]));
        Assert.Equal(string.Empty, bugFailErr.ToString());
        using (var doc = JsonDocument.Parse(bugFailOut.ToString()))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("DeviceNotFound", err.GetProperty("code").GetString());
            Assert.Equal("bugreport", err.GetProperty("command").GetString());
            Assert.Equal(3, err.GetProperty("exitCode").GetInt32());
        }

        // 3. install --json success & plain-text compatibility preserved
        var (instDisp, instOut, instErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await instDisp.ExecuteAsync(["install", "--serial", "SER1", "--apk", apkPath, "--replace", "--grant", "--yes", "--json"]));
        Assert.Equal(string.Empty, instErr.ToString());
        using (var doc = JsonDocument.Parse(instOut.ToString()))
        {
            Assert.Equal("install", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal("SER1", doc.RootElement.GetProperty("serial").GetString());
            Assert.True(doc.RootElement.GetProperty("replaceExisting").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("grantRuntimePermissions").GetBoolean());
            Assert.Equal("Success", doc.RootElement.GetProperty("summary").GetString());
        }

        var (plainDisp, plainOut, plainErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await plainDisp.ExecuteAsync(["screenshot", "--serial", "SER1", "--out", shotPath]));
        Assert.Equal(string.Empty, plainErr.ToString());
        Assert.Equal(Path.GetFullPath(shotPath), plainOut.ToString().Trim());
    }

    [Fact]
    public async Task ExecuteAsync_PackagesForwardAndMeminfo_EmitStructuredJsonAndValidateErrors()
    {
        // 1. packages --scope user --json & invalid scope JSON error
        var (pkgDisp, pkgOut, pkgErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await pkgDisp.ExecuteAsync(["packages", "--serial", "SER1", "--scope", "user", "--json"]));
        Assert.Equal(string.Empty, pkgErr.ToString());
        using (var doc = JsonDocument.Parse(pkgOut.ToString()))
        {
            Assert.Equal("packages", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal("User", doc.RootElement.GetProperty("scope").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("com.example.user", doc.RootElement.GetProperty("packages")[0].GetProperty("packageName").GetString());
        }

        var (badScopeDisp, badScopeOut, badScopeErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await badScopeDisp.ExecuteAsync(["packages", "--serial", "SER1", "--scope", "bogus", "--json"]));
        Assert.Equal(string.Empty, badScopeErr.ToString());
        using (var doc = JsonDocument.Parse(badScopeOut.ToString()))
        {
            Assert.Equal("InvalidUsage", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // 2. forward --json & plain text
        var (fwdDisp, fwdOut, fwdErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await fwdDisp.ExecuteAsync(["forward", "--serial", "SER1", "--json"]));
        Assert.Equal(string.Empty, fwdErr.ToString());
        using (var doc = JsonDocument.Parse(fwdOut.ToString()))
        {
            Assert.Equal("forward", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal(8080, doc.RootElement.GetProperty("rules")[0].GetProperty("hostPort").GetInt32());
        }

        // 3. meminfo --json & plain text
        var (memDisp, memOut, memErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await memDisp.ExecuteAsync(["meminfo", "--serial", "SER1", "--json"]));
        Assert.Equal(string.Empty, memErr.ToString());
        using (var doc = JsonDocument.Parse(memOut.ToString()))
        {
            Assert.Equal("meminfo", doc.RootElement.GetProperty("command").GetString());
            Assert.Equal(8_388_608L, doc.RootElement.GetProperty("totalRamKilobytes").GetInt64());
            Assert.Equal("com.android.systemui", doc.RootElement.GetProperty("topProcesses")[0].GetProperty("processName").GetString());
        }

        var (memUsageDisp, memUsageOut, memUsageErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await memUsageDisp.ExecuteAsync(["meminfo", "--json"]));
        Assert.Equal(string.Empty, memUsageErr.ToString());
        using (var doc = JsonDocument.Parse(memUsageOut.ToString()))
        {
            Assert.Equal("meminfo", doc.RootElement.GetProperty("error").GetProperty("command").GetString());
        }

        // 4. Plain-text output & device/service error exit codes (exit 2, 3, 4)
        var (pkgPlainDisp, pkgPlainOut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await pkgPlainDisp.ExecuteAsync(["packages", "--serial", "SER1"]));
        Assert.Contains("com.example.user\tuser\tenabled", pkgPlainOut.ToString());
        Assert.Contains("com.android.settings\tsystem\tarchived", pkgPlainOut.ToString());

        var (pkgArchDisp, pkgArchOut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await pkgArchDisp.ExecuteAsync(["packages", "--serial", "SER1", "--scope", "archived", "--json"]));
        using (var doc = JsonDocument.Parse(pkgArchOut.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("com.android.settings", doc.RootElement.GetProperty("packages")[0].GetProperty("packageName").GetString());
        }

        var (fwdPlainDisp, fwdPlainOut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await fwdPlainDisp.ExecuteAsync(["forward", "--serial", "SER1"]));
        Assert.Contains("8080", fwdPlainOut.ToString());

        var (fwdEmptyDisp, fwdEmptyOut, _) = CreateDispatcher(adbAvailable: true, devices: [], forwardRulesOverride: []);
        Assert.Equal(0, await fwdEmptyDisp.ExecuteAsync(["forward", "--serial", "SER1"]));
        Assert.Contains("No active ADB forward or reverse tunnels.", fwdEmptyOut.ToString());

        var (fwdMissingDisp, _, fwdMissingErr) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await fwdMissingDisp.ExecuteAsync(["forward"]));
        Assert.Contains("Usage:", fwdMissingErr.ToString());

        var (memPlainDisp, memPlainOut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await memPlainDisp.ExecuteAsync(["meminfo", "--serial", "SER1"]));
        Assert.Contains("Total RAM:", memPlainOut.ToString());
        Assert.Contains("com.android.systemui", memPlainOut.ToString());

        var (memOffDisp, memOffOut, memOffErr) = CreateDispatcher(adbAvailable: true, devices: [], failDeviceLookup: true);
        Assert.Equal(3, await memOffDisp.ExecuteAsync(["meminfo", "--serial", "MISSING", "--json"]));
        Assert.Equal(string.Empty, memOffErr.ToString());
        using (var doc = JsonDocument.Parse(memOffOut.ToString()))
        {
            Assert.Equal("DeviceOffline", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        var (memNoSvcDisp, memNoSvcOut, memNoSvcErr) = CreateDispatcher(adbAvailable: true, devices: [], includeRepairCenter: false);
        Assert.Equal(4, await memNoSvcDisp.ExecuteAsync(["meminfo", "--serial", "SER1", "--json"]));
        Assert.Equal(string.Empty, memNoSvcErr.ToString());
        using (var doc = JsonDocument.Parse(memNoSvcOut.ToString()))
        {
            Assert.Equal(4, doc.RootElement.GetProperty("error").GetProperty("exitCode").GetInt32());
        }
    }

    [Fact]
    public async Task ExecuteAsync_UnknownVerbJson_AndReservedHostOutputPath_ReturnStructuredErrors()
    {
        var (dispatcher, stdout, stderr) = CreateDispatcher(adbAvailable: true, devices: []);

        Assert.Equal(2, await dispatcher.ExecuteAsync(["mystery-cmd", "--json"]));
        Assert.Equal(string.Empty, stderr.ToString());
        using (var doc = JsonDocument.Parse(stdout.ToString()))
        {
            Assert.Equal("UnknownCommand", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        stdout.GetStringBuilder().Clear();
        var reservedPath = Path.Combine(_tempDir, "CON.png");
        Assert.Equal(2, await dispatcher.ExecuteAsync(["screenshot", "--serial", "SER1", "--out", reservedPath, "--json"]));
        using (var doc = JsonDocument.Parse(stdout.ToString()))
        {
            Assert.Equal(nameof(ErrorCode.ValidationFailed), doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task ExecuteAsync_RootCommandsSupportProbeYesGatingModulesDumpBackupInspectAndDmesg()
    {
        var (dProbe, outProbe, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dProbe.ExecuteAsync(["root", "probe", "--serial", "PIX9CLI", "--json"]));
        using (var doc = JsonDocument.Parse(outProbe.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("isSuBinaryPresent").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("isRootGranted").GetBoolean());
        }

        // Verify / modules / dmesg require --yes
        var (dGate, outGate, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dGate.ExecuteAsync(["root", "verify", "--serial", "PIX9CLI", "--json"]));
        using (var doc = JsonDocument.Parse(outGate.ToString()))
        {
            Assert.Equal("ConfirmationRequired", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        var (dVerify, outVerify, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dVerify.ExecuteAsync(["root", "verify", "--serial", "PIX9CLI", "--yes", "--json"]));
        using (var doc = JsonDocument.Parse(outVerify.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("isRootGranted").GetBoolean());
        }

        var (dMods, outMods, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dMods.ExecuteAsync(["root", "modules", "--serial", "PIX9CLI", "--yes", "--json"]));
        using (var doc = JsonDocument.Parse(outMods.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
        }

        var (dToggle, outToggle, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dToggle.ExecuteAsync(["root", "module-disable", "--serial", "PIX9CLI", "--id", "zygisk_lsposed", "--yes", "--json"]));
        Assert.Contains("OK", outToggle.ToString());

        var (dDump, outDump, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dDump.ExecuteAsync(["root", "dump-boot", "--serial", "PIX9CLI", "--partition", "init_boot", "--out", _tempDir, "--yes", "--json"]));
        Assert.Contains("init_boot_a", outDump.ToString());

        var (dBak, outBak, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dBak.ExecuteAsync(["root", "backup-app", "--serial", "PIX9CLI", "--package", "com.example.app", "--out", _tempDir, "--yes", "--json"]));
        Assert.Contains("com.example.app", outBak.ToString());

        var (dInsp, outInsp, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dInsp.ExecuteAsync(["root", "app-inspect", "--serial", "PIX9CLI", "--package", "com.example.app", "--yes", "--json"]));
        using (var doc = JsonDocument.Parse(outInsp.ToString()))
        {
            Assert.Equal("/data/user/0/com.example.app", doc.RootElement.GetProperty("rootPath").GetString());
        }

        var (dDmesg, outDmesg, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dDmesg.ExecuteAsync(["root", "dmesg", "--serial", "PIX9CLI", "--yes", "--json"]));
        Assert.Contains("dmesg cli line", outDmesg.ToString());

        var (dPref, outPref, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPref.ExecuteAsync(["root", "read-pref", "--serial", "PIX9CLI", "--path", "/data/user/0/com.example.app/shared_prefs/prefs.xml", "--yes", "--json"]));
        using (var doc = JsonDocument.Parse(outPref.ToString()))
        {
            Assert.Equal("dark_mode", doc.RootElement.GetProperty("entries")[0].GetProperty("key").GetString());
        }

        var (dSql, outSql, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dSql.ExecuteAsync(["root", "sqlite-schema", "--serial", "PIX9CLI", "--path", "/data/user/0/com.example.app/databases/app.db", "--yes", "--json"]));
        using (var doc = JsonDocument.Parse(outSql.ToString()))
        {
            Assert.Equal("notes", doc.RootElement.GetProperty("schemaObjects")[0].GetProperty("name").GetString());
        }

        var (dSec, outSec, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dSec.ExecuteAsync(["root", "security", "--serial", "PIX9CLI", "--yes", "--json"]));
        using (var doc = JsonDocument.Parse(outSec.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("zygiskEnabled").GetBoolean());
            Assert.Equal("orange", doc.RootElement.GetProperty("verifiedBootState").GetString());
        }

        var (dLs, outLs, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dLs.ExecuteAsync(["root", "ls", "--serial", "PIX9CLI", "--path", "/data/adb", "--yes", "--json"]));
        Assert.Contains("/data/adb/modules", outLs.ToString());

        var rootRestoreDir = Path.Combine(_tempDir, "root-restore");
        Directory.CreateDirectory(rootRestoreDir);
        var (dRestoreNoConfirm, outRestoreNoConfirm, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dRestoreNoConfirm.ExecuteAsync(["root", "restore-app", "--serial", "PIX9CLI", "--backup-dir", rootRestoreDir, "--restore-apk", "--yes", "--json"]));
        Assert.Contains("--confirm-destructive", outRestoreNoConfirm.ToString(), StringComparison.Ordinal);

        var (dRestore, outRestore, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dRestore.ExecuteAsync(["root", "restore-app", "--serial", "PIX9CLI", "--backup-dir", rootRestoreDir, "--restore-apk", "--yes", "--confirm-destructive", "--json"]));
        Assert.Contains("chown -R", outRestore.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_FilesBackupPayloadAndCompanionCommandsAchieveFullHeadlessParity()
    {
        var uploadHostFile = Path.Combine(_tempDir, "upload.txt");
        await File.WriteAllTextAsync(uploadHostFile, "hello cli");

        // files: roots, ls, mkdir, get, put
        var (dRoots, outRoots, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dRoots.ExecuteAsync(["files", "roots", "--serial", "PIX9CLI", "--advanced", "--json"]));
        Assert.Contains("/sdcard", outRoots.ToString());

        var (dLs, outLs, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dLs.ExecuteAsync(["files", "ls", "--serial", "PIX9CLI", "--path", "/sdcard/Download", "--json"]));
        Assert.Contains("report.pdf", outLs.ToString());

        var (dMkdirNoYes, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dMkdirNoYes.ExecuteAsync(["files", "mkdir", "--serial", "PIX9CLI", "--parent", "/sdcard", "--name", ".AME"]));

        var (dMkdir, outMkdir, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dMkdir.ExecuteAsync(["files", "mkdir", "--serial", "PIX9CLI", "--parent", "/sdcard", "--name", ".AME", "--yes", "--json"]));
        Assert.Contains("/sdcard/.AME", outMkdir.ToString());

        var (dGet, outGet, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dGet.ExecuteAsync(["files", "get", "--serial", "PIX9CLI", "--remote", "/sdcard/Download/report.pdf", "--out", _tempDir, "--conflict", "rename", "--yes", "--json"]));
        Assert.Contains("Completed", outGet.ToString());

        var (dPut, outPut, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPut.ExecuteAsync(["files", "put", "--serial", "PIX9CLI", "--file", uploadHostFile, "--remote", "/sdcard/Download", "--yes", "--json"]));
        Assert.Contains("Completed", outPut.ToString());

        // backup: presets, list, create, verify, preview, restore
        var (dPresets, outPresets, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPresets.ExecuteAsync(["backup", "presets", "--json"]));
        Assert.Contains("/sdcard/Download", outPresets.ToString());

        var (dList, outList, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dList.ExecuteAsync(["backup", "list", "--json"]));
        Assert.Contains("bkp-001", outList.ToString());

        var (dCreate, outCreate, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dCreate.ExecuteAsync(["backup", "create", "--serial", "PIX9CLI", "--out", _tempDir, "--path", "/sdcard/Download", "--yes", "--json"]));
        Assert.Contains("bkp-created", outCreate.ToString());

        var (dVerify, outVerify, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dVerify.ExecuteAsync(["backup", "verify", "--target", "bkp-001", "--json"]));
        using (var doc = JsonDocument.Parse(outVerify.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("isValid").GetBoolean());
        }

        var (dPreview, outPreview, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPreview.ExecuteAsync(["backup", "preview", "--serial", "PIX9CLI", "--id", "bkp-001", "--json"]));
        Assert.Contains("Download/doc.pdf", outPreview.ToString());

        var (dBkpRestoreNoYes, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dBkpRestoreNoYes.ExecuteAsync(["backup", "restore", "--serial", "PIX9CLI", "--id", "bkp-001"]));

        var (dBkpRestore, outBkpRestore, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dBkpRestore.ExecuteAsync(["backup", "restore", "--serial", "PIX9CLI", "--id", "bkp-001", "--conflict", "overwrite", "--yes", "--json"]));
        using (var doc = JsonDocument.Parse(outBkpRestore.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("restoredFiles").GetInt32());
        }

        // companion: telemetry, clipboard-get, clipboard-set
        var (dTel, outTel, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dTel.ExecuteAsync(["companion", "telemetry", "--serial", "PIX9CLI", "--json"]));
        using (var doc = JsonDocument.Parse(outTel.ToString()))
        {
            Assert.Equal(92, doc.RootElement.GetProperty("batteryLevelPercent").GetInt32());
        }

        var (dClipGet, outClipGet, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dClipGet.ExecuteAsync(["companion", "clipboard-get", "--serial", "PIX9CLI", "--json"]));
        Assert.Contains("phone-clipboard-text", outClipGet.ToString());

        var (dClipSetNoYes, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dClipSetNoYes.ExecuteAsync(["companion", "clipboard-set", "--serial", "PIX9CLI", "--text", "abc"]));

        var (dClipSet, outClipSet, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dClipSet.ExecuteAsync(["companion", "clipboard-set", "--serial", "PIX9CLI", "--text", "hello phone", "--yes", "--json"]));
        Assert.Contains("true", outClipSet.ToString(), StringComparison.OrdinalIgnoreCase);

        // payload: inspect + extract
        var payloadPath = Path.Combine(_tempDir, "payload.bin");
        var partData = "ANDROID!CLI-TEST"u8.ToArray();
        await File.WriteAllBytesAsync(payloadPath, BuildTestCrAuPayload("init_boot", partData));

        var (dPayInsp, outPayInsp, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPayInsp.ExecuteAsync(["payload", "inspect", "--file", payloadPath, "--json"]));
        Assert.Contains("init_boot", outPayInsp.ToString());

        var payOutDir = Path.Combine(_tempDir, "extracted");
        var (dPayExt, outPayExt, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPayExt.ExecuteAsync(["payload", "extract", "--file", payloadPath, "--out", payOutDir, "--partition", "init_boot", "--yes", "--json"]));
        Assert.Contains("init_boot.img", outPayExt.ToString());
        Assert.Equal(partData, await File.ReadAllBytesAsync(Path.Combine(payOutDir, "init_boot.img")));
    }

    private static byte[] BuildTestCrAuPayload(string partitionName, byte[] rawBytes)
    {
        var partHash = System.Security.Cryptography.SHA256.HashData(rawBytes);
        var dataHash = System.Security.Cryptography.SHA256.HashData(rawBytes);

        // Minimal valid Protobuf encoding for InstallOperation & PartitionUpdate & DeltaArchiveManifest
        static void WriteVarint(Stream s, ulong v)
        {
            while (v >= 0x80) { s.WriteByte((byte)((v & 0x7F) | 0x80)); v >>= 7; }
            s.WriteByte((byte)v);
        }
        static void WriteTag(Stream s, int field, int wire) => WriteVarint(s, (ulong)((field << 3) | wire));
        static void WriteBytes(Stream s, int field, byte[] b) { WriteTag(s, field, 2); WriteVarint(s, (ulong)b.Length); s.Write(b); }

        using var extentMs = new MemoryStream();
        WriteTag(extentMs, 1, 0); WriteVarint(extentMs, 0); // start_block = 0
        WriteTag(extentMs, 2, 0); WriteVarint(extentMs, 1); // num_blocks = 1

        using var opMs = new MemoryStream();
        WriteTag(opMs, 1, 0); WriteVarint(opMs, 0); // type = REPLACE (0)
        WriteTag(opMs, 2, 0); WriteVarint(opMs, 0); // data_offset = 0
        WriteTag(opMs, 3, 0); WriteVarint(opMs, (ulong)rawBytes.Length); // data_length
        WriteBytes(opMs, 5, extentMs.ToArray()); // dst_extents (field 5)
        WriteBytes(opMs, 6, dataHash); // data_sha256_hash (field 6)

        using var infoMs = new MemoryStream();
        WriteTag(infoMs, 1, 0); WriteVarint(infoMs, (ulong)rawBytes.Length);
        WriteBytes(infoMs, 2, partHash);

        using var partMs = new MemoryStream();
        WriteBytes(partMs, 1, System.Text.Encoding.UTF8.GetBytes(partitionName));
        WriteBytes(partMs, 6, infoMs.ToArray()); // new_partition_info (field 6)
        WriteBytes(partMs, 8, opMs.ToArray()); // operations (field 8)

        using var manMs = new MemoryStream();
        WriteTag(manMs, 3, 0); WriteVarint(manMs, 4096); // block_size
        WriteTag(manMs, 12, 0); WriteVarint(manMs, 2); // minor_version
        WriteBytes(manMs, 13, partMs.ToArray()); // partitions
        var manifest = manMs.ToArray();

        using var finalMs = new MemoryStream();
        finalMs.Write("CrAU"u8);
        var u64 = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(u64, 2);
        finalMs.Write(u64);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(u64, (ulong)manifest.Length);
        finalMs.Write(u64);
        var u32 = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(u32, 0); // metadata signature size = 0
        finalMs.Write(u32);
        finalMs.Write(manifest);
        finalMs.Write(rawBytes);
        return finalMs.ToArray();
    }

    [Fact]
    public async Task ExecuteAsync_OdinCommandsSupportInfoDetectPitInspectValidateFlashAndWrapBoot()
    {
        var tarPath = Path.Combine(_tempDir, "AP_S928BXXU3AXE1_TEST.tar");
        await File.WriteAllBytesAsync(tarPath, [0, 0]);
        var bootImg = Path.Combine(_tempDir, "init_boot.img");
        await File.WriteAllBytesAsync(bootImg, "ANDROID!"u8.ToArray());

        var (dInfo, outInfo, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dInfo.ExecuteAsync(["odin", "info", "--serial", "SAM928", "--json"]));
        using (var doc = JsonDocument.Parse(outInfo.ToString()))
        {
            Assert.Equal("SM-S928B", doc.RootElement.GetProperty("model").GetString());
            Assert.Equal(3, doc.RootElement.GetProperty("swRevBinary").GetInt32());
        }

        var (dDetect, outDetect, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dDetect.ExecuteAsync(["odin", "detect", "--transport", "loke", "--json"]));
        Assert.Contains("NativeLokeUsb", outDetect.ToString());

        var (dPit, outPit, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPit.ExecuteAsync(["odin", "pit", "--transport", "loke", "--json"]));
        using (var doc = JsonDocument.Parse(outPit.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("entryCount").GetInt32());
        }

        var (dInsp, outInsp, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dInsp.ExecuteAsync(["odin", "inspect", "--file", tarPath, "--slot", "ap", "--json"]));
        using (var doc = JsonDocument.Parse(outInsp.ToString()))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("swRevBinary").GetInt32());
        }

        var (dVal, outVal, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dVal.ExecuteAsync(["odin", "validate", "--ap", tarPath, "--serial", "SAM928", "--transport", "loke", "--json"]));
        using (var doc = JsonDocument.Parse(outVal.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("canFlash").GetBoolean());
        }

        // flash requires --yes AND --confirm-destructive
        var (dFlashNoYes, outFlashNoYes, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dFlashNoYes.ExecuteAsync(["odin", "flash", "--ap", tarPath, "--json"]));
        using (var doc = JsonDocument.Parse(outFlashNoYes.ToString()))
        {
            Assert.Equal("ConfirmationRequired", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        var (dFlashYesOnly, outFlashYesOnly, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dFlashYesOnly.ExecuteAsync(["odin", "flash", "--ap", tarPath, "--serial", "SAM928", "--transport", "loke", "--no-reboot", "--yes", "--json"]));
        Assert.Contains("--confirm-destructive", outFlashYesOnly.ToString(), StringComparison.Ordinal);

        var (dFlash, outFlash, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dFlash.ExecuteAsync(["odin", "flash", "--ap", tarPath, "--serial", "SAM928", "--transport", "loke", "--no-reboot", "--yes", "--confirm-destructive", "--json"]));
        Assert.Contains("NativeLokeUsb", outFlash.ToString());

        var (dWrap, outWrap, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dWrap.ExecuteAsync(["odin", "wrap-boot", "--img", bootImg, "--out", _tempDir, "--json"]));
        Assert.Contains("AP_PATCHED_init_boot.tar.md5", outWrap.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_V8CommandsSupportEncryptedBackupPackagesExportLayoutHashAndDiagnosticsV2()
    {
        // backup create/verify/restore with --password
        var encOut = Path.Combine(_tempDir, "enc-backups");
        Directory.CreateDirectory(encOut);
        var (dBkpEnc, outBkpEnc, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dBkpEnc.ExecuteAsync(["backup", "create", "--serial", "PIX9CLI", "--out", encOut, "--path", "/sdcard/Download", "--password", "StrongPass!8", "--yes", "--json"]));
        Assert.Contains("bkp-created", outBkpEnc.ToString());

        var (dBkpEncVer, outBkpEncVer, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dBkpEncVer.ExecuteAsync(["backup", "verify", "--target", "bkp-001", "--password", "StrongPass!8", "--json"]));
        Assert.Contains("\"isValid\": true", outBkpEncVer.ToString());

        var (dBkpEncRes, outBkpEncRes, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dBkpEncRes.ExecuteAsync(["backup", "restore", "--serial", "PIX9CLI", "--id", "bkp-001", "--password", "StrongPass!8", "--yes", "--json"]));
        Assert.Contains("\"restoredFiles\": 1", outBkpEncRes.ToString());

        // packages-export (batch multi-package export)
        var apkExportDir = Path.Combine(_tempDir, "apk-export");
        var (dPkgNoYes, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dPkgNoYes.ExecuteAsync(["packages-export", "--serial", "PIX9CLI", "--out", apkExportDir, "--package", "com.example.user"]));

        var (dPkgExp, outPkgExp, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPkgExp.ExecuteAsync(["packages-export", "--serial", "PIX9CLI", "--out", apkExportDir, "--package", "com.example.user", "--package", "com.android.settings", "--yes", "--json"]));
        using (var doc = JsonDocument.Parse(outPkgExp.ToString()))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("matched").GetInt32());
        }

        // fastboot-layout
        var fbDevice = new AndroidDevice
        {
            Serial = "FBCLI8",
            Engine = DeviceEngine.Fastboot,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.Fastbootd,
            ConnectionType = ConnectionType.Usb,
            RawState = "fastboot",
            FastbootInfo = new FastbootDeviceInfo
            {
                Product = "tokay",
                CurrentSlot = "a",
                IsUserspaceFastbootd = true,
                Variables =
                [
                    new("is-userspace", "yes"),
                    new("is-logical:system_a", "yes"),
                    new("partition-size:system_a", "0x10000000"),
                    new("partition-type:system_a", "ext4"),
                    new("current-slot", "a"),
                    new("super-partition-name", "super"),
                ],
            },
        };
        var (dFbLayout, outFbLayout, _) = CreateDispatcher(adbAvailable: true, devices: [fbDevice]);
        Assert.Equal(0, await dFbLayout.ExecuteAsync(["fastboot-layout", "--serial", "FBCLI8", "--json"]));
        using (var doc = JsonDocument.Parse(outFbLayout.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("isUserspaceFastbootd").GetBoolean());
            Assert.Equal("super", doc.RootElement.GetProperty("superPartitionName").GetString());
        }

        // firmware-hash
        var fwFile = Path.Combine(_tempDir, "factory.zip");
        var fwBytes = "DROIDFORGE-V8-FIRMWARE"u8.ToArray();
        await File.WriteAllBytesAsync(fwFile, fwBytes);
        var shaHex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fwBytes)).ToLowerInvariant();
        var (dHashOk, outHashOk, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dHashOk.ExecuteAsync(["firmware-hash", "--file", fwFile, "--checksum", shaHex, "--json"]));
        Assert.Contains("\"isMatch\": true", outHashOk.ToString());

        var (dHashBad, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(4, await dHashBad.ExecuteAsync(["firmware-hash", "--file", fwFile, "--checksum", new string('0', 64), "--json"]));

        // profile, ui-dump, deep-link
        var (dProf, outProf, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dProf.ExecuteAsync(["profile", "--serial", "PIX9CLI", "--package", "com.example.user", "--json"]));
        Assert.Contains("com.example.user", outProf.ToString());

        var (dUi, outUi, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dUi.ExecuteAsync(["ui-dump", "--serial", "PIX9CLI", "--clickable-only", "--json"]));
        using (var doc = JsonDocument.Parse(outUi.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("nodes").GetArrayLength());
        }

        var (dDeepNoYes, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dDeepNoYes.ExecuteAsync(["deep-link", "--serial", "PIX9CLI", "--uri", "https://example.org/app"]));

        var (dDeep, outDeep, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dDeep.ExecuteAsync(["deep-link", "--serial", "PIX9CLI", "--uri", "https://example.org/app", "--yes", "--json"]));
        Assert.Contains("Starting: Intent", outDeep.ToString());

        // firmware-avb
        var vbFile = Path.Combine(_tempDir, "vbmeta.img");
        var vb = new byte[256];
        System.Text.Encoding.ASCII.GetBytes("AVB0").CopyTo(vb, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(vb.AsSpan(4, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(vb.AsSpan(28, 4), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(vb.AsSpan(112, 8), 9);
        await File.WriteAllBytesAsync(vbFile, vb);
        var (dAvb, outAvb, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dAvb.ExecuteAsync(["firmware-avb", "--file", vbFile, "--json"]));
        using (var doc = JsonDocument.Parse(outAvb.ToString()))
        {
            Assert.Equal("SHA256RSA4096", doc.RootElement.GetProperty("algorithmName").GetString());
            Assert.Equal(9UL, doc.RootElement.GetProperty("rollbackIndex").GetUInt64());
        }

        // ui-tap requires --yes and succeeds when authorized
        var (dTapNoYes, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dTapNoYes.ExecuteAsync(["ui-tap", "--serial", "PIX9CLI", "--x", "540", "--y", "1870"]));

        var (dTap, outTap, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dTap.ExecuteAsync(["ui-tap", "--serial", "PIX9CLI", "--x", "540", "--y", "1870", "--yes", "--json"]));
        Assert.Contains("540", outTap.ToString());
        Assert.Contains("1870", outTap.ToString());

        // fastboot-batch inspect & run (--yes gated)
        var batchDir = Path.Combine(_tempDir, "fb-batch");
        Directory.CreateDirectory(batchDir);
        var (dBatchInspect, outBatchInspect, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dBatchInspect.ExecuteAsync(["fastboot-batch", "inspect", "--dir", batchDir, "--json"]));
        Assert.Contains("boot.img", outBatchInspect.ToString());

        var (dBatchNoYes, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dBatchNoYes.ExecuteAsync(["fastboot-batch", "run", "--serial", "FB_CLI", "--dir", batchDir]));

        var (dBatchYesOnly, outBatchYesOnly, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dBatchYesOnly.ExecuteAsync(["fastboot-batch", "run", "--serial", "FB_CLI", "--dir", batchDir, "--yes", "--json"]));
        Assert.Contains("--confirm-destructive", outBatchYesOnly.ToString(), StringComparison.Ordinal);

        var (dBatchRun, outBatchRun, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dBatchRun.ExecuteAsync(["fastboot-batch", "run", "--serial", "FB_CLI", "--dir", batchDir, "--yes", "--confirm-destructive", "--json"]));
        Assert.Contains("Completed 1/1", outBatchRun.ToString());

        // backup create --incremental-from
        var bkpIncDir = Path.Combine(_tempDir, "bkp-inc-out");
        Directory.CreateDirectory(bkpIncDir);
        var (dIncBkp, outIncBkp, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dIncBkp.ExecuteAsync(["backup", "create", "--serial", "PIX9CLI", "--out", bkpIncDir, "--incremental-from", "bkp-001", "--yes", "--json"]));
        Assert.Contains("bkp-inc", outIncBkp.ToString());

        // packages-batch audit, enable, disable, rollback
        var (dPkgAudit, outPkgAudit, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPkgAudit.ExecuteAsync(["packages-batch", "audit", "--serial", "PIX9CLI", "--package", "com.example.user", "--json"]));
        Assert.Contains("com.example.user", outPkgAudit.ToString());

        var (dPkgEnNoYes, _, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(2, await dPkgEnNoYes.ExecuteAsync(["packages-batch", "enable", "--serial", "PIX9CLI", "--package", "com.example.user"]));

        var (dPkgEn, outPkgEn, _) = CreateDispatcher(adbAvailable: true, devices: []);
        Assert.Equal(0, await dPkgEn.ExecuteAsync(["packages-batch", "enable", "--serial", "PIX9CLI", "--package", "com.example.user", "--yes", "--json"]));
        Assert.Contains("\"succeeded\": 1", outPkgEn.ToString());
    }

    [Fact]
    public async Task CliBootstrapper_WiresFastbootBatchServiceAndExecutesInspectEndToEnd()
    {
        var batchDir = Path.Combine(_tempDir, "real-di-fb-batch");
        Directory.CreateDirectory(batchDir);
        await File.WriteAllBytesAsync(Path.Combine(batchDir, "boot.img"), [0x01, 0x02, 0x03, 0x04]);
        await File.WriteAllTextAsync(Path.Combine(batchDir, "flash-all.bat"), "fastboot flash boot boot.img\r\n");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        await using var provider = CliBootstrapper.BuildServiceProvider(stdout, stderr);
        var dispatcher = (CliCommandDispatcher)provider.GetService(typeof(CliCommandDispatcher))!;

        var exitCode = await dispatcher.ExecuteAsync(["fastboot-batch", "inspect", "--dir", batchDir, "--json"]);
        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());

        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("steps").ValueKind);
        var step0 = doc.RootElement.GetProperty("steps")[0];
        Assert.Equal("boot", step0.GetProperty("partitionName").GetString());
        Assert.Equal("boot.img", step0.GetProperty("imageRelativePath").GetString());
    }

    [Fact]
    public async Task CliConfirmationService_EnforcesTwoKeyConfirmDestructiveTierWithoutBypassingValidation()
    {
        var policy = new CliConfirmationService(autoApproveMutations: false);

        var lowSafe = new ConfirmationRequest { Title = "Low", Message = "Low", Risk = RiskLevel.Low, DataLossPossible = false };
        var highOp = new ConfirmationRequest { Title = "High", Message = "High", Risk = RiskLevel.High, DataLossPossible = false };
        var criticalDestructive = new ConfirmationRequest { Title = "Crit", Message = "Crit", Risk = RiskLevel.Critical, DataLossPossible = true };

        // Low/non-destructive works without flags; High & Critical require flags
        Assert.True(await policy.ConfirmAsync(lowSafe));
        Assert.False(await policy.ConfirmAsync(highOp));
        Assert.False(await policy.ConfirmAsync(criticalDestructive));

        // --yes alone approves High, but NOT Critical+DataLossPossible
        policy.AutoApproveMutations = true;
        Assert.True(await policy.ConfirmAsync(highOp));
        Assert.False(await policy.ConfirmAsync(criticalDestructive));

        // --confirm-destructive without --yes still refuses
        policy.AutoApproveMutations = false;
        policy.AllowDestructiveCritical = true;
        Assert.False(await policy.ConfirmAsync(criticalDestructive));

        // Both --yes and --confirm-destructive approve Critical+DataLossPossible
        policy.AutoApproveMutations = true;
        Assert.True(await policy.ConfirmAsync(criticalDestructive));

        // Verify --yes --confirm-destructive NEVER bypasses FastbootBatch validation (e.g. -w wipe block)
        var blockedDir = Path.Combine(_tempDir, "confirm-destructive-no-bypass");
        Directory.CreateDirectory(blockedDir);
        await File.WriteAllBytesAsync(Path.Combine(blockedDir, "boot.img"), [0x01, 0x02]);
        await File.WriteAllTextAsync(Path.Combine(blockedDir, "flash-all.bat"), "fastboot -w flash boot boot.img\r\n");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        await using var provider = CliBootstrapper.BuildServiceProvider(stdout, stderr);
        var dispatcher = (CliCommandDispatcher)provider.GetService(typeof(CliCommandDispatcher))!;
        var exit = await dispatcher.ExecuteAsync(["fastboot-batch", "run", "--serial", "FB_NO_BYPASS", "--dir", blockedDir, "--yes", "--confirm-destructive", "--json"]);
        Assert.NotEqual(0, exit);
        Assert.Contains("blocked", stdout.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_ParityCommandsAndSafetyGates_WorkEndToEnd()
    {
        var adbDev = new AndroidDevice { Serial = "PIX9", Engine = DeviceEngine.Adb, Status = DeviceStatus.Online, Mode = DeviceMode.System, ConnectionType = ConnectionType.Usb };
        var (dispatcher, stdout, stderr) = CreateDispatcher(adbAvailable: true, devices: [adbDev]);

        // 1. install enforces --yes and catches malformed paths cleanly
        Assert.Equal(2, await dispatcher.ExecuteAsync(["install", "--serial", "PIX9", "--apk", "app.apk", "--json"]));
        stderr.GetStringBuilder().Clear();
        stdout.GetStringBuilder().Clear();

        // 2. recovery guides + sideload destructive gate
        Assert.Equal(0, await dispatcher.ExecuteAsync(["recovery", "guides", "--json"]));
        Assert.Contains("Pixel", stdout.ToString());
        stdout.GetStringBuilder().Clear();
        Assert.Equal(2, await dispatcher.ExecuteAsync(["recovery", "sideload", "--serial", "PIX9", "--zip", "ota.zip", "--yes", "--json"]));
        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await dispatcher.ExecuteAsync(["recovery", "sideload", "--serial", "PIX9", "--zip", "ota.zip", "--yes", "--confirm-destructive", "--json"]));
        stdout.GetStringBuilder().Clear();

        // 3. unlock execute requires --yes, --confirm-destructive, AND --ack-wipe
        Assert.Equal(2, await dispatcher.ExecuteAsync(["unlock", "execute", "--serial", "PIX9", "--yes", "--confirm-destructive", "--json"]));
        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await dispatcher.ExecuteAsync(["unlock", "execute", "--serial", "PIX9", "--yes", "--confirm-destructive", "--ack-wipe", "--json"]));
        stdout.GetStringBuilder().Clear();

        // 4. logs app + settings show/set + pim export
        Assert.Equal(0, await dispatcher.ExecuteAsync(["logs", "app", "--json"]));
        Assert.Contains("BootReady", stdout.ToString());
        stdout.GetStringBuilder().Clear();

        Assert.Equal(0, await dispatcher.ExecuteAsync(["settings", "set", "--theme", "light", "--language", "ar", "--yes", "--json"]));
        using (var settingsDoc = JsonDocument.Parse(stdout.ToString()))
        {
            var s = settingsDoc.RootElement.GetProperty("settings");
            Assert.Equal("ar", s.GetProperty("uiLanguageCode").GetString());
            Assert.Equal((int)AppThemeMode.Light, s.GetProperty("themeMode").GetInt32());
        }
        stdout.GetStringBuilder().Clear();

        var pimOut = Path.Combine(_tempDir, "pim-export.json");
        Assert.Equal(0, await dispatcher.ExecuteAsync(["pim", "export", "--serial", "PIX9", "--out", pimOut, "--yes", "--json"]));
        Assert.Contains("12", stdout.ToString());
        stdout.GetStringBuilder().Clear();

        // 5. wireless mdns / pair / connect / disconnect parity & --yes enforcement
        Assert.Equal(0, await dispatcher.ExecuteAsync(["wireless", "mdns", "--json"]));
        Assert.Contains("192.168.1.55:42119", stdout.ToString());
        stdout.GetStringBuilder().Clear();

        Assert.Equal(2, await dispatcher.ExecuteAsync(["wireless", "pair", "--endpoint", "192.168.1.55:39123", "--code", "123456", "--json"]));
        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await dispatcher.ExecuteAsync(["wireless", "pair", "--endpoint", "192.168.1.55:39123", "--code", "123456", "--auto-connect", "--yes", "--json"]));
        Assert.Contains("192.168.1.55:42119", stdout.ToString());
        stdout.GetStringBuilder().Clear();

        Assert.Equal(0, await dispatcher.ExecuteAsync(["wireless", "connect", "--endpoint", "192.168.1.55:42119", "--yes", "--json"]));
        Assert.Contains("connected", stdout.ToString(), StringComparison.OrdinalIgnoreCase);
        stdout.GetStringBuilder().Clear();

        // 6. logs crashes extraction
        Assert.Equal(0, await dispatcher.ExecuteAsync(["logs", "crashes", "--serial", "PIX9", "--json"]));
        Assert.Contains("com.example.crash", stdout.ToString());
        stdout.GetStringBuilder().Clear();

        // 7. frame-jank (--jank) & perfetto trace commands
        Assert.Equal(0, await dispatcher.ExecuteAsync(["profile", "--serial", "PIX9", "--package", "com.example.shop", "--jank", "--json"]));
        Assert.Contains("jankyFrames", stdout.ToString());
        stdout.GetStringBuilder().Clear();

        var traceOut = Path.Combine(_tempDir, "capture.perfetto-trace");
        Assert.Equal(0, await dispatcher.ExecuteAsync(["perfetto", "--serial", "PIX9", "--out", traceOut, "--preset", "ui", "--duration", "8", "--buffer-mb", "16", "--json"]));
        Assert.Contains("UiRendering", stdout.ToString());
        stdout.GetStringBuilder().Clear();
        Assert.Equal(2, await dispatcher.ExecuteAsync(["perfetto", "--serial", "PIX9", "--out", traceOut, "--preset", "invalid;rm", "--json"]));
        stdout.GetStringBuilder().Clear();

        // 8. preset export / import / apply parity
        var presetOut = Path.Combine(_tempDir, "bench-preset.json");
        Assert.Equal(0, await dispatcher.ExecuteAsync(["preset", "export", "--file", presetOut, "--name", "CI Bench", "--stay-awake", "true", "--animation-scale", "Off", "--json"]));
        Assert.True(File.Exists(presetOut));
        stdout.GetStringBuilder().Clear();

        Assert.Equal(2, await dispatcher.ExecuteAsync(["preset", "apply", "--file", presetOut, "--json"]));
        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await dispatcher.ExecuteAsync(["preset", "apply", "--file", presetOut, "--serial", "PIX9", "--yes", "--json"]));
        Assert.Contains("settingsUpdated", stdout.ToString());
        stdout.GetStringBuilder().Clear();
    }

    private static (CliCommandDispatcher Dispatcher, StringWriter Stdout, StringWriter Stderr) CreateDispatcher(
        bool adbAvailable,
        IReadOnlyList<AndroidDevice> devices,
        bool refreshFailure = false,
        bool bugreportFailure = false,
        bool failDeviceLookup = false,
        bool includeRepairCenter = true,
        IReadOnlyList<AdbPortForwardRule>? forwardRulesOverride = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var confirmation = new CliConfirmationService(false);
        var registry = new StubRegistry(adbAvailable, devices, refreshFailure);
        var logBuffer = new LiveLogBuffer(50);
        logBuffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Information, "CLI", "BootReady"));
        var settingsSvc = new StubCliSettingsService();
        var presetSvc = new WorkstationPresetService(settingsSvc, new StubMaintenance(bugreportFailure, forwardRulesOverride), TimeProvider.System);
        var dispatcher = new CliCommandDispatcher(
            new StubToolRegistry(adbAvailable),
            registry,
            new StubDiagnostics(),
            new StubMaintenance(bugreportFailure, forwardRulesOverride),
            new StubAppManager(),
            new StubFleet(),
            confirmation,
            stdout,
            stderr,
            includeRepairCenter ? new StubRepairCenter(failDeviceLookup) : null,
            new StubRootAccessService(),
            new StubSamsungOdinService(),
            new StubBootPatchStagingService(),
            new StubBackupService(),
            new StubFileManagerService(),
            new StubTransferQueueService(Path.GetTempPath()),
            new StubCompanionSessionService(),
            new StubFastbootBatchService(),
            new StubRecoveryCenter(),
            new StubUnlockCenter(),
            settingsSvc,
            new StubPimSyncService(),
            logBuffer,
            presetSvc);
        return (dispatcher, stdout, stderr);
    }

    private sealed class StubToolRegistry(bool adbAvailable) : IToolRegistry
    {
        public ToolInfo Get(ToolKind kind) => new()
        {
            Kind = kind,
            Status = kind == ToolKind.Adb && adbAvailable ? ToolStatus.Available : ToolStatus.NotFound,
            Path = kind == ToolKind.Adb && adbAvailable ? "/usr/bin/adb" : null,
            Version = adbAvailable ? "35.0.2" : null,
        };
        public event EventHandler? ToolsChanged { add { } remove { } }
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolInfo>>([Get(ToolKind.Adb)]);
    }

    private sealed class StubRegistry(bool adbAvailable, IReadOnlyList<AndroidDevice> devices, bool refreshFailure = false) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => devices;
        public AndroidDevice? SelectedDevice => devices.FirstOrDefault();
        public ConnectionState ConnectionState => new()
        {
            AdbTool = new StubToolRegistry(adbAvailable).Get(ToolKind.Adb),
            TotalConnectedDevices = devices.Count,
            AuthorizedDevices = devices.Count(d => d.Status == DeviceStatus.Online),
        };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(refreshFailure
                ? Result<IReadOnlyList<AndroidDevice>>.Failure(ErrorCode.ToolNotFound, "ADB executable not found.")
                : Result<IReadOnlyList<AndroidDevice>>.Success(devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class StubDiagnostics : IDiagnosticsService
    {
        public IReadOnlyList<DeviceDiagnostic> Evaluate(ConnectionState state, IReadOnlyList<AndroidDevice> devices, bool maskSerialNumbers = true) => [];
    }

    private sealed class StubMaintenance(
        bool failBugreport = false,
        IReadOnlyList<AdbPortForwardRule>? forwardRulesOverride = null) : IDeviceMaintenanceService
    {
        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result<IReadOnlyList<MdnsWirelessService>>.Success([
                new MdnsWirelessService { InstanceName = "pix9", ServiceType = "_adb-tls-connect._tcp.", Kind = WirelessServiceKind.TlsConnect, Endpoint = "192.168.1.55:42119" },
            ])));
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result<string>.Success($"Successfully paired to {endpointText}")));
        public Task<(OperationRecord Record, Result<string> Outcome)> TryConnectDiscoveredHostAsync(string pairedEndpointText, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result<string>.Success("Auto-connected to 192.168.1.55:42119")));
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result<string>.Success($"connected to {endpointText}")));
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result<string>.Success($"disconnected {endpointText}")));

        public async Task<(OperationRecord Record, Result<string> Outcome)> CaptureScreenshotAsync(string serial, string destinationPngPath, CancellationToken cancellationToken = default)
        {
            await File.WriteAllBytesAsync(destinationPngPath, [1, 2, 3], cancellationToken).ConfigureAwait(false);
            return (MakeCliOp(), Result<string>.Success(destinationPngPath));
        }

        public async Task<(OperationRecord Record, Result<string> Outcome)> CaptureBugreportAsync(string serial, string destinationZipPath, CancellationToken cancellationToken = default)
        {
            if (failBugreport)
            {
                return (MakeCliOp(), Result<string>.Failure(ErrorCode.DeviceNotFound, $"Device '{serial}' was not found."));
            }

            await File.WriteAllBytesAsync(destinationZipPath, [1, 2, 3], cancellationToken).ConfigureAwait(false);
            return (MakeCliOp(), Result<string>.Success(destinationZipPath));
        }

        public Task<Result<IReadOnlyList<AdbPortForwardRule>>> ListPortForwardsAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbPortForwardRule>>.Success(forwardRulesOverride ??
            [
                new AdbPortForwardRule(AdbForwardDirection.Forward, 8080, 8081, "tcp:8080", "tcp:8081"),
            ]));

        public Task<(OperationRecord Record, Result Outcome)> SetStayAwakeAsync(string serial, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result.Success()));

        public Task<(OperationRecord Record, Result Outcome)> SetAnimationScaleAsync(string serial, DeveloperAnimationScale scale, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result.Success()));

        public Task<(OperationRecord Record, Result Outcome)> SetLayoutBoundsAsync(string serial, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result.Success()));
    }

    private sealed class StubAppManager : IAppManagerService
    {
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidPackageSummary>>.Success([
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.example.user"), IsSystemApp = false, InstallerPackage = "com.android.vending" },
                new AndroidPackageSummary { PackageName = AndroidPackageName.Create("com.android.settings"), IsSystemApp = true, IsArchived = true },
            ]));
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AndroidPackageDetails>.Success(new AndroidPackageDetails { PackageName = packageName, VersionName = "1.0", VersionCode = 1, TargetSdk = 34, InstallerPackage = "com.android.vending" }));
        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result<string>.Success("Success")));
        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default) =>
            Task.FromResult((MakeCliOp(), Result.Success()));
        public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public async Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(string serial, AndroidPackageSummary package, string hostDestinationDirectory, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(hostDestinationDirectory);
            var outPath = Path.Combine(hostDestinationDirectory, $"{package.PackageName.Value}.apk");
            await File.WriteAllTextAsync(outPath, "apk-stub", cancellationToken).ConfigureAwait(false);
            return (MakeCliOp(), Result<string>.Success(outPath));
        }
    }

    private sealed class StubFleet : IFleetExecutionService
    {
        public Task<Result<FleetRunReport>> ExecuteProfileAsync(DeviceProfile profile, IReadOnlyList<AndroidDevice> targetDevices, bool maskSerialsInReport = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FleetRunReport>.Success(new FleetRunReport(
                Guid.NewGuid(),
                profile.Name,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                targetDevices.Select(d => new FleetDeviceResult(d.Serial, SerialMasker.Mask(d.Serial), "id", d.DisplayName, true, 1, 0, 0, "1 applied", [])).ToArray())));

        public Task<Result> RollbackUndoRecordAsync(Guid undoRecordId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<IReadOnlyList<UndoRecord>> GetRecentUndoRecordsAsync(string? deviceIdentity = null, int limit = 100, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UndoRecord>>([]);

        public string ExportReportJson(FleetRunReport report) => JsonSerializer.Serialize(report);
    }

    private sealed class StubRepairCenter(bool failDeviceLookup = false) : IRepairCenterService
    {
        public IReadOnlyList<MaintenanceWorkflowDescriptor> MaintenanceWorkflows => [];
        public Task<Result<DeviceHealthReport>> RunHealthReportAsync(string serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<DeviceHealthReport>>> GetReportHistoryAsync(int limit = 25, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<LogcatCaptureResult>> CaptureLogcatAsync(string serial, LogcatBuffer buffer, int maxLines, bool applyPrivacyRedaction = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExecuteMaintenanceWorkflowAsync(string? serial, MaintenanceWorkflowKind kind, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<string>> ExportDiagnosticsBundleAsync(DeviceHealthReport? report, LogcatCaptureResult? logcat, string destinationFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<MemoryDiagnosticsSummary>> GetMemoryDiagnosticsAsync(string serial, CancellationToken cancellationToken = default) =>
            failDeviceLookup
                ? Task.FromResult(Result<MemoryDiagnosticsSummary>.Failure(ErrorCode.DeviceOffline, "Device offline."))
                : Task.FromResult(Result<MemoryDiagnosticsSummary>.Success(new MemoryDiagnosticsSummary(
                    8_388_608L,
                    2_097_152L,
                    6_291_456L,
                    [new MemoryProcessUsage("com.android.systemui", 450_000L)],
                    "Total RAM: 8,388,608K")));

        public Task<Result<CrashAnrDiagnosticsReport>> ExtractCrashAnrDiagnosticsAsync(
            string serial,
            string? packageName = null,
            bool applyPrivacyRedaction = true,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CrashAnrDiagnosticsReport>.Success(new CrashAnrDiagnosticsReport(
                serial,
                packageName,
                applyPrivacyRedaction,
                0,
                DateTimeOffset.UtcNow,
                [new CrashAnrEventSummary(CrashAnrEventKind.AppCrash, "com.example.crash", "dropbox", "NPE", "trace")],
                "Extracted 1 Crash/ANR event.",
                "trace")));

        public Task<Result<AppRuntimeProfile>> ProfileAppAsync(string serial, string packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AppRuntimeProfile>.Success(new AppRuntimeProfile(
                PackageName: packageName,
                TotalPssKilobytes: 120_000,
                JavaHeapKilobytes: 24_000,
                NativeHeapKilobytes: 36_000,
                ViewCount: 42,
                ActivityCount: 2,
                CpuSummaryLine: "4.2%",
                NetworkSummary: "RX=1 MiB TX=256 KiB",
                RawMeminfoExcerpt: "TOTAL PSS: 120000",
                CapturedAt: DateTimeOffset.UtcNow,
                Summary: $"{packageName} — Total PSS: 120,000 KiB")));

        public Task<Result<FrameJankReport>> CaptureFrameJankAsync(string serial, string packageName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FrameJankReport>.Success(new FrameJankReport(
                packageName, 100, 5, 5.0, 6, 12, 18, 25, 1, 0, 2, 0, 2, "Total frames rendered: 100", DateTimeOffset.UtcNow, $"{packageName}: 5/100 janky frames (5.0%)")));

        public Task<Result<PerfettoTraceResult>> CapturePerfettoTraceAsync(string serial, PerfettoTracePreset preset, int durationSeconds, int bufferSizeMb, string destinationTracePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<PerfettoTraceResult>.Success(new PerfettoTraceResult(
                serial, preset, durationSeconds, bufferSizeMb, destinationTracePath, 4096, DateTimeOffset.UtcNow, $"Captured {preset} Perfetto trace")));

        public Task<Result<UiHierarchyDumpResult>> DumpUiHierarchyAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<UiHierarchyDumpResult>.Success(new UiHierarchyDumpResult(
                DeviceSerial: serial,
                NodeCount: 2,
                ClickableCount: 1,
                Nodes:
                [
                    new UiHierarchyNode(0, "android.widget.Button", "btn_continue", "Continue", null, "[0,0][200,100]", true, true),
                    new UiHierarchyNode(1, "android.widget.TextView", "tv_header", "Header", null, "[0,100][200,150]", false, true),
                ],
                RawXmlPreview: "<hierarchy/>",
                CapturedAt: DateTimeOffset.UtcNow,
                Summary: "Captured 2 UI nodes (1 clickable).")));

        public Task<Result<string>> LaunchDeepLinkAsync(string serial, string rawUri, string? targetPackage = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success($"Starting: Intent {{ act=android.intent.action.VIEW dat={rawUri} }}"));

        public Task<Result<string>> TapUiCoordinateAsync(string serial, int x, int y, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success($"Injected tap at ({x}, {y})."));
    }

    private static OperationRecord MakeCliOp() => new()
    {
        Id = Guid.NewGuid(),
        Name = "CLI Stub",
        Category = OperationCategory.Maintenance,
        Risk = RiskLevel.Low,
        State = OperationState.Completed,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class StubRootAccessService : IRootAccessService
    {
        private RootCapabilities _caps = new("PIX9CLI", true, false, RootProvider.Magisk, "/debug_ramdisk/su", null, "Enforcing", null, DateTimeOffset.UtcNow);
        public event EventHandler<RootCapabilities>? CapabilitiesChanged { add { } remove { } }
        public RootCapabilities? GetCachedCapabilities(string serial) => string.Equals(serial, "PIX9CLI", StringComparison.Ordinal) && _caps.IsRootGranted ? _caps : null;
        public Task<Result<RootCapabilities>> ProbeCapabilitiesAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootCapabilities>.Success(_caps));
        public Task<Result<RootCapabilities>> VerifyRootAccessAsync(string serial, CancellationToken cancellationToken = default)
        {
            _caps = _caps with { IsRootGranted = true, ManagerVersion = "28.1", UidSummary = "uid=0(root)" };
            return Task.FromResult(Result<RootCapabilities>.Success(_caps));
        }
        public Task<Result<IReadOnlyList<RootModuleInfo>>> ListModulesAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<RootModuleInfo>>.Success([new RootModuleInfo("zygisk_lsposed", "LSPosed", "v1.9.2", "LSPosed", "Framework", true, false, false, "/data/adb/modules/zygisk_lsposed")]));
        public Task<Result> SetModuleEnabledAsync(string serial, string moduleId, bool enabled, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> SetModulePendingRemoveAsync(string serial, string moduleId, bool pendingRemove, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<string>> InstallModuleZipAsync(string serial, string localZipPath, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("OK"));
        public Task<Result<RootPartitionDumpResult>> ExtractPartitionImageAsync(string serial, RootPartitionTarget target, string localDestinationDirectory, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootPartitionDumpResult>.Success(new RootPartitionDumpResult(serial, target, "init_boot_a", "/dev/block/by-name/init_boot_a", Path.Combine(localDestinationDirectory, "init_boot_a.img"), 1024, new string('a', 64), DateTimeOffset.UtcNow)));
        public Task<Result<RootAppBackupResult>> BackupAppAndPrivateDataAsync(string serial, string packageName, string localDestinationRootDirectory, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootAppBackupResult>.Success(new RootAppBackupResult(serial, packageName, localDestinationRootDirectory, null, "data.tar", "root-app-manifest.json", 4096, new string('b', 64), 10123, DateTimeOffset.UtcNow)));
        public Task<Result<RootAppRestoreResult>> RestoreAppAndPrivateDataAsync(string serial, string backupDirectory, bool restoreApk, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootAppRestoreResult>.Success(new RootAppRestoreResult(serial, "com.example.app", backupDirectory, restoreApk, true, "chown -R", "restorecon", DateTimeOffset.UtcNow)));
        public Task<Result<IReadOnlyList<AdbSyncEntry>>> ListRootDirectoryAsync(string serial, RemotePath path, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbSyncEntry>>.Success([
                new AdbSyncEntry { Name = "modules", FullPath = "/data/adb/modules", Mode = 0x41ED, Size = 0 },
            ]));
        public Task<Result<byte[]>> ReadRootFileBytesAsync(string serial, RemotePath path, int maxBytes, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result<byte[]>.Success([]));
        public Task<Result> RootCreateDirectoryAsync(string serial, RemotePath path, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> RootRenameAsync(string serial, RemotePath sourcePath, RemotePath destinationPath, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> RootDeleteAsync(string serial, RemotePath path, bool recursive, bool isAdvancedMode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<KernelDmesgCaptureResult>> CaptureKernelDmesgAsync(string serial, bool applyPrivacyRedaction = true, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<KernelDmesgCaptureResult>.Success(new KernelDmesgCaptureResult(serial, 1, applyPrivacyRedaction, 0, DateTimeOffset.UtcNow, "dmesg cli line")));
        public Task<Result<RootAppPrivateFilesListing>> InspectAppPrivateFilesAsync(string serial, string packageName, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootAppPrivateFilesListing>.Success(new RootAppPrivateFilesListing(
                packageName,
                $"/data/user/0/{packageName}",
                [new AdbSyncEntry { Name = "prefs.xml", FullPath = $"/data/user/0/{packageName}/shared_prefs/prefs.xml", Mode = 0x81A4, Size = 128 }],
                [new AdbSyncEntry { Name = "app.db", FullPath = $"/data/user/0/{packageName}/databases/app.db", Mode = 0x81A4, Size = 4096 }])));
        public Task<Result<RootSharedPrefFilePreview>> ReadAppSharedPrefsFileAsync(string serial, RemotePath filePath, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootSharedPrefFilePreview>.Success(new RootSharedPrefFilePreview(
                filePath.Value,
                "prefs.xml",
                1,
                [new RootSharedPrefEntry("boolean", "dark_mode", "true")])));
        public Task<Result<RootSqliteDbPreview>> ReadAppSqlitePreviewAsync(string serial, RemotePath filePath, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootSqliteDbPreview>.Success(new RootSqliteDbPreview(
                filePath.Value,
                "app.db",
                4096,
                4096,
                "UTF-8",
                true,
                3,
                [new RootSqliteTableInfo("table", "notes", "notes", "CREATE TABLE notes(id INT)")])));
        public Task<Result<RootSecurityDiagnostics>> InspectSecurityAndBootDiagnosticsAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RootSecurityDiagnostics>.Success(new RootSecurityDiagnostics(
                serial, RootProvider.Magisk, true, true, ["com.bank.app"], "orange", "unlocked", "0", "enforcing", true, "_a", true, "slot 0 (_a)", true, DateTimeOffset.UtcNow, "AVB=orange, A/B=_a; Magisk Zygisk=enabled")));
    }

    private sealed class StubSamsungOdinService : ISamsungOdinService
    {
        public Task<Result<SamsungOdinSlotPackage>> InspectSlotPackageAsync(SamsungOdinSlot slot, string archivePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SamsungOdinSlotPackage>.Success(new SamsungOdinSlotPackage(
                slot == SamsungOdinSlot.Unknown ? SamsungOdinSlot.AP : slot,
                archivePath,
                1024,
                true,
                true,
                "abc",
                "abc",
                false,
                [new SamsungOdinPartitionEntry("boot.img", "BOOT", 512, false, true)],
                ["OK"],
                SwRevBinary: SamsungFirmwareSafetyParser.TryParseSwRevBinaryBit(Path.GetFileName(archivePath), out var sw) ? sw : null)));
        public Task<Result<SamsungDeviceDiagnostics>> ReadSamsungDiagnosticsAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SamsungDeviceDiagnostics>.Success(new SamsungDeviceDiagnostics(serial, "SM-S928B", "e3q", "EUX", "S928BXXU3AXE1", "S928BXXU3MOD", "S928BXXU3AXE1", 0, "EUX", true, DateTimeOffset.UtcNow)));
        public Task<Result> RebootToDownloadModeAsync(string serial, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(CancellationToken cancellationToken = default) =>
            DetectDownloadModeDeviceAsync(SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<SamsungDownloadDeviceInfo>> DetectDownloadModeDeviceAsync(SamsungOdinTransportMode transportMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SamsungDownloadDeviceInfo>.Success(new SamsungDownloadDeviceInfo(true, transportMode.ToString(), "VID_04E8", "Download Mode ready", false, null, null, DateTimeOffset.UtcNow)));
        public Task<Result<string>> ReadPitAsync(string? outputPitPath = null, CancellationToken cancellationToken = default) =>
            ReadPitAsync(outputPitPath, SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<string>> ReadPitAsync(string? outputPitPath, SamsungOdinTransportMode transportMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("--- Entry #0 ---\nIdentifier: 12\nPartition Name: BOOT\nFlash Filename: boot.img"));
        public Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, SamsungDownloadDeviceInfo? downloadInfo, CancellationToken cancellationToken = default) =>
            ValidateOdinPlanAsync(loadedSlots, samsungDiagnostics, downloadInfo, null, SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, SamsungDownloadDeviceInfo? downloadInfo, string? capturedPitOutput, CancellationToken cancellationToken = default) =>
            ValidateOdinPlanAsync(loadedSlots, samsungDiagnostics, downloadInfo, capturedPitOutput, SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<SamsungOdinValidationReport>> ValidateOdinPlanAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, SamsungDownloadDeviceInfo? downloadInfo, string? capturedPitOutput, SamsungOdinTransportMode transportMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SamsungOdinValidationReport>.Success(new SamsungOdinValidationReport(true, false, loadedSlots.Count, 7, 0, 0, [], DateTimeOffset.UtcNow, TransportMode: transportMode)));
        public Task<Result<string>> FlashOdinPackagesAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, bool noReboot, bool isAdvancedMode, CancellationToken cancellationToken = default) =>
            FlashOdinPackagesAsync(loadedSlots, samsungDiagnostics, noReboot, isAdvancedMode, SamsungOdinTransportMode.Auto, cancellationToken);
        public Task<Result<string>> FlashOdinPackagesAsync(IReadOnlyList<SamsungOdinSlotPackage> loadedSlots, SamsungDeviceDiagnostics? samsungDiagnostics, bool noReboot, bool isAdvancedMode, SamsungOdinTransportMode transportMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success($"Flashed via {transportMode}"));
    }

    private sealed class StubBootPatchStagingService : IBootPatchStagingService
    {
        public BootPatchGuidance GetGuidanceForSelectedDevice() =>
            BootImageInspector.RecommendPartitionTarget(35, "Google", true, "_a", true);
        public Task<Result<BootImageInspection>> PrepareStockBootImageAsync(string sourceFilePath, string workingDirectory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<string>> PushImageToDeviceDownloadAsync(string serial, string localImagePath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<BootImageInspection>> PullLatestPatchedImageAsync(string serial, string localDestinationDirectory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<OdinTarPackagedImage>> PackageForSamsungOdinTarAsync(string patchedImagePath, string outputDirectory, bool appendMd5Footer = true, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<OdinTarPackagedImage>.Success(new OdinTarPackagedImage(patchedImagePath, Path.Combine(outputDirectory, "AP_PATCHED_init_boot.tar.md5"), "init_boot.img", 8192, new string('e', 32), appendMd5Footer)));
        public Task<Result<FirmwarePackageRecord>> StageImageInFirmwareLibraryAsync(string imagePath, string? manufacturer, string? model, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubBackupService : IBackupService
    {
        public IReadOnlyList<BackupSourceTarget> DefaultPresets =>
        [
            new BackupSourceTarget("downloads", "Downloads", "/sdcard/Download", BackupPresetCategory.Downloads, "User downloads"),
        ];

        public Task<Result<IReadOnlyList<BackupRecord>>> ListBackupsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<BackupRecord>>.Success([
                new BackupRecord("bkp-001", "PIX9CLI", "Pixel 9", "15", "C:\\backups\\bkp-001", 1, 1, 2048, new string('a', 64), DateTimeOffset.UtcNow),
            ]));

        public Task<Result<BackupRecord>> CreateBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRecord>.Success(new BackupRecord("bkp-created", serial, "Pixel 9", "15", destinationRootDirectory, 1, remoteSourcePaths.Count, 4096, new string('b', 64), DateTimeOffset.UtcNow)));

        public Task<Result<BackupRecord>> CreateBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, string? encryptionPassword, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRecord>.Success(new BackupRecord("bkp-created", serial, "Pixel 9", "15", destinationRootDirectory, 1, remoteSourcePaths.Count, 4096, new string('b', 64), DateTimeOffset.UtcNow)));

        public Task<Result<BackupRecord>> CreateIncrementalBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, string baseBackupIdOrPath, string? encryptionPassword = null, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRecord>.Success(new BackupRecord("bkp-inc", serial, "Pixel 9", "15", destinationRootDirectory, 1, remoteSourcePaths.Count, 2048, new string('c', 64), DateTimeOffset.UtcNow)));

        public Task<Result<BackupVerificationResult>> VerifyBackupAsync(string backupIdOrPath, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupVerificationResult>.Success(new BackupVerificationResult(backupIdOrPath, backupIdOrPath, true, false, true, true, 1, 0, 0, 0, [])));

        public Task<Result<BackupVerificationResult>> VerifyBackupAsync(string backupIdOrPath, string? decryptionPassword, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupVerificationResult>.Success(new BackupVerificationResult(backupIdOrPath, backupIdOrPath, true, !string.IsNullOrEmpty(decryptionPassword), true, true, 1, 0, 0, 0, [])));

        public Task<Result<BackupRestorePreview>> PreviewRestoreAsync(string serial, string backupId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRestorePreview>.Success(new BackupRestorePreview(backupId, serial, [new BackupRestorePreviewItem("Download/doc.pdf", "/sdcard/Download/doc.pdf", 2048, new string('c', 64), false, null)], 0, 1, 2048)));

        public Task<Result<BackupRestoreSummary>> RestoreBackupAsync(string serial, string backupId, IReadOnlyList<string> selectedRelativePaths, BackupRestoreConflictMode conflictMode, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRestoreSummary>.Success(new BackupRestoreSummary(backupId, serial, selectedRelativePaths.Count, 0, 0, 2048, [])));

        public Task<Result<BackupRestoreSummary>> RestoreBackupAsync(string serial, string backupId, IReadOnlyList<string> selectedRelativePaths, BackupRestoreConflictMode conflictMode, string? decryptionPassword, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BackupRestoreSummary>.Success(new BackupRestoreSummary(backupId, serial, selectedRelativePaths.Count, 0, 0, 2048, [])));

        public Task<Result<BackupRecord>> ImportExistingBackupAsync(string backupFolderPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result> DeleteBackupAsync(string backupId, bool deleteFilesOnDisk, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubFileManagerService : IFileManagerService
    {
        public Task<Result<IReadOnlyList<StorageRootEntry>>> DiscoverStorageRootsAsync(string serial, bool includeAdvancedRoots = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<StorageRootEntry>>.Success([
                new StorageRootEntry { DisplayName = "Shared Storage", Path = RemotePath.Create("/sdcard"), Kind = StorageRootKind.InternalShared, AccessState = PathAccessState.Accessible },
            ]));

        public Task<Result<DirectoryListingResult>> ListDirectoryAsync(string serial, RemotePath path, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<DirectoryListingResult>.Success(new DirectoryListingResult
            {
                Path = path,
                Entries = [new AdbSyncEntry { Name = "report.pdf", FullPath = path.Value + "/report.pdf", Mode = 0x81A4, Size = 1024 }],
                Capability = new DirectoryCapabilityInfo { Path = path, AccessState = PathAccessState.Accessible, CanBrowse = true },
            }));

        public Task<Result<AdbSyncEntry>> StatPathAsync(string serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> CreateDirectoryAsync(string serial, RemotePath parentDirectory, string folderName, CancellationToken cancellationToken = default) =>
            Task.FromResult((new OperationRecord { Id = Guid.NewGuid(), Name = "mkdir", Category = OperationCategory.FileTransfer, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow },
                Result<RemotePath>.Success(RemotePath.Create($"{parentDirectory.Value.TrimEnd('/')}/{folderName}"))));
        public Task<(OperationRecord Record, Result<RemotePath> Outcome)> RenameAsync(string serial, RemotePath sourcePath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<int> Outcome)> DeleteAsync(string serial, IReadOnlyList<RemotePath> targetPaths, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubTransferQueueService(string hostRoot) : ITransferQueueService
    {
        private readonly List<TransferJob> _jobs = [];
        public IReadOnlyList<TransferJob> Jobs => _jobs;
        public event EventHandler<TransferJob>? JobUpdated { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void StartQueuedJobs() { }

        public Task<Result<TransferJob>> EnqueueDownloadAsync(string serial, RemotePath remoteSource, string hostDestinationDirectory, string? hostFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, string? expectedSha256 = null, CancellationToken cancellationToken = default)
        {
            var job = new TransferJob
            {
                Id = Guid.NewGuid(),
                DeviceSerial = serial,
                Direction = TransferDirection.Download,
                SourcePath = remoteSource.Value,
                DestinationPath = Path.Combine(hostDestinationDirectory, Path.GetFileName(remoteSource.Value)),
                TotalBytes = 1024,
                TransferredBytes = 1024,
                State = TransferJobState.Completed,
                ConflictPolicy = conflictPolicy,
                LocalSha256 = new string('d', 64),
                CreatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
            };
            _jobs.Add(job);
            return Task.FromResult(Result<TransferJob>.Success(job));
        }

        public Task<Result<TransferJob>> EnqueueUploadAsync(string serial, string hostSourceFile, RemotePath remoteDestinationDirectory, string? remoteFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, CancellationToken cancellationToken = default)
        {
            var job = new TransferJob
            {
                Id = Guid.NewGuid(),
                DeviceSerial = serial,
                Direction = TransferDirection.Upload,
                SourcePath = hostSourceFile,
                DestinationPath = $"{remoteDestinationDirectory.Value.TrimEnd('/')}/{Path.GetFileName(hostSourceFile)}",
                TotalBytes = 9,
                TransferredBytes = 9,
                State = TransferJobState.Completed,
                ConflictPolicy = conflictPolicy,
                CreatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
            };
            _jobs.Add(job);
            return Task.FromResult(Result<TransferJob>.Success(job));
        }

        public Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_jobs.FirstOrDefault(j => j.Id == jobId));
        public void Dispose() { _ = hostRoot; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubCompanionSessionService : ICompanionSessionService
    {
        public Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(string serial, CompanionHelperProfile? profileOverride = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ICompanionSession>.Success(new StubCompanionSession(DeviceSerial.Create(serial))));
    }

    private sealed class StubCompanionSession(DeviceSerial serial) : ICompanionSession
    {
        public DeviceSerial DeviceSerial => serial;
        public int LocalForwardPort => 27183;
        public Task<Result<long>> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<long>.Success(5));
        public Task<Result<CompanionCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<CompanionDeviceTelemetry>> GetTelemetryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionDeviceTelemetry>.Success(new CompanionDeviceTelemetry(92, 31.5, 4210, "Charging", "USB", 0, "Nominal", 64L * 1024 * 1024 * 1024, 128L * 1024 * 1024 * 1024, true, true, 1735516800000)));
        public Task<Result<CompanionClipboardSnapshot>> GetClipboardAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionClipboardSnapshot>.Success(new CompanionClipboardSnapshot("phone-clipboard-text", true, 1735516800000)));
        public Task<Result> SetClipboardAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<IReadOnlyList<PimContactEntry>>> ExportContactsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimCallLogEntry>>> ExportCallLogsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimSmsEntry>>> ExportSmsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CompanionBackupRoot>>> GetBackupRootsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<long>> StreamBackupFileAsync(string remotePath, Stream destination, IProgress<long>? bytesProgress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubFastbootBatchService : IFastbootBatchService
    {
        public Task<Result<FastbootBatchProfile>> InspectDirectoryAsync(string directoryPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FastbootBatchProfile>.Success(new FastbootBatchProfile(
                "cli-batch",
                directoryPath,
                null,
                "komodo",
                null,
                "cli-v84",
                [new FastbootBatchStep(1, "step-1", FastbootBatchStepKind.FlashPartition, "boot", "boot.img", Path.Combine(directoryPath, "boot.img"), new string('a', 64), true, true, "OK")],
                [],
                DateTimeOffset.UtcNow)));
        public string SerializeProfileJson(FastbootBatchProfile profile) => "{}";
        public Result<FastbootBatchProfile> DeserializeProfileJson(string json) => throw new NotSupportedException();
        public Task<Result<FastbootBatchExecutionReport>> ExecuteBatchAsync(string serial, FastbootBatchProfile profile, bool isAdvancedMode, IProgress<string>? statusProgress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FastbootBatchExecutionReport>.Success(new FastbootBatchExecutionReport(
                profile.Name,
                serial,
                true,
                1,
                1,
                [new FastbootBatchStepResult(1, FastbootBatchStepKind.FlashPartition, "flash boot", true, "OK", TimeSpan.FromMilliseconds(12))],
                $"Completed 1/1 step(s) for '{profile.Name}'.",
                DateTimeOffset.UtcNow)));
    }

    private sealed class StubRecoveryCenter : IRecoveryCenterService
    {
        public IReadOnlyList<RecoveryEntryGuide> EntryGuides { get; } = [new("Pixel", "Vol Down + Power", "adb reboot recovery", "Demo")];
        public Task<Result<OtaPackageValidation>> ValidateOtaPackageAsync(string localZipPath, string? expectedSha256 = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<OtaPackageValidation>.Success(new OtaPackageValidation(localZipPath, 1024, new string('a', 64), true, true, false, "husky", "15", "2026-12", [])));
        public Task<Result<string>> SideloadOtaPackageAsync(string serial, string localZipPath, string? expectedSha256 = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Sideload complete"));
        public Task<Result<RecoveryLogResult>> ReadRecoveryLogAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<RecoveryLogResult>.Success(new RecoveryLogResult(serial, "/tmp/recovery.log", DateTimeOffset.UtcNow, "OK")));
        public Task<Result> RebootToRecoveryModeAsync(string serial, bool sideloadMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class StubUnlockCenter : IUnlockCenterService
    {
        public IReadOnlyList<OemUnlockGuide> OemGuides { get; } = [new("Google Pixel", true, "https://source.android.com", "OEM Unlocking", "Wipes userdata")];
        public Task<Result<BootloaderUnlockStatus>> InspectBootloaderStatusAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BootloaderUnlockStatus>.Success(new BootloaderUnlockStatus(serial, "tokay", BootloaderLockState.Locked, true, true, true, "Locked", [])));
        public Task<Result<string>> ExecuteAuditedUnlockAsync(string serial, bool isAdvancedMode, bool acknowledgedDataErasure, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("Unlocked"));
    }

    private sealed class StubCliSettingsService : ISettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default)
        {
            Current = updated;
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class StubPimSyncService : IPimSyncService
    {
        public Task<Result<PimExportSummary>> ExportUsbPimBundleAsync(string serial, string destinationJsonPath, bool includeContacts = true, bool includeSms = true, bool includeCallLogs = true, bool maskSerialInOutput = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<PimExportSummary>.Success(new PimExportSummary(destinationJsonPath, 12, 3, 2, new string('b', 64))));
    }
}
