using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public interface IUnlockCenterService
{
    IReadOnlyList<OemUnlockGuide> OemGuides { get; }

    Task<Result<BootloaderUnlockStatus>> InspectBootloaderStatusAsync(
        string serial,
        CancellationToken cancellationToken = default);

    Task<Result<string>> ExecuteAuditedUnlockAsync(
        string serial,
        bool isAdvancedMode,
        bool acknowledgedDataErasure,
        CancellationToken cancellationToken = default);
}

public sealed class UnlockCenterService(
    IFastbootClient fastbootClient,
    IFastbootUnlockClient unlockClient,
    IDeviceRegistry deviceRegistry,
    IOperationEngine operationEngine) : IUnlockCenterService
{
    public IReadOnlyList<OemUnlockGuide> OemGuides { get; } =
    [
        new("Google Pixel", true, "https://source.android.com/docs/core/architecture/bootloader/locking_unlocking",
            "Enable Developer Options -> Enable 'OEM unlocking' -> Boot into Fastboot -> Run 'fastboot flashing unlock' and confirm on screen.",
            "Unlocking immediately factory-resets the device and erases all user data. Carrier-locked units cannot toggle OEM unlocking."),
        new("Nothing / Fairphone", true, "https://support.nothing.tech",
            "Enable 'OEM unlocking' in Developer Options -> Reboot to Bootloader -> Confirm on-device prompt.",
            "Erases all user data and may affect Widevine / Play Integrity attestation."),
        new("OnePlus", true, "https://service.oneplus.com",
            "Enable 'OEM unlocking' in Developer Options (global unlocked models) -> Boot to Fastboot.",
            "Carrier-locked variants require an official carrier SIM/token unlock first; all data is wiped."),
        new("Motorola", false, "https://en-us.support.motorola.com/app/standalone/bootloader/unlock-your-device-a",
            "Requires official OEM unlock key from Motorola's Bootloader Unlock Portal.",
            "Voids warranty on applicable regions and performs an immediate factory reset."),
        new("Xiaomi / Redmi / POCO", false, "https://new.c.mi.com",
            "Requires official Mi Account binding, waiting period, and Xiaomi's official unlock authorization.",
            "DroidForge does not bypass Xiaomi account authorization or waiting timers."),
        new("Samsung Galaxy", false, "https://developer.samsung.com",
            "Supported international models unlock via Download Mode (Odin/OEM Unlock toggle), not standard Fastboot.",
            "Triggers Samsung Knox eFuse permanently (0x1), disabling Samsung Pay/Pass; North American Snapdragon models do not expose OEM unlocking."),
    ];

    public async Task<Result<BootloaderUnlockStatus>> InspectBootloaderStatusAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<BootloaderUnlockStatus>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        if (device is null)
        {
            return Result<BootloaderUnlockStatus>.Failure(ErrorCode.DeviceNotFound, "Selected device is no longer connected.");
        }

        var prereqs = new List<string>
        {
            "IRREVERSIBLE IMPACT: Bootloader unlocking permanently erases all user data, may blow OEM hardware fuses permanently (e.g. Samsung Knox 0x1), and re-locking later performs another full factory reset.",
            "Back up all photos, documents, and credentials before unlocking.",
            "Remove Google/OEM accounts cleanly in Settings beforehand to avoid Factory Reset Protection (FRP) prompts.",
            "Enable 'OEM unlocking' inside Android Settings -> Developer Options.",
            "Ensure battery charge is >= 50% and use a reliable direct USB cable.",
        };

        if (device.Engine != DeviceEngine.Fastboot || device.Mode != DeviceMode.Bootloader)
        {
            return Result<BootloaderUnlockStatus>.Success(new BootloaderUnlockStatus(
                DeviceSerial: device.Serial,
                Product: device.Info?.Model ?? device.DisplayName,
                LockState: BootloaderLockState.Unknown,
                SecureBoot: null,
                UnlockAllowedByOem: null,
                IsInBootloaderMode: false,
                Summary: $"Device is currently in {device.Mode} mode ({device.Engine}). Reboot to Bootloader/Fastboot to inspect bootloader lock variables.",
                Prerequisites: prereqs));
        }

        var serialObj = validatedSerial.Value;
        var infoRes = await fastbootClient.GetBootloaderInfoAsync(serialObj, cancellationToken).ConfigureAwait(false);
        var abilityRes = await unlockClient.QueryUnlockAbilityAsync(serialObj, cancellationToken).ConfigureAwait(false);

        var info = infoRes.IsSuccess ? infoRes.Value : device.FastbootInfo;
        var lockState = info?.LockState ?? BootloaderLockState.Unknown;
        var unlockAllowed = abilityRes.IsSuccess ? abilityRes.Value : null;

        var summary = lockState switch
        {
            BootloaderLockState.Unlocked => "Bootloader is already UNLOCKED.",
            BootloaderLockState.Locked when unlockAllowed == false => "Bootloader is LOCKED and OEM Unlocking is DISABLED (get_unlock_ability = 0). Enable 'OEM unlocking' in Android Developer Options first.",
            BootloaderLockState.Locked when unlockAllowed == true => "Bootloader is LOCKED and OEM Unlocking is ALLOWED (get_unlock_ability = 1). Eligible for official Fastboot unlock.",
            BootloaderLockState.Locked => "Bootloader is LOCKED. Confirm 'OEM unlocking' is enabled in Developer Options before proceeding.",
            _ => "Bootloader lock state could not be determined from Fastboot variables.",
        };

        return Result<BootloaderUnlockStatus>.Success(new BootloaderUnlockStatus(
            DeviceSerial: serialObj.Value,
            Product: info?.Product ?? device.DisplayName,
            LockState: lockState,
            SecureBoot: info?.SecureBoot,
            UnlockAllowedByOem: unlockAllowed,
            IsInBootloaderMode: true,
            Summary: summary,
            Prerequisites: prereqs));
    }

    public async Task<Result<string>> ExecuteAuditedUnlockAsync(
        string serial,
        bool isAdvancedMode,
        bool acknowledgedDataErasure,
        CancellationToken cancellationToken = default)
    {
        if (!isAdvancedMode)
        {
            return Result<string>.Failure(
                ErrorCode.PermissionDenied,
                "Switch to Advanced Mode in the header before executing bootloader unlock operations.");
        }

        if (!acknowledgedDataErasure)
        {
            return Result<string>.Failure(
                ErrorCode.ValidationFailed,
                "You must explicitly acknowledge that unlocking the bootloader permanently erases all user data.");
        }

        var statusRes = await InspectBootloaderStatusAsync(serial, cancellationToken).ConfigureAwait(false);
        if (!statusRes.IsSuccess)
        {
            return Result<string>.Failure(statusRes.Error);
        }

        var status = statusRes.Value;
        if (!status.IsInBootloaderMode)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Device must be in Bootloader (Fastboot) mode to run 'fastboot flashing unlock'.");
        }

        if (status.LockState == BootloaderLockState.Unlocked)
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, "Bootloader is already unlocked.");
        }

        if (status.UnlockAllowedByOem == false)
        {
            return Result<string>.Failure(
                ErrorCode.PermissionDenied,
                "OEM Unlocking is disabled on this device (get_unlock_ability = 0). Boot into Android and enable 'OEM unlocking' in Developer Options first.");
        }

        if (!DeviceSerial.TryCreate(serial, out var validatedSerial))
        {
            return Result<string>.Failure(ErrorCode.InvalidArgument, "Invalid device serial.");
        }

        var serialObj = validatedSerial.Value;
        var expectedBootloaderProduct = status.LockState == BootloaderLockState.Unknown
            ? null
            : status.Product;
        if (deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialObj.Value, StringComparison.Ordinal))?.FastbootInfo?.Product is { } knownProduct
            && !string.IsNullOrWhiteSpace(knownProduct))
        {
            expectedBootloaderProduct = knownProduct;
        }
        else if (deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialObj.Value, StringComparison.Ordinal))?.DisplayName is { } displayName
            && string.Equals(expectedBootloaderProduct, displayName, StringComparison.Ordinal))
        {
            expectedBootloaderProduct = null;
        }

        var def = new OperationDefinition<string>
        {
            Name = $"Official Fastboot Bootloader Unlock ({status.Product})",
            Category = OperationCategory.Unlock,
            Risk = RiskLevel.Critical,
            DeviceSerial = serialObj.Value,
            LockMode = DeviceLockMode.Exclusive,
            Confirmation = new ConfirmationRequest
            {
                Title = "CRITICAL: Irreversible Bootloader Unlock (ALL DATA ERASED)",
                Message = $"Send official 'fastboot flashing unlock' to {status.Product} ({serialObj.Value})?\n\nTHIS IS NOT A REVERSIBLE ZERO-IMPACT ACTION. ALL USER DATA WILL BE PERMANENTLY WIPED.",
                Risk = RiskLevel.Critical,
                DataLossPossible = true,
                ConfirmButtonText = "Send Official Unlock Command",
                DeviceSerial = serialObj.Value,
                DeviceName = status.Product,
                Details =
                [
                    "This uses only Android's official 'fastboot flashing unlock' interface and requires physical on-device confirmation.",
                    "Bootloader unlocking is NOT cleanly reversible: it factory-resets the device immediately, may permanently trip OEM security fuses, and re-locking later wipes the device again.",
                    "DroidForge NEVER bypasses FRP, Google account locks, screen locks, or enterprise controls.",
                ],
            },
            ExecuteAsync = async ctx =>
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();

                // Verify device remains in Bootloader (Fastboot) mode in registry
                var liveRegistryDev = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serialObj.Value, StringComparison.Ordinal));
                if (liveRegistryDev is null || liveRegistryDev.Engine != DeviceEngine.Fastboot || liveRegistryDev.Mode != DeviceMode.Bootloader || liveRegistryDev.Status != DeviceStatus.Online)
                {
                    return Result<string>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Live pre-unlock abort: device is no longer online in Fastboot Bootloader mode (current: {liveRegistryDev?.Mode.ToString() ?? "Disconnected"}).");
                }

                // Anti-TOCTOU live revalidation immediately before sending unlock command
                ctx.ReportProgress(10.0, "Revalidating live Fastboot transport identity, lock state, and OEM unlock ability...");
                var liveInfoRes = await fastbootClient.GetBootloaderInfoAsync(serialObj, ctx.CancellationToken).ConfigureAwait(false);
                if (!liveInfoRes.IsSuccess)
                {
                    return Result<string>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Live pre-unlock identity check failed: {liveInfoRes.Error.Message}");
                }

                if (!string.IsNullOrWhiteSpace(liveInfoRes.Value.ReportedSerial)
                    && !liveInfoRes.Value.ReportedSerial.Equals(serialObj.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return Result<string>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Live pre-unlock transport mismatch: Fastboot reported serial '{liveInfoRes.Value.ReportedSerial}' instead of '{serialObj.Value}'.");
                }

                var liveProduct = liveInfoRes.Value.Product;
                if (!string.IsNullOrWhiteSpace(liveProduct)
                    && !string.IsNullOrWhiteSpace(expectedBootloaderProduct)
                    && !liveProduct.Equals(expectedBootloaderProduct, StringComparison.OrdinalIgnoreCase))
                {
                    return Result<string>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Live pre-unlock abort: connected device product changed from '{expectedBootloaderProduct}' to '{liveProduct}'.");
                }

                if (liveInfoRes.Value.LockState == BootloaderLockState.Unlocked)
                {
                    return Result<string>.Failure(ErrorCode.ValidationFailed, "Live check indicates bootloader is already unlocked.");
                }

                var liveAbility = await unlockClient.QueryUnlockAbilityAsync(serialObj, ctx.CancellationToken).ConfigureAwait(false);
                if (!liveAbility.IsSuccess)
                {
                    return Result<string>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Live pre-unlock abort: failed to verify OEM unlock ability ({liveAbility.Error.Message}).");
                }

                if (liveAbility.Value == false)
                {
                    return Result<string>.Failure(
                        ErrorCode.PermissionDenied,
                        "Live pre-unlock abort: OEM Unlocking is disabled (get_unlock_ability = 0).");
                }

                ctx.CancellationToken.ThrowIfCancellationRequested();
                ctx.ReportProgress(35.0, "Sending official 'fastboot flashing unlock'...");
                var res = await unlockClient.ExecuteFlashingUnlockAsync(serialObj, ctx.CancellationToken).ConfigureAwait(false);
                if (res.IsSuccess) ctx.ReportProgress(100.0, "Unlock command sent. Confirm on the device screen.");
                return res;
            },
        };

        var (_, outcome) = await operationEngine.RunAsync(def, cancellationToken).ConfigureAwait(false);
        return outcome;
    }
}
