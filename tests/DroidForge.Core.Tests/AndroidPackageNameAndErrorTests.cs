using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Core.Tests;

public sealed class AndroidPackageNameAndErrorTests
{
    [Theory]
    [InlineData("com.example.app")]
    [InlineData("com.samsung.android.messaging")]
    [InlineData("org.fdroid.fdroid")]
    [InlineData("com.google.android.apps.photos")]
    public void AndroidPackageName_ValidIdentifiers_Succeed(string valid)
    {
        Assert.True(AndroidPackageName.TryCreate(valid, out var parsed, out var error));
        Assert.Null(error);
        Assert.Equal(valid, parsed!.Value.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("singleword")]
    [InlineData("com.example;rm -rf /")]
    [InlineData("com.example/app")]
    [InlineData("com..example")]
    [InlineData("123.invalid.pkg")]
    public void AndroidPackageName_InvalidOrInjectionStrings_Rejected(string invalid)
    {
        Assert.False(AndroidPackageName.TryCreate(invalid, out var parsed, out var error));
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: Package signatures do not match]", "different certificate")]
    [InlineData("Failure [INSTALL_FAILED_VERSION_DOWNGRADE]", "newer version")]
    [InlineData("Failure [INSTALL_FAILED_NO_MATCHING_ABIS: Failed to extract native libraries]", "CPU architecture")]
    [InlineData("Failure [INSTALL_FAILED_MISSING_SPLIT]", "split APK")]
    [InlineData("Failure [INSTALL_FAILED_TEST_ONLY]", "testOnly")]
    public void ApkInstallErrorTranslator_TranslatesKnownAndroidInstallErrors(string rawOutput, string expectedPhrase)
    {
        var translated = ApkInstallErrorTranslator.Translate(rawOutput);
        Assert.Contains(expectedPhrase, translated, StringComparison.OrdinalIgnoreCase);
    }
}
