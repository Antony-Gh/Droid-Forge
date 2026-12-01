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
}
