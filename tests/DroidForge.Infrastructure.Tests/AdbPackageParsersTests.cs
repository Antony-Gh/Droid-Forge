using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class AdbPackageParsersTests
{
    [Fact]
    public void ParsePackageList_HandlesAndroid11Base64PathsInstallersAndSystemDisabledFlags()
    {
        const string output = """
            package:/data/app/~~aBcD==/com.example.reader-XyZ123==/base.apk=com.example.reader  installer=com.android.vending
            package:/system/priv-app/SystemUI/SystemUI.apk=com.android.systemui  installer=null
            package:/product/app/Calculator/Calculator.apk=com.google.android.calculator  installer=com.android.vending
            """;

        var systemSet = new HashSet<string>(StringComparer.Ordinal) { "com.android.systemui", "com.google.android.calculator" };
        var disabledSet = new HashSet<string>(StringComparer.Ordinal) { "com.google.android.calculator" };

        var packages = AdbPackageParsers.ParsePackageList(output, systemSet, disabledSet);
        Assert.Equal(3, packages.Count);

        var reader = packages.Single(p => p.PackageName.Value == "com.example.reader");
        Assert.False(reader.IsSystemApp);
        Assert.False(reader.IsDisabled);
        Assert.Equal("/data/app/~~aBcD==/com.example.reader-XyZ123==/base.apk", reader.BaseApkPath);
        Assert.Equal("com.android.vending", reader.InstallerPackage);

        var sysUi = packages.Single(p => p.PackageName.Value == "com.android.systemui");
        Assert.True(sysUi.IsSystemApp);
        Assert.True(sysUi.IsProtectedSystemPackage);
        Assert.Null(sysUi.InstallerPackage);

        var calc = packages.Single(p => p.PackageName.Value == "com.google.android.calculator");
        Assert.True(calc.IsSystemApp);
        Assert.True(calc.IsDisabled);
        Assert.False(calc.IsProtectedSystemPackage);
    }

    [Fact]
    public void ParsePackageDetails_ExtractsVersionSdkTimestampsPathsAndPermissions()
    {
        const string pmPathOutput = """
            package:/data/app/~~abc==/com.example.app-xyz==/base.apk
            package:/data/app/~~abc==/com.example.app-xyz==/split_config.arm64_v8a.apk
            """;

        const string dumpsysOutput = """
            Packages:
              Package [com.example.app] (123456):
                userId=10245
                versionCode=420 minSdk=26 targetSdk=34
                versionName=4.2.0
                codePath=/data/app/~~abc==/com.example.app-xyz==
                legacyNativeLibraryDir=/data/app/~~abc==/com.example.app-xyz==/lib
                primaryCpuAbi=arm64-v8a
                apkSigningVersion=3
                pkgFlags=[ DEBUGGABLE HAS_CODE ALLOW_CLEAR_USER_DATA ]
                dataDir=/data/user/0/com.example.app
                installerPackageName=com.android.vending
                firstInstallTime=2025-04-12 09:30:00
                lastUpdateTime=2026-01-20 14:15:22
                User 0: ceDataInode=12345 installed=true hidden=false stopped=true suspended=false enabled=0
                requested permissions:
                  android.permission.INTERNET
                  android.permission.CAMERA
                install permissions:
                  android.permission.INTERNET: granted=true
                runtime permissions:
                  android.permission.CAMERA: granted=false
            """;

        var paths = AdbPackageParsers.ParsePackagePaths(pmPathOutput);
        Assert.Equal(2, paths.Count);

        var details = AdbPackageParsers.ParsePackageDetails(AndroidPackageName.Create("com.example.app"), dumpsysOutput, paths);
        Assert.Equal("4.2.0", details.VersionName);
        Assert.Equal(420, details.VersionCode);
        Assert.Equal(26, details.MinSdk);
        Assert.Equal(34, details.TargetSdk);
        Assert.Equal("com.android.vending", details.InstallerPackage);
        Assert.Equal("/data/user/0/com.example.app", details.DataDir);
        Assert.Equal(10245, details.UserId);
        Assert.Equal("/data/app/~~abc==/com.example.app-xyz==/base.apk", details.BaseApkPath);
        Assert.Equal("/data/app/~~abc==/com.example.app-xyz==", details.CodePath);
        Assert.Equal("/data/app/~~abc==/com.example.app-xyz==/lib", details.NativeLibraryPath);
        Assert.Equal("arm64-v8a", details.PrimaryCpuAbi);
        Assert.Equal("3", details.ApkSigningVersion);
        Assert.True(details.IsDebuggable);
        Assert.True(details.IsStopped);
        Assert.False(details.IsSuspended);
        Assert.Equal(2, details.ApkPaths.Count);
        Assert.Equal(2, details.RequestedPermissions.Count);
        Assert.Single(details.GrantedPermissions);
        Assert.Equal("android.permission.INTERNET", details.GrantedPermissions[0]);
    }

    [Fact]
    public void ParsePackageList_ClassifiesDisabledUntilUsedLaunchableAppsAsSleepingInsteadOfDisabled()
    {
        const string listOutput = """
            package:/data/app/~~abc==/ai.x.grok-xyz==/base.apk=ai.x.grok  installer=com.android.vending
            package:/data/app/~~def==/com.vendor.disabled-uvw==/base.apk=com.vendor.disabled  installer=com.android.vending
            """;

        const string queryOutput = """
            priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=false
            ai.x.grok/.main.GrokActivity
            """;

        var disabledSet = new HashSet<string>(StringComparer.Ordinal) { "ai.x.grok", "com.vendor.disabled" };
        var launchableSet = AdbPackageParsers.ParseLaunchablePackages(queryOutput);

        Assert.Contains("ai.x.grok", launchableSet);
        Assert.DoesNotContain("com.vendor.disabled", launchableSet);

        var packages = AdbPackageParsers.ParsePackageList(listOutput, new HashSet<string>(), disabledSet, launchableSet);
        var grok = packages.Single(p => p.PackageName.Value == "ai.x.grok");
        var disabled = packages.Single(p => p.PackageName.Value == "com.vendor.disabled");

        Assert.True(grok.IsSleeping);
        Assert.False(grok.IsDisabled);
        Assert.False(disabled.IsSleeping);
        Assert.True(disabled.IsDisabled);
    }

    [Fact]
    public void ParsePackageDetailsAndLauncherComponents_HandlesSamsungDeepSleepingEnabled4AndMainLauncher()
    {
        const string dumpsysOutput = """
            Activity Resolver Table:
              Non-Data Actions:
                  android.intent.action.MAIN:
                    98d354f ai.x.grok/.main.GrokActivity filter 177f4dc
                      Action: "android.intent.action.MAIN"
                      Category: "android.intent.category.LAUNCHER"
            Packages:
              Package [ai.x.grok] (abcdef):
                User 0: ceDataInode=710677 installed=true hidden=false suspended=false stopped=true enabled=4
                User 95: ceDataInode=0 installed=false hidden=false suspended=false stopped=true enabled=0
            """;

        var details = AdbPackageParsers.ParsePackageDetails(AndroidPackageName.Create("ai.x.grok"), dumpsysOutput, []);
        Assert.True(details.IsSleeping);
        Assert.False(details.IsDisabled);
        Assert.True(details.IsStopped);

        var launcherComponents = AdbPackageParsers.ParseMainLauncherComponentsFromDumpsys(dumpsysOutput, "ai.x.grok");
        Assert.Equal(["ai.x.grok/.main.GrokActivity"], launcherComponents);

        var resolved = AdbPackageParsers.ParseResolvedComponents(
            "priority=0 preferredOrder=0\nai.x.grok/.main.GrokActivity\n",
            "ai.x.grok");
        Assert.Equal(["ai.x.grok/.main.GrokActivity"], resolved);
    }

    [Fact]
    public void ParsePackageListAndDetails_TracksAndroid15ArchivedPackagesAndValidatesPermissionIdentifiers()
    {
        var archivedSet = AdbPackageParsers.ParseSimplePackageSet("package:com.example.archivedOnly\npackage:com.example.user\n");
        var packages = AdbPackageParsers.ParsePackageList(
            "package:/data/app/~~aaa==/com.example.user-bbb==/base.apk=com.example.user installer=com.android.vending\n",
            new HashSet<string>(),
            new HashSet<string>(),
            archivedPackages: archivedSet);

        Assert.Equal(2, packages.Count);
        Assert.True(packages.Single(p => p.PackageName.Value == "com.example.user").IsArchived);
        Assert.True(packages.Single(p => p.PackageName.Value == "com.example.archivedOnly").IsArchived);

        var details = AdbPackageParsers.ParsePackageDetails(
            AndroidPackageName.Create("com.example.user"),
            "Package [com.example.user]\n  User 0: ceDataInode=123 installed=true archived=true\n",
            []);
        Assert.True(details.IsArchived);

        Assert.True(AndroidPackageDetails.IsValidPermissionName("android.permission.CAMERA"));
        Assert.True(AndroidPackageDetails.IsValidPermissionName("com.android.vending.BILLING"));
        Assert.False(AndroidPackageDetails.IsValidPermissionName("android.permission.CAMERA;rm -rf /"));
        Assert.False(AndroidPackageDetails.IsValidPermissionName("notapermission"));
    }

    [Fact]
    public async Task ListPackagesAsync_SkipsArchivedQueryBelowSdk35AndRunsOnSdk35OrUnknown()
    {
        var runner = new RecordingPackageProcessRunner();
        var client = new AdbPackageClient(new StubAdbToolRegistry(), runner, new StubSettingsService());
        var serial = DeviceSerial.Create("PIX9TEST");

        // SDK 34 (Android 14): must NOT invoke --archived
        var res34 = await client.ListPackagesAsync(serial, sdkLevel: 34);
        Assert.True(res34.IsSuccess);
        Assert.DoesNotContain(runner.InvokedArgs, args => args.Contains("--archived", StringComparer.Ordinal));

        // SDK 35 (Android 15): MUST invoke --archived
        runner.InvokedArgs.Clear();
        var res35 = await client.ListPackagesAsync(serial, sdkLevel: 35);
        Assert.True(res35.IsSuccess);
        Assert.Contains(runner.InvokedArgs, args => args.Contains("--archived", StringComparer.Ordinal));

        // Unknown SDK (null): preserves probing --archived
        runner.InvokedArgs.Clear();
        var resNull = await client.ListPackagesAsync(serial, sdkLevel: null);
        Assert.True(resNull.IsSuccess);
        Assert.Contains(runner.InvokedArgs, args => args.Contains("--archived", StringComparer.Ordinal));
    }

    [Fact]
    public async Task RestoreSystemPackageAsync_ExecutesAllowlistedInstallExisting_AndDetectsFailures()
    {
        var runner = new RecordingPackageProcessRunner();
        var client = new AdbPackageClient(new StubAdbToolRegistry(), runner, new StubSettingsService());
        var serial = DeviceSerial.Create("PIX9TEST");
        var pkg = AndroidPackageName.Create("com.vendor.bloatware");

        runner.NextOutput = "Package com.vendor.bloatware installed for user: 0\n";
        var ok = await client.RestoreSystemPackageAsync(serial, pkg);
        Assert.True(ok.IsSuccess);
        Assert.Contains(
            runner.InvokedArgs,
            args => args.SequenceEqual(["-s", "PIX9TEST", "shell", "cmd", "package", "install-existing", "com.vendor.bloatware"]));

        runner.NextOutput = "android.content.pm.PackageManager$NameNotFoundException: Package com.vendor.bloatware doesn't exist";
        var fail = await client.RestoreSystemPackageAsync(serial, pkg);
        Assert.False(fail.IsSuccess);
    }

    [Fact]
    public async Task AppOpsAndMemoryDiagnostics_ParseAllowlistedOutputsCleanly()
    {
        var runner = new RecordingPackageProcessRunner();
        var client = new AdbPackageClient(new StubAdbToolRegistry(), runner, new StubSettingsService());
        var diagClient = new AdbDiagnosticsClient(new StubAdbToolRegistry(), runner, new StubSettingsService());
        var serial = DeviceSerial.Create("PIX9TEST");
        var pkg = AndroidPackageName.Create("com.example.user");

        runner.NextOutput = """
            Uid mode: COARSE_LOCATION: ignore
            CAMERA: allow; time=+2d1h; duration=+12s
            RUN_ANY_IN_BACKGROUND: ignore
            """;
        var appOpsRes = await client.GetPackageAppOpsAsync(serial, pkg);
        Assert.True(appOpsRes.IsSuccess);
        Assert.Equal(2, appOpsRes.Value.Count);
        Assert.Equal("CAMERA", appOpsRes.Value[0].Operation);
        Assert.Equal("allow", appOpsRes.Value[0].Mode);
        Assert.Equal("time=+2d1h; duration=+12s", appOpsRes.Value[0].Detail);
        Assert.Equal("RUN_ANY_IN_BACKGROUND", appOpsRes.Value[1].Operation);
        Assert.Equal("ignore", appOpsRes.Value[1].Mode);
        Assert.Contains(runner.InvokedArgs, a => a.SequenceEqual(["-s", "PIX9TEST", "shell", "cmd", "appops", "get", "com.example.user"]));

        runner.NextOutput = "No operations.\n";
        var emptyOps = await client.GetPackageAppOpsAsync(serial, pkg);
        Assert.True(emptyOps.IsSuccess);
        Assert.Empty(emptyOps.Value);

        runner.NextOutput = """
            Applications Memory Usage (in Kilobytes):
            Uptime: 123456 Realtime: 234567

            Total PSS by process:
                215,432K: system (pid 1000)
                512,000K: com.android.systemui (pid 2000 / activities)
                 98,100K: com.example.user (pid 3000 / activities)

            Total PSS by OOM adjustment:
                512,000K: Persistent

            Total RAM: 11,534,336K (status normal)
             Free RAM:  3,145,728K (  800,000K cached pss + ...)
             Used RAM:  7,864,320K (6,000,000K used pss + ...)
            """;
        var memRes = await diagClient.GetMemoryDiagnosticsAsync(serial);
        Assert.True(memRes.IsSuccess);
        Assert.Equal(11_534_336L, memRes.Value.TotalRamKilobytes);
        Assert.Equal(3_145_728L, memRes.Value.FreeRamKilobytes);
        Assert.Equal(7_864_320L, memRes.Value.UsedPssKilobytes);
        Assert.Equal(3, memRes.Value.TopProcesses.Count);
        Assert.Equal("com.android.systemui", memRes.Value.TopProcesses[0].ProcessName);
        Assert.Equal(512_000L, memRes.Value.TopProcesses[0].TotalPssKilobytes);
        Assert.Contains(runner.InvokedArgs, a => a.SequenceEqual(["-s", "PIX9TEST", "shell", "dumpsys", "meminfo"]));
    }

    [Fact]
    public void ParsePackageDetails_ExtractsDumpsysX509Sha256DigestsAndIgnoresSignatureHashCodes()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=DroidForge Test Helper", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var certHex = Convert.ToHexString(cert.RawData).ToLowerInvariant();
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(cert.RawData));
        var explicitSha256 = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

        var dumpsys = $$"""
            Package [org.example.helper] (123456):
              codePath=/data/app/org.example.helper
              versionCode=42 minSdk=26 targetSdk=34
              versionName=1.4.2
              apkSigningVersion=3
              signatures:[Signature{1234abcd}]
              Signing Details (9876):
                pastSigningCertificates:
                  {{certHex}}
                SHA-256: {{explicitSha256.ToLowerInvariant()}}
              User 0: ceDataInode=100 installed=true hidden=false stopped=false
            """;

        var details = AdbPackageParsers.ParsePackageDetails(AndroidPackageName.Create("org.example.helper"), dumpsys, []);
        Assert.Equal(42, details.VersionCode);
        Assert.Equal("1.4.2", details.VersionName);
        Assert.Equal("3", details.ApkSigningVersion);
        Assert.Contains(expectedSha256, details.SigningCertSha256Digests);
        Assert.Contains(explicitSha256, details.SigningCertSha256Digests);
        Assert.Equal(2, details.SigningCertSha256Digests.Count);
        Assert.DoesNotContain(details.SigningCertSha256Digests, d => d.Contains("1234abcd", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InstallApkAndSplitApks_PassBypassLowTargetSdkBlock_WhenRequested()
    {
        var runner = new RecordingPackageProcessRunner { NextOutput = "Success\n" };
        var client = new AdbPackageClient(new StubAdbToolRegistry(), runner, new StubSettingsService());
        var serial = DeviceSerial.Create("PIX9TEST");

        var opts = new ApkInstallOptions
        {
            ReplaceExisting = true,
            BypassLowTargetSdkBlock = true,
        };

        var singleRes = await client.InstallApkAsync(serial, "legacy.apk", opts);
        Assert.True(singleRes.IsSuccess);
        Assert.Contains(runner.InvokedArgs, a =>
            a.SequenceEqual(["-s", "PIX9TEST", "install", "-r", "--bypass-low-target-sdk-block", "legacy.apk"]));

        var splitRes = await client.InstallSplitApksAsync(serial, ["base.apk", "split.apk"], opts);
        Assert.True(splitRes.IsSuccess);
        Assert.Contains(runner.InvokedArgs, a =>
            a.SequenceEqual(["-s", "PIX9TEST", "install-multiple", "-r", "--bypass-low-target-sdk-block", "base.apk", "split.apk"]));

        runner.NextOutput = "Failure [INSTALL_FAILED_DEPRECATED_SDK_VERSION: App package must target at least SDK version 23]";
        var blocked = await client.InstallApkAsync(serial, "legacy.apk", new ApkInstallOptions());
        Assert.False(blocked.IsSuccess);
        Assert.Contains("Bypass low targetSdk block", blocked.Error.Message, StringComparison.OrdinalIgnoreCase);

        runner.NextOutput = "Error: Unknown option: --bypass-low-target-sdk-block";
        var unsupportedFlag = await client.InstallApkAsync(serial, "legacy.apk", opts);
        Assert.False(unsupportedFlag.IsSuccess);
        Assert.Contains("Android 14+", unsupportedFlag.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParsePackageDetails_HandlesInlineDerSignatureDeduplicationAndMalformedDerHexSafely()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Inline DER Helper", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var certHex = Convert.ToHexString(cert.RawData);
        var expectedDigest = Convert.ToHexString(SHA256.HashData(cert.RawData));
        var malformedDerHex = "3082" + new string('F', 140);

        var dumpsys = $$"""
            Package [org.example.inline] (10):
              versionCode=11 minSdk=24 targetSdk=34
              signatures:[{{certHex}}]
              SHA-256: {{expectedDigest.ToLowerInvariant()}}
              {{malformedDerHex}}
            """;

        var details = AdbPackageParsers.ParsePackageDetails(AndroidPackageName.Create("org.example.inline"), dumpsys, []);
        var singleDigest = Assert.Single(details.SigningCertSha256Digests);
        Assert.Equal(expectedDigest, singleDigest);
    }

    private sealed class RecordingPackageProcessRunner : IProcessRunner
    {
        public List<IReadOnlyList<string>> InvokedArgs { get; } = [];
        public string? NextOutput { get; set; }

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            InvokedArgs.Add(request.Arguments);
            var joined = string.Join(' ', request.Arguments);
            var stdout = NextOutput ?? (joined.Contains("-f -i", StringComparison.Ordinal)
                ? "package:/data/app/com.example.user/base.apk=com.example.user  installer=com.android.vending\n"
                : string.Empty);
            return Task.FromResult(new ProcessResult { ExitCode = 0, StandardOutput = stdout });
        }

        public Task<ProcessResult> RunStreamingAsync(ProcessRequest request, ProcessStreamHandlers handlers, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubAdbToolRegistry : IToolRegistry
    {
        public ToolInfo Get(ToolKind kind) => new()
        {
            Kind = kind,
            Status = kind == ToolKind.Adb ? ToolStatus.Available : ToolStatus.NotFound,
            Path = kind == ToolKind.Adb ? @"C:\adb\adb.exe" : null,
            Version = "35.0.2",
        };
        public event EventHandler? ToolsChanged { add { } remove { } }
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolInfo>>([Get(ToolKind.Adb)]);
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current => new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }
}
