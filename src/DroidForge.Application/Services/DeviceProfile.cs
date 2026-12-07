using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DroidForge.Core.Enums;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public sealed record ProfilePermissionRule(string PackageName, string Permission);

/// <summary>
/// Declarative, portable configuration profile for provisioning or debloating Android devices
/// deterministically across one or multiple connected USB/Wi-Fi devices.
/// </summary>
public sealed record DeviceProfile
{
    public int SchemaVersion { get; init; } = 1;

    public string Name { get; init; } = "Untitled Profile";

    public string Description { get; init; } = string.Empty;

    public IReadOnlyList<string> TargetManufacturers { get; init; } = [];

    public IReadOnlyList<string> DisablePackages { get; init; } = [];

    public IReadOnlyList<string> EnablePackages { get; init; } = [];

    public IReadOnlyList<ProfilePermissionRule> GrantPermissions { get; init; } = [];

    public IReadOnlyList<ProfilePermissionRule> RevokePermissions { get; init; } = [];
}

public static partial class DeviceProfileSerializer
{
    public const int MaxTotalRules = 250;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(DeviceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return JsonSerializer.Serialize(profile, JsonOptions);
    }

    public static Result<DeviceProfile> ParseAndValidate(string json, IOemCatalogService? catalogService = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result<DeviceProfile>.Failure(ErrorCode.ValidationFailed, "Device profile JSON cannot be empty.");
        }

        DeviceProfile? profile;
        try
        {
            profile = JsonSerializer.Deserialize<DeviceProfile>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            return Result<DeviceProfile>.Failure(ErrorCode.ValidationFailed, $"Invalid device profile JSON: {ex.Message}");
        }

        if (profile is null)
        {
            return Result<DeviceProfile>.Failure(ErrorCode.ValidationFailed, "Device profile JSON deserialized to null.");
        }

        return Validate(profile, catalogService);
    }

    public static Result<DeviceProfile> Validate(DeviceProfile profile, IOemCatalogService? catalogService = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.SchemaVersion != 1)
        {
            return Result<DeviceProfile>.Failure(
                ErrorCode.ValidationFailed,
                $"Unsupported device profile schemaVersion '{profile.SchemaVersion}'. Expected schemaVersion 1.");
        }

        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 120)
        {
            return Result<DeviceProfile>.Failure(
                ErrorCode.ValidationFailed,
                "Device profile name must be between 1 and 120 characters.");
        }

        var totalRules = profile.DisablePackages.Count
            + profile.EnablePackages.Count
            + profile.GrantPermissions.Count
            + profile.RevokePermissions.Count;

        if (totalRules == 0)
        {
            return Result<DeviceProfile>.Failure(
                ErrorCode.ValidationFailed,
                "Device profile contains zero package or permission rules.");
        }

        if (totalRules > MaxTotalRules)
        {
            return Result<DeviceProfile>.Failure(
                ErrorCode.ValidationFailed,
                $"Device profile exceeds maximum limit of {MaxTotalRules} rules per run.");
        }

        var catalog = catalogService ?? new OemCatalogService();

        foreach (var pkg in profile.DisablePackages)
        {
            if (!AndroidPackageName.TryCreate(pkg, out var validated, out var pkgError))
            {
                return Result<DeviceProfile>.Failure(ErrorCode.ValidationFailed, pkgError ?? $"Invalid package name in disablePackages: '{pkg}'.");
            }

            if (catalog.IsProtectedCriticalPackage(validated.Value.Value))
            {
                return Result<DeviceProfile>.Failure(
                    ErrorCode.PermissionDenied,
                    $"Profile refused: '{validated.Value.Value}' is a protected critical Android OS package and cannot be disabled.");
            }
        }

        foreach (var pkg in profile.EnablePackages)
        {
            if (!AndroidPackageName.TryCreate(pkg, out _, out var pkgError))
            {
                return Result<DeviceProfile>.Failure(ErrorCode.ValidationFailed, pkgError ?? $"Invalid package name in enablePackages: '{pkg}'.");
            }
        }

        foreach (var rule in profile.GrantPermissions.Concat(profile.RevokePermissions))
        {
            if (!AndroidPackageName.TryCreate(rule.PackageName, out _, out var pkgError))
            {
                return Result<DeviceProfile>.Failure(ErrorCode.ValidationFailed, pkgError ?? $"Invalid package name in permission rule: '{rule.PackageName}'.");
            }

            if (string.IsNullOrWhiteSpace(rule.Permission) || !PermissionPattern().IsMatch(rule.Permission.Trim()))
            {
                return Result<DeviceProfile>.Failure(ErrorCode.ValidationFailed, $"Invalid Android permission identifier: '{rule.Permission}'.");
            }
        }

        return Result<DeviceProfile>.Success(profile);
    }

    public static DeviceProfile CreateConservativeCatalogProfile(string? manufacturer, IOemCatalogService? catalogService = null)
    {
        var catalog = catalogService ?? new OemCatalogService();
        var entries = catalog.GetEntriesForManufacturer(manufacturer)
            .Where(e => e.SafetyTier == DebloatSafetyTier.Safe)
            .Select(e => e.PackageName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var scopeLabel = string.IsNullOrWhiteSpace(manufacturer) ? "Universal Safe" : $"{manufacturer.Trim()} Conservative";
        return new DeviceProfile
        {
            SchemaVersion = 1,
            Name = $"{scopeLabel} Debloat Profile",
            Description = "Disables strictly safe-tier telemetry, ad services, and optional vendor preloads while preserving core OS components.",
            TargetManufacturers = string.IsNullOrWhiteSpace(manufacturer) ? [] : [manufacturer.Trim()],
            DisablePackages = entries,
        };
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.]{3,160}$")]
    private static partial Regex PermissionPattern();
}
