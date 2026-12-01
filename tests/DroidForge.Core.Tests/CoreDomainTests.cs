using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Xunit;

namespace DroidForge.Core.Tests;

public sealed class CoreDomainTests
{
    [Theory]
    [InlineData("R58M42ABCDE")]
    [InlineData("emulator-5554")]
    [InlineData("192.168.1.42:5555")]
    [InlineData("[fe80::1%eth0]:5555")]
    [InlineData("adb-R58M42ABCDE-xYz123._adb-tls-connect._tcp")]
    public void DeviceSerial_AcceptsValidIdentifiers(string input)
    {
        var ok = DeviceSerial.TryCreate(input, out var serial);

        Assert.True(ok);
        Assert.NotNull(serial);
        Assert.Equal(input, serial.Value.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-s")]
    [InlineData("--help")]
    [InlineData("serial with spaces")]
    [InlineData("serial;rm -rf /")]
    [InlineData("serial|cat")]
    [InlineData("serial$(whoami)")]
    [InlineData("serial`id`")]
    public void DeviceSerial_RejectsUnsafeOrMalformedIdentifiers(string? input)
    {
        var ok = DeviceSerial.TryCreate(input, out var serial);

        Assert.False(ok);
        Assert.Null(serial);
    }

    [Fact]
    public void DeviceSerial_RejectsOverlongIdentifier()
    {
        var tooLong = new string('A', DeviceSerial.MaxLength + 1);
        Assert.False(DeviceSerial.IsValid(tooLong));
    }

    [Fact]
    public void SerialMasker_MasksMiddleCharactersConsistently()
    {
        Assert.Equal(string.Empty, SerialMasker.Mask(null));
        Assert.Equal("••••", SerialMasker.Mask("1234"));
        Assert.Equal("R58•••••••DE", SerialMasker.Mask("R58M421234DE"));
    }

    [Fact]
    public void OperationStateMachine_EnforcesValidLifecycleTransitions()
    {
        Assert.True(OperationStateMachine.CanTransition(OperationState.Created, OperationState.Validating));
        Assert.True(OperationStateMachine.CanTransition(OperationState.Validating, OperationState.WaitingForConfirmation));
        Assert.True(OperationStateMachine.CanTransition(OperationState.WaitingForConfirmation, OperationState.Running));
        Assert.True(OperationStateMachine.CanTransition(OperationState.Running, OperationState.Verifying));
        Assert.True(OperationStateMachine.CanTransition(OperationState.Verifying, OperationState.Completed));

        Assert.False(OperationStateMachine.CanTransition(OperationState.Completed, OperationState.Running));
        Assert.False(OperationStateMachine.CanTransition(OperationState.Failed, OperationState.Completed));
        Assert.False(OperationStateMachine.CanTransition(OperationState.Cancelled, OperationState.Running));
        Assert.False(OperationStateMachine.CanTransition(OperationState.Created, OperationState.Completed));
    }

    [Fact]
    public void Result_ThrowsWhenAccessingValueOnFailure()
    {
        var failure = Result<int>.Failure(ErrorCode.CommandFailed, "Failed");

        Assert.False(failure.IsSuccess);
        Assert.NotNull(failure.Error);
        Assert.Throws<InvalidOperationException>(() => _ = failure.Value);
    }

    [Fact]
    public void BatteryAndStorageModels_ComputePercentagesAccurately()
    {
        var battery = new BatteryInfo { Level = 42, Scale = 200 };
        Assert.Equal(21, battery.Percent);

        var invalidBattery = new BatteryInfo { Level = 50, Scale = 0 };
        Assert.Null(invalidBattery.Percent);

        var storage = new StorageInfo
        {
            MountPoint = "/data",
            TotalBytes = 100_000,
            UsedBytes = 25_000,
            AvailableBytes = 75_000,
        };
        Assert.Equal(25.0, storage.UsedPercent);
    }

    [Fact]
    public void DeviceCapabilities_DisablesActiveQueriesWhenUnauthorizedOrOffline()
    {
        var onlineCaps = DeviceCapabilities.For(DeviceStatus.Online, DeviceMode.System);
        Assert.True(onlineCaps.CanQueryProperties);
        Assert.True(onlineCaps.CanReboot);
        Assert.False(onlineCaps.RequiresAuthorization);

        var unauthCaps = DeviceCapabilities.For(DeviceStatus.Unauthorized, DeviceMode.Unknown);
        Assert.False(unauthCaps.CanQueryProperties);
        Assert.False(unauthCaps.CanReboot);
        Assert.True(unauthCaps.RequiresAuthorization);
    }
}
