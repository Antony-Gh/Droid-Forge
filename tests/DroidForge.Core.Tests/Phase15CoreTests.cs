using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Core.Tests;

public sealed class Phase15CoreTests
{
    [Theory]
    [InlineData("192.168.1.42:37123", false, "192.168.1.42:37123")]
    [InlineData("pixel8.local:41555", false, "pixel8.local:41555")]
    [InlineData("[fe80::1%eth0]:5555", false, "[fe80::1%eth0]:5555")]
    [InlineData("192.168.1.42", true, "192.168.1.42:5555")]
    [InlineData("[fe80::1]", true, "[fe80::1]:5555")]
    public void NetworkEndpoint_AcceptsValidEndpointsAndNormalizesDefaultPort(
        string input,
        bool allowDefaultPort,
        string expected)
    {
        var ok = NetworkEndpoint.TryCreate(input, allowDefaultPort, out var ep);

        Assert.True(ok);
        Assert.NotNull(ep);
        Assert.Equal(expected, ep.Value.Value);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("192.168.1.42", false)]
    [InlineData("-s:5555", true)]
    [InlineData("--help:5555", true)]
    [InlineData("192.168.1.42:0", true)]
    [InlineData("192.168.1.42:65536", true)]
    [InlineData("192.168.1.42:abc", true)]
    [InlineData("host with space:5555", true)]
    [InlineData("fe80::1:5555", true)]
    public void NetworkEndpoint_RejectsInvalidOrUnsafeEndpoints(string? input, bool allowDefaultPort)
    {
        var ok = NetworkEndpoint.TryCreate(input, allowDefaultPort, out var ep);

        Assert.False(ok);
        Assert.Null(ep);
    }

    [Fact]
    public void PairingCode_RedactsToStringAndValidatesPrintableSecrets()
    {
        Assert.True(PairingCode.TryCreate("482910", out var code));
        Assert.NotNull(code);
        Assert.Equal("••••••", code.Value.ToString());
        Assert.Equal("482910", code.Value.ExposeSecret());

        Assert.False(PairingCode.TryCreate("12", out _));
        Assert.False(PairingCode.TryCreate("-482910", out _));
        Assert.False(PairingCode.TryCreate("482 910", out _));
        Assert.False(PairingCode.TryCreate("482\n910", out _));
    }

    [Fact]
    public void DeviceCapabilities_DistinguishesFastbootAndAdbRebootTargets()
    {
        var fbOnline = DeviceCapabilities.For(DeviceStatus.Online, DeviceMode.Bootloader, DeviceEngine.Fastboot);
        Assert.True(fbOnline.CanQueryBootloaderVars);
        Assert.True(fbOnline.CanReboot);
        Assert.False(fbOnline.CanRebootToRecoveryOrSideload);
        Assert.False(fbOnline.CanQueryProperties);

        var fbBlocked = DeviceCapabilities.For(DeviceStatus.NoPermissions, DeviceMode.Bootloader, DeviceEngine.Fastboot);
        Assert.False(fbBlocked.CanQueryBootloaderVars);
        Assert.False(fbBlocked.CanReboot);
        Assert.True(fbBlocked.RequiresHostPermissions);
    }

    [Fact]
    public void CompanionHelperProfile_NormalizesSha256FingerprintsAndRejectsInvalidHex()
    {
        Assert.True(CompanionHelperProfile.TryNormalizeSha256Fingerprint(null, out var nullNorm));
        Assert.Null(nullNorm);
        Assert.True(CompanionHelperProfile.TryNormalizeSha256Fingerprint("   ", out var blankNorm));
        Assert.Null(blankNorm);

        var rawColons = "aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99:aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99";
        Assert.True(CompanionHelperProfile.TryNormalizeSha256Fingerprint(rawColons, out var colonsNorm));
        Assert.Equal(64, colonsNorm!.Length);
        Assert.Equal(colonsNorm.ToUpperInvariant(), colonsNorm);

        var rawHyphens = rawColons.Replace(':', '-');
        Assert.True(CompanionHelperProfile.TryNormalizeSha256Fingerprint($"  {rawHyphens}  ", out var hyphenNorm));
        Assert.Equal(colonsNorm, hyphenNorm);

        Assert.False(CompanionHelperProfile.TryNormalizeSha256Fingerprint("ABCD", out _));
        Assert.False(CompanionHelperProfile.TryNormalizeSha256Fingerprint(new string('A', 63), out _));
        Assert.False(CompanionHelperProfile.TryNormalizeSha256Fingerprint(new string('A', 65), out _));
        Assert.False(CompanionHelperProfile.TryNormalizeSha256Fingerprint(new string('Z', 64), out _));
    }

    [Fact]
    public void ScrcpyCompatibility_EnforcesVersionThresholdsAndVirtualDisplaySpecs()
    {
        Assert.False(ScrcpyCompatibility.TryParseVersion(null, out _));
        Assert.False(ScrcpyCompatibility.TryParseVersion("unknown-build", out _));
        Assert.True(ScrcpyCompatibility.TryParseVersion("scrcpy 3.1.2", out var v3));
        Assert.Equal(3, v3!.Major);

        Assert.False(ScrcpyCompatibility.SupportsNoAudio("1.25"));
        Assert.True(ScrcpyCompatibility.SupportsNoAudio("2.0"));
        Assert.True(ScrcpyCompatibility.SupportsNoAudio("3.1"));
        Assert.True(ScrcpyCompatibility.SupportsNoAudio(null));

        Assert.False(ScrcpyCompatibility.SupportsVirtualDisplay("1.25"));
        Assert.False(ScrcpyCompatibility.SupportsVirtualDisplay("2.7"));
        Assert.True(ScrcpyCompatibility.SupportsVirtualDisplay("3.0"));
        Assert.True(ScrcpyCompatibility.SupportsVirtualDisplay(null));

        Assert.True(ScrcpyCompatibility.IsValidVirtualDisplaySpec(null));
        Assert.True(ScrcpyCompatibility.IsValidVirtualDisplaySpec("   "));
        Assert.True(ScrcpyCompatibility.IsValidVirtualDisplaySpec("1920x1080"));
        Assert.True(ScrcpyCompatibility.IsValidVirtualDisplaySpec("1280x720/240"));

        Assert.False(ScrcpyCompatibility.IsValidVirtualDisplaySpec("99x99"));
        Assert.False(ScrcpyCompatibility.IsValidVirtualDisplaySpec("1920x1080;rm -rf"));
        Assert.False(ScrcpyCompatibility.IsValidVirtualDisplaySpec("--bit-rate=1M"));
    }

    [Fact]
    public void SavedPortForwardPreset_And_ApkInstallErrorTranslator_FormatMessagesCleanly()
    {
        var custom = new SavedPortForwardPreset("Metro", AdbForwardDirection.Reverse, 8081, 8081);
        Assert.Equal("Metro (Reverse 8081↔8081)", custom.DisplayLabel);

        var fallback = new SavedPortForwardPreset("   ", AdbForwardDirection.Forward, 8080, 9000);
        Assert.Equal("Forward: 8080 ↔ 9000", fallback.DisplayLabel);

        Assert.Contains("Bypass low targetSdk block", ApkInstallErrorTranslator.Translate("Failure [INSTALL_FAILED_DEPRECATED_SDK_VERSION]"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Android 14+", ApkInstallErrorTranslator.Translate("Error: Unknown option: --bypass-low-target-sdk-block"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("already installed", ApkInstallErrorTranslator.Translate("INSTALL_FAILED_ALREADY_EXISTS"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no diagnostic message", ApkInstallErrorTranslator.Translate("   "), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("APK installation failed: Failure [CUSTOM_OEM_ERROR]", ApkInstallErrorTranslator.Translate("pkg\nFailure [CUSTOM_OEM_ERROR]\ndetails"));
    }
}
