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
}
