namespace DroidForge.Application.Services;

public enum DebloatSafetyTier
{
    Safe = 0,
    Optional = 1,
    Caution = 2,
}

public sealed record OemPackageCatalogEntry(
    string PackageName,
    string Vendor,
    string FriendlyName,
    DebloatSafetyTier SafetyTier,
    string Description,
    bool RecommendDisableOverUninstall = true);

public interface IOemCatalogService
{
    OemPackageCatalogEntry? TryGetEntry(string? packageName);

    IReadOnlyList<OemPackageCatalogEntry> GetAllEntries();

    IReadOnlyList<OemPackageCatalogEntry> GetEntriesForManufacturer(string? manufacturer);

    bool IsProtectedCriticalPackage(string? packageName);
}

/// <summary>
/// Provides curated, vendor-grouped debloating classifications with conservative safety tiers.
/// Never classifies core OS framework, SystemUI, telephony, keystore, or Play Services runtime packages as safe to remove.
/// </summary>
public sealed class OemCatalogService : IOemCatalogService
{
    private static readonly HashSet<string> ProtectedCorePackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "android",
        "com.android.systemui",
        "com.android.settings",
        "com.android.phone",
        "com.android.providers.settings",
        "com.android.providers.telephony",
        "com.android.providers.contacts",
        "com.android.shell",
        "com.google.android.gms",
        "com.google.android.gsf",
        "com.android.vending",
        "com.miui.securitycenter",
        "com.samsung.android.knox.containercore",
    };

    private static readonly OemPackageCatalogEntry[] CatalogEntries =
    [
        // Cross-OEM Partner / Preload Stubs
        new("com.facebook.services", "Partner Stub", "Meta Services Stub", DebloatSafetyTier.Safe, "Background Meta app updater service preloaded on partner OEM ROMs."),
        new("com.facebook.system", "Partner Stub", "Meta App Installer", DebloatSafetyTier.Safe, "Preloaded Meta system stub installer."),
        new("com.facebook.appmanager", "Partner Stub", "Meta App Manager", DebloatSafetyTier.Safe, "Preloaded Meta update helper stub."),

        // Google Optional Preloads
        new("com.google.android.feedback", "Google", "Market Feedback Agent", DebloatSafetyTier.Safe, "Google Play feedback reporter service."),
        new("com.google.mainline.telemetry", "Google", "Mainline Telemetry", DebloatSafetyTier.Safe, "Project Mainline telemetry collector."),
        new("com.google.android.apps.tachyon", "Google", "Google Meet (Legacy Duo)", DebloatSafetyTier.Safe, "Preinstalled video calling client; safe to disable if unused."),
        new("com.google.android.videos", "Google", "Google TV / Play Movies", DebloatSafetyTier.Safe, "Preinstalled media storefront app."),
        new("com.google.android.apps.magazines", "Google", "Google News", DebloatSafetyTier.Safe, "Preinstalled news aggregator."),
        new("com.google.android.music", "Google", "Play Music Stub", DebloatSafetyTier.Safe, "Legacy preinstalled music stub."),
        new("com.google.android.ar.core", "Google", "Google Play Services for AR", DebloatSafetyTier.Optional, "ARCore runtime; only keep if using AR/Lens 3D apps."),
        new("com.google.android.apps.wellbeing", "Google", "Digital Wellbeing", DebloatSafetyTier.Optional, "Usage timer & bedtime dashboard."),

        // Samsung One UI
        new("com.samsung.android.app.tips", "Samsung", "Samsung Tips", DebloatSafetyTier.Safe, "Preinstalled One UI tips and onboarding cards."),
        new("com.samsung.android.bixby.agent", "Samsung", "Bixby Voice", DebloatSafetyTier.Safe, "Samsung voice assistant; safe to disable if unused."),
        new("com.samsung.android.bixby.wakeup", "Samsung", "Bixby Voice Wakeup", DebloatSafetyTier.Safe, "Wake-word listener for Bixby Voice."),
        new("com.samsung.android.game.gamehome", "Samsung", "Samsung Gaming Hub", DebloatSafetyTier.Safe, "Samsung Game Launcher / Gaming Hub frontend."),
        new("com.samsung.android.game.gos", "Samsung", "Game Optimizing Service", DebloatSafetyTier.Optional, "Thermal/FPS tuner for games; disabling changes gaming throttling behavior."),
        new("com.samsung.android.arzone", "Samsung", "AR Zone", DebloatSafetyTier.Safe, "AR Doodle and Emoji camera extras."),
        new("com.samsung.android.kidsinstaller", "Samsung", "Samsung Kids Installer", DebloatSafetyTier.Safe, "On-demand Samsung Kids mode installer."),
        new("com.samsung.android.spayfw", "Samsung", "Samsung Wallet Framework", DebloatSafetyTier.Optional, "Payment card helper; keep if using Samsung Pay / Wallet."),
        new("com.samsung.android.rubin.app", "Samsung", "Customization Service", DebloatSafetyTier.Safe, "Samsung personalized recommendations telemetry."),
        new("com.samsung.android.scloud", "Samsung", "Samsung Cloud", DebloatSafetyTier.Optional, "Cloud backup client; keep if using Samsung Cloud sync."),

        // Xiaomi / Redmi / POCO (MIUI / HyperOS)
        new("com.miui.analytics", "Xiaomi", "MIUI Analytics", DebloatSafetyTier.Safe, "MIUI / HyperOS telemetry & ad analytics component."),
        new("com.miui.msa.global", "Xiaomi", "MIUI System Ads (msa)", DebloatSafetyTier.Safe, "Global MIUI system ad delivery daemon."),
        new("com.miui.daemon", "Xiaomi", "MIUI Usage Daemon", DebloatSafetyTier.Safe, "Background telemetry collection daemon on MIUI."),
        new("com.xiaomi.mipicks", "Xiaomi", "GetApps Store", DebloatSafetyTier.Safe, "Xiaomi secondary app store (Global GetApps)."),
        new("com.miui.yellowpage", "Xiaomi", "MIUI Yellow Pages", DebloatSafetyTier.Safe, "Dialer business directory lookup extension."),
        new("com.xiaomi.joyose", "Xiaomi", "Joyose Game/Analytics Helper", DebloatSafetyTier.Caution, "Game turbo / cloud scheduling service; disable with care on gaming sessions."),
        new("com.miui.player", "Xiaomi", "Mi Music", DebloatSafetyTier.Safe, "Preinstalled MIUI music player with online ads."),
        new("com.miui.videoplayer", "Xiaomi", "Mi Video", DebloatSafetyTier.Safe, "Preinstalled MIUI video player."),
        new("com.miui.cloudservice", "Xiaomi", "Xiaomi Cloud", DebloatSafetyTier.Optional, "Xiaomi Cloud sync & Find Device helper; keep if using Mi Cloud."),

        // OnePlus / OPPO / Realme (OxygenOS / ColorOS)
        new("com.heytap.market", "OnePlus/OPPO", "App Market (HeyTap)", DebloatSafetyTier.Safe, "HeyTap alternative app store preload."),
        new("com.heytap.cloud", "OnePlus/OPPO", "HeyTap Cloud", DebloatSafetyTier.Optional, "HeyTap cloud backup client; keep if syncing via OPPO/OnePlus account."),
        new("com.oplus.games", "OnePlus/OPPO", "OPlus Games", DebloatSafetyTier.Safe, "Gaming dashboard overlay for ColorOS/OxygenOS."),
        new("com.oneplus.brickmode", "OnePlus/OPPO", "Zen Space / Zen Mode", DebloatSafetyTier.Safe, "Lock-out digital break app; safe to disable if unused."),
        new("com.oplus.apprecover", "OnePlus/OPPO", "Recover System Apps", DebloatSafetyTier.Caution, "Tool to restore uninstalled system apps on ColorOS/OxygenOS."),

        // Motorola
        new("com.motorola.demo", "Motorola", "Moto Retail Demo", DebloatSafetyTier.Safe, "Store retail demo preload."),
        new("com.motorola.genie", "Motorola", "Device Help / Moto Feedback", DebloatSafetyTier.Safe, "Motorola onboarding & device help tips."),
        new("com.motorola.ccc.notification", "Motorola", "Moto Notifications", DebloatSafetyTier.Safe, "Motorola promotional / feedback notification agent."),
        new("com.motorola.gamemode", "Motorola", "Moto Gametime", DebloatSafetyTier.Safe, "Gaming overlay toolkit; safe if unused."),
    ];

    private static readonly Dictionary<string, OemPackageCatalogEntry> Lookup =
        CatalogEntries.ToDictionary(e => e.PackageName, StringComparer.OrdinalIgnoreCase);

    public OemPackageCatalogEntry? TryGetEntry(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName) || IsProtectedCriticalPackage(packageName))
        {
            return null;
        }

        return Lookup.TryGetValue(packageName.Trim(), out var entry) ? entry : null;
    }

    public IReadOnlyList<OemPackageCatalogEntry> GetAllEntries() => CatalogEntries;

    public IReadOnlyList<OemPackageCatalogEntry> GetEntriesForManufacturer(string? manufacturer)
    {
        if (string.IsNullOrWhiteSpace(manufacturer))
        {
            return CatalogEntries;
        }

        var normalized = manufacturer.Trim();
        return CatalogEntries
            .Where(e =>
                e.Vendor.Equals("Google", StringComparison.OrdinalIgnoreCase)
                || e.Vendor.Equals("Partner Stub", StringComparison.OrdinalIgnoreCase)
                || e.Vendor.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || (normalized.Contains("Redmi", StringComparison.OrdinalIgnoreCase) && e.Vendor == "Xiaomi")
                || (normalized.Contains("POCO", StringComparison.OrdinalIgnoreCase) && e.Vendor == "Xiaomi")
                || (normalized.Contains("OPPO", StringComparison.OrdinalIgnoreCase) && e.Vendor.Contains("OPPO", StringComparison.OrdinalIgnoreCase))
                || (normalized.Contains("Realme", StringComparison.OrdinalIgnoreCase) && e.Vendor.Contains("OPPO", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    public bool IsProtectedCriticalPackage(string? packageName) =>
        !string.IsNullOrWhiteSpace(packageName) && ProtectedCorePackages.Contains(packageName.Trim());
}
