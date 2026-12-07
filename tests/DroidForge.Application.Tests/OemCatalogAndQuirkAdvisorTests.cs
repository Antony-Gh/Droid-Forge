using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class OemCatalogAndQuirkAdvisorTests
{
    [Theory]
    [InlineData("android")]
    [InlineData("com.android.systemui")]
    [InlineData("com.android.settings")]
    [InlineData("com.android.phone")]
    [InlineData("com.google.android.gms")]
    [InlineData("com.miui.securitycenter")]
    public void OemCatalogService_NeverClassifiesProtectedCorePackages(string packageName)
    {
        var catalog = new OemCatalogService();
        Assert.True(catalog.IsProtectedCriticalPackage(packageName));
        Assert.Null(catalog.TryGetEntry(packageName));
    }

    [Fact]
    public void OemCatalogService_ResolvesVendorSpecificEntriesAndConservativeTiers()
    {
        var catalog = new OemCatalogService();

        var bixby = catalog.TryGetEntry("com.samsung.android.bixby.agent");
        Assert.NotNull(bixby);
        Assert.Equal("Samsung", bixby!.Vendor);
        Assert.Equal(DebloatSafetyTier.Safe, bixby.SafetyTier);

        var msa = catalog.TryGetEntry("com.miui.msa.global");
        Assert.NotNull(msa);
        Assert.Equal("Xiaomi", msa!.Vendor);
        Assert.Equal(DebloatSafetyTier.Safe, msa.SafetyTier);

        var samsungSet = catalog.GetEntriesForManufacturer("Samsung");
        Assert.Contains(samsungSet, e => e.PackageName == "com.samsung.android.bixby.agent");
        Assert.DoesNotContain(samsungSet, e => e.PackageName == "com.miui.msa.global");

        var pocoSet = catalog.GetEntriesForManufacturer("POCO");
        Assert.Contains(pocoSet, e => e.PackageName == "com.miui.analytics");
    }

    [Fact]
    public void DeviceQuirkAdvisor_DetectsOemAndTransportQuirksAccurately()
    {
        var advisor = new DeviceQuirkAdvisor();

        var xiaomiDevice = new AndroidDevice
        {
            Serial = "XIA123",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Xiaomi", Model = "23113RKC6G" },
        };

        var xiaomiHints = advisor.Analyze(xiaomiDevice);
        Assert.Contains(xiaomiHints, h => h.Id == "xiaomi-usb-security");

        var unauthorizedSamsung = new AndroidDevice
        {
            Serial = "SAM123",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Unauthorized,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "unauthorized",
            ListingModel = "SM_S928B",
            Info = new DeviceInfo { Manufacturer = "Samsung" },
        };

        var samsungHints = advisor.Analyze(unauthorizedSamsung);
        Assert.Contains(samsungHints, h => h.Id == "samsung-auto-blocker");
        Assert.Contains(samsungHints, h => h.Id == "adb-transport-recovery");
    }
}
