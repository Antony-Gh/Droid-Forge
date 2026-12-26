using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DroidForge.Application;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Desktop.Dialogs;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.ViewModels;
using DroidForge.Desktop.Views;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Database;
using DroidForge.Modules;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DroidForge.Desktop.Tests;

[Collection("DesktopStaticUiState")]
public sealed partial class Phase3LocalizationAndUiTests : IDisposable
{
    private static readonly string[] SupportedCultures = ["en", "es", "fr", "de", "ar"];

    private static readonly (string Code, string FileName)[] ResxFiles =
    [
        ("en", "Strings.resx"),
        ("es", "Strings.es.resx"),
        ("fr", "Strings.fr.resx"),
        ("de", "Strings.de.resx"),
        ("ar", "Strings.ar.resx"),
    ];

    private readonly string _tempDir;
    private readonly string _fakeBinDir;

    public Phase3LocalizationAndUiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-phase3-ui-" + Guid.NewGuid().ToString("N"));
        _fakeBinDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(_fakeBinDir);
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "adb.exe" : "adb"), "mock");
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "fastboot.exe" : "fastboot"), "mock");
    }

    public void Dispose()
    {
        Strings.ApplyLanguage(null);
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup locks.
        }
    }

    [Fact]
    public void AllResxFiles_HaveIdenticalNonEmptyKeySets_AndPreserveTestAssertedStrings()
    {
        var resourcesDir = Path.Combine(FindRepositoryRoot(), "src", "DroidForge.Desktop", "Resources");
        var parsedByCulture = LoadResxByCulture(resourcesDir);

        var englishKeys = parsedByCulture["en"].Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var (code, _) in ResxFiles.Where(r => r.Code != "en"))
        {
            var satelliteKeys = parsedByCulture[code].Keys.ToHashSet(StringComparer.Ordinal);
            var missing = englishKeys.Except(satelliteKeys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var extra = satelliteKeys.Except(englishKeys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();

            Assert.True(
                missing.Count == 0 && extra.Count == 0,
                $"Key parity mismatch for culture '{code}'. Missing ({missing.Count}): [{string.Join(", ", missing.Take(20))}]. Extra ({extra.Count}): [{string.Join(", ", extra.Take(20))}].");
        }

        var en = parsedByCulture["en"];
        Assert.Equal("Normal Mode", en["ModeNormal"]);
        Assert.Equal("Advanced Mode", en["ModeAdvanced"]);
        Assert.Equal("Android Platform Tools", en["SettingsPlatformToolsTitle"]);
        Assert.Equal("Inspect Companion", en["ConnInspectCompanion"]);
        Assert.Equal("Enable TCP/IP Mode...", en["ConnEnableTcpIp"]);
        Assert.Equal("Mute Audio (--no-audio)", en["DevMgrOptMuteAudio"]);
        Assert.Equal("Virtual Display (--new-display)", en["DevMgrOptVirtualDisplay"]);
        Assert.Equal("Save Preset", en["DevMgrSavePreset"]);
        Assert.Equal("Bypass low targetSdk block (Android 14+)", en["AppMgrBypassLowTargetSdk"]);

        Assert.Equal("Modo Avanzado", parsedByCulture["es"]["ModeAdvanced"]);
        Assert.Equal("Mode Avancé", parsedByCulture["fr"]["ModeAdvanced"]);
        Assert.Equal("Erweiterter Modus", parsedByCulture["de"]["ModeAdvanced"]);
        Assert.Equal("الوضع المتقدم", parsedByCulture["ar"]["ModeAdvanced"]);
    }

    [Fact]
    public void AllResxFiles_HaveIdenticalFormatPlaceholders_AndResolveStringsAndModuleCatalogAcrossFiveCultures()
    {
        var resourcesDir = Path.Combine(FindRepositoryRoot(), "src", "DroidForge.Desktop", "Resources");
        var resxByCulture = LoadResxByCulture(resourcesDir);

        var englishEntries = resxByCulture["en"];
        var englishPlaceholders = englishEntries.ToDictionary(
            kvp => kvp.Key,
            kvp => ExtractPlaceholderIndices(kvp.Value),
            StringComparer.Ordinal);

        foreach (var (code, _) in ResxFiles.Where(r => r.Code != "en"))
        {
            var satelliteEntries = resxByCulture[code];
            Assert.Equal(englishEntries.Count, satelliteEntries.Count);

            foreach (var (key, expectedPlaceholders) in englishPlaceholders)
            {
                Assert.True(satelliteEntries.TryGetValue(key, out var satelliteValue), $"Key '{key}' missing in '{code}'.");
                var actualPlaceholders = ExtractPlaceholderIndices(satelliteValue!);
                Assert.True(
                    expectedPlaceholders.SequenceEqual(actualPlaceholders),
                    $"Format placeholder mismatch for key '{key}' in '{code}': expected [{string.Join(", ", expectedPlaceholders)}] but found [{string.Join(", ", actualPlaceholders)}] (value: '{satelliteValue}').");
            }
        }

        var stringProperties = typeof(Strings)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(string) && p.GetMethod is not null)
            .ToList();
        Assert.NotEmpty(stringProperties);
        Assert.Equal(12, ModuleCatalog.All.Count);

        try
        {
            foreach (var lang in SupportedCultures)
            {
                Strings.ApplyLanguage(lang);
                var cultureEntries = resxByCulture[lang];

                foreach (var prop in stringProperties)
                {
                    var value = prop.GetValue(null) as string;
                    Assert.False(
                        string.IsNullOrWhiteSpace(value),
                        $"Strings.{prop.Name} returned null or whitespace for culture '{lang}'.");
                }

                foreach (var module in ModuleCatalog.All)
                {
                    var expectedTitle = cultureEntries[$"ModuleTitle{module.Id}"];
                    var expectedShortTitle = cultureEntries[$"ModuleShortTitle{module.Id}"];
                    var expectedSubtitle = cultureEntries[$"ModuleSubtitle{module.Id}"];

                    var actualTitle = Strings.GetModuleTitle(module.Id, module.Title);
                    var actualShortTitle = Strings.GetModuleShortTitle(module.Id, module.ShortTitle);
                    var actualSubtitle = Strings.GetModuleSubtitle(module.Id, module.Subtitle);

                    Assert.False(string.IsNullOrWhiteSpace(actualTitle), $"Module title empty for {module.Id} ({lang}).");
                    Assert.False(string.IsNullOrWhiteSpace(actualShortTitle), $"Module short title empty for {module.Id} ({lang}).");
                    Assert.False(string.IsNullOrWhiteSpace(actualSubtitle), $"Module subtitle empty for {module.Id} ({lang}).");

                    Assert.Equal(expectedTitle, actualTitle);
                    Assert.Equal(expectedShortTitle, actualShortTitle);
                    Assert.Equal(expectedSubtitle, actualSubtitle);
                }
            }
        }
        finally
        {
            Strings.ApplyLanguage(null);
        }
    }

    private static Dictionary<string, Dictionary<string, string>> LoadResxByCulture(string resourcesDir)
    {
        var parsedByCulture = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (code, fileName) in ResxFiles)
        {
            var path = Path.Combine(resourcesDir, fileName);
            Assert.True(File.Exists(path), $"Expected localization file missing: {path}");

            var doc = XDocument.Load(path);
            var dataElements = doc.Root?.Elements("data").ToList() ?? [];
            Assert.NotEmpty(dataElements);

            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var elem in dataElements)
            {
                var name = elem.Attribute("name")?.Value;
                Assert.False(string.IsNullOrWhiteSpace(name), $"Unnamed <data> element found in {fileName}.");
                Assert.True(
                    entries.TryAdd(name!, elem.Element("value")?.Value ?? string.Empty),
                    $"Duplicate key '{name}' found in {fileName}.");
                Assert.False(
                    string.IsNullOrWhiteSpace(entries[name!]),
                    $"Empty or whitespace value for key '{name}' in {fileName}.");
            }

            parsedByCulture[code] = entries;
        }

        return parsedByCulture;
    }

    private static int[] ExtractPlaceholderIndices(string value)
    {
        var unescaped = value
            .Replace("{{", string.Empty, StringComparison.Ordinal)
            .Replace("}}", string.Empty, StringComparison.Ordinal);
        return FormatPlaceholderRegex()
            .Matches(unescaped)
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .OrderBy(i => i)
            .ToArray();
    }

    [Fact]
    public void AllViewAxamlLocalizeKeys_ExistInAllFiveCultures_AndResolveViaResourceManager()
    {
        var repoRoot = FindRepositoryRoot();
        var viewsDir = Path.Combine(repoRoot, "src", "DroidForge.Desktop", "Views");
        var resourcesDir = Path.Combine(repoRoot, "src", "DroidForge.Desktop", "Resources");

        var axamlFiles = Directory.GetFiles(viewsDir, "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(axamlFiles);

        var viewKeys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in axamlFiles)
        {
            var content = File.ReadAllText(file);
            foreach (Match match in LocalizeRegex().Matches(content))
            {
                viewKeys.Add(match.Groups[1].Value);
            }
        }

        Assert.NotEmpty(viewKeys);

        var resxByCulture = LoadResxByCulture(resourcesDir);

        try
        {
            foreach (var key in viewKeys)
            {
                Assert.True(resxByCulture["en"].ContainsKey(key), $"View key '{key}' is missing from Strings.resx.");

                foreach (var lang in SupportedCultures)
                {
                    Assert.True(
                        resxByCulture[lang].TryGetValue(key, out var expectedValue) && !string.IsNullOrWhiteSpace(expectedValue),
                        $"View key '{key}' is missing or empty in '{lang}' .resx.");

                    var culture = CultureInfo.GetCultureInfo(lang);
                    var rmRaw = Strings.ResourceManager.GetString(key, culture);
                    Assert.False(string.IsNullOrWhiteSpace(rmRaw), $"ResourceManager returned null/empty for '{key}' ({lang}).");

                    var resolved = Strings.Get(key, culture);
                    Assert.False(string.IsNullOrWhiteSpace(resolved), $"Strings.Get returned empty for '{key}' ({lang}).");
                    Assert.False(
                        string.Equals(resolved, key, StringComparison.Ordinal) && !string.Equals(expectedValue, key, StringComparison.Ordinal),
                        $"Strings.Get fell back to raw key '{key}' for culture '{lang}'.");
                }
            }
        }
        finally
        {
            Strings.ApplyLanguage(null);
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DroidForge.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate DroidForge.sln walking up from '{AppContext.BaseDirectory}'.");
    }

    [AvaloniaFact]
    public async Task MainWindow_SwitchesLanguagesLive_AppliesArabicRtl_AndPinsTechnicalSurfacesLeftToRight()
    {
        Strings.ApplyLanguage("en");
        MainWindow? window = null;
        try
        {
            var runner = new Phase3TestProcessRunner();
            using var sp = BuildDesktopProvider(runner);
            await InitializeServicesAsync(sp);

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            window = new MainWindow { DataContext = mainVm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 1. Initial English (LTR) assertions
            var en = CultureInfo.GetCultureInfo("en");
            Assert.Equal(FlowDirection.LeftToRight, window.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, mainVm.WorkspaceFlowDirection);
            AssertRenderedButtonText(window, Strings.Get("ShellScanDevices", en));
            AssertRenderedTextBlock(window, Strings.Get("ModuleTitleDashboard", en));

            // 2. Navigate to Settings and switch live to Spanish ("es")
            mainVm.NavigateTo(NavigationSectionId.Settings);
            Dispatcher.UIThread.RunJobs();
            var settingsVm = Assert.IsType<SettingsViewModel>(mainVm.CurrentPage);

            await SwitchLanguageAsync(settingsVm, "es");
            var es = CultureInfo.GetCultureInfo("es");
            Assert.Equal(FlowDirection.LeftToRight, window.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, mainVm.WorkspaceFlowDirection);
            AssertRenderedButtonText(window, Strings.Get("ShellScanDevices", es));
            AssertRenderedTextBlock(window, Strings.Get("ModeNormal", es));
            AssertRenderedTextBlock(window, Strings.Get("SettingsPlatformToolsTitle", es));
            mainVm.IsAdvancedMode = true;
            Dispatcher.UIThread.RunJobs();
            AssertRenderedTextBlock(window, Strings.Get("ModeAdvanced", es));
            mainVm.IsAdvancedMode = false;
            Dispatcher.UIThread.RunJobs();

            // 3. Switch live to Arabic ("ar" RTL) and pin mirror / QR / .mono surfaces LeftToRight
            await SwitchLanguageAsync(settingsVm, "ar");
            var ar = CultureInfo.GetCultureInfo("ar");
            Assert.Equal(FlowDirection.RightToLeft, window.FlowDirection);
            Assert.Equal(FlowDirection.RightToLeft, mainVm.WorkspaceFlowDirection);
            AssertRenderedButtonText(window, Strings.Get("ShellScanDevices", ar));
            AssertRenderedTextBlock(window, Strings.Get("ModeNormal", ar));
            AssertRenderedTextBlock(window, Strings.Get("SettingsPlatformToolsTitle", ar));

            mainVm.NavigateTo(NavigationSectionId.DeviceManager);
            Dispatcher.UIThread.RunJobs();
            var deviceMgrView = window.GetVisualDescendants().OfType<DeviceManagerView>().Last();
            var focusHost = deviceMgrView.FindControl<Border>("EmbeddedMirrorViewportFocusHost");
            var mirrorImage = deviceMgrView.FindControl<Image>("EmbeddedMirrorImage");
            Assert.NotNull(focusHost);
            Assert.NotNull(mirrorImage);
            Assert.Equal(FlowDirection.LeftToRight, focusHost!.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, mirrorImage!.FlowDirection);

            mainVm.NavigateTo(NavigationSectionId.ConnectionCenter);
            Dispatcher.UIThread.RunJobs();
            var connView = window.GetVisualDescendants().OfType<ConnectionCenterView>().Last();
            var qrCanvas = connView.GetVisualDescendants().OfType<Canvas>().Single();
            Assert.Equal(FlowDirection.LeftToRight, qrCanvas.FlowDirection);

            mainVm.NavigateTo(NavigationSectionId.FileManager);
            Dispatcher.UIThread.RunJobs();
            var fmView = window.GetVisualDescendants().OfType<FileManagerView>().Last();
            AssertMonoControlsLeftToRight(fmView);

            // 4. Switch live to French ("fr") and German ("de") and restore LTR
            mainVm.NavigateTo(NavigationSectionId.Settings);
            Dispatcher.UIThread.RunJobs();

            await SwitchLanguageAsync(settingsVm, "fr");
            var fr = CultureInfo.GetCultureInfo("fr");
            Assert.Equal(FlowDirection.LeftToRight, window.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, mainVm.WorkspaceFlowDirection);
            AssertRenderedButtonText(window, Strings.Get("ShellScanDevices", fr));
            AssertRenderedTextBlock(window, Strings.Get("ModeNormal", fr));
            AssertRenderedTextBlock(window, Strings.Get("SettingsPlatformToolsTitle", fr));

            await SwitchLanguageAsync(settingsVm, "de");
            var de = CultureInfo.GetCultureInfo("de");
            Assert.Equal(FlowDirection.LeftToRight, window.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, mainVm.WorkspaceFlowDirection);
            AssertRenderedButtonText(window, Strings.Get("ShellScanDevices", de));
            AssertRenderedTextBlock(window, Strings.Get("ModeNormal", de));
            AssertRenderedTextBlock(window, Strings.Get("SettingsPlatformToolsTitle", de));

            // 5. Navigate across all 12 sections in German (LTR) and Arabic (RTL) with zero exceptions
            foreach (var section in Enum.GetValues<NavigationSectionId>())
            {
                mainVm.NavigateTo(section);
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(mainVm.CurrentPage);
                Assert.Equal(FlowDirection.LeftToRight, window.FlowDirection);
            }

            mainVm.NavigateTo(NavigationSectionId.Settings);
            Dispatcher.UIThread.RunJobs();
            await SwitchLanguageAsync(settingsVm, "ar");
            Assert.Equal(FlowDirection.RightToLeft, window.FlowDirection);

            foreach (var section in Enum.GetValues<NavigationSectionId>())
            {
                mainVm.NavigateTo(section);
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(mainVm.CurrentPage);
                Assert.Equal(FlowDirection.RightToLeft, window.FlowDirection);
            }
        }
        finally
        {
            window?.Close();
            Strings.ApplyLanguage(null);
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_RefreshesCachedCollectionsAndConfirmationFormatLive_PinsMedallionsAndMonoViews_AndRevertsRtlToLtr()
    {
        var originalUiCulture = CultureInfo.CurrentUICulture;
        MainWindow? window = null;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Strings.ApplyLanguage(null);

            var runner = new Phase3TestProcessRunner();
            using var sp = BuildDesktopProvider(runner);
            await InitializeServicesAsync(sp);

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            window = new MainWindow { DataContext = mainVm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var en = CultureInfo.GetCultureInfo("en");
            var ar = CultureInfo.GetCultureInfo("ar");

            // 1. Navigate to Settings in en-US System Default and verify initial collections + MainWindow medallion
            mainVm.NavigateTo(NavigationSectionId.Settings);
            Dispatcher.UIThread.RunJobs();
            var settingsVm = Assert.IsType<SettingsViewModel>(mainVm.CurrentPage);
            Assert.Equal(Strings.Get("SettingsLanguageSystemDefault", en), settingsVm.AvailableUiLanguages[0].DisplayName);
            AssertNavigationItemsLocalized(mainVm, en);
            AssertBrandMedallionLeftToRight(window, excludeSettingsView: true);

            // 2. Switch live to Arabic ("ar") and verify ViewModel collections, ConfirmationRiskFormat, medallions, and .mono views
            await SwitchLanguageAsync(settingsVm, "ar");
            Assert.Equal(FlowDirection.RightToLeft, window.FlowDirection);
            Assert.Equal(FlowDirection.RightToLeft, mainVm.WorkspaceFlowDirection);
            Assert.Equal(Strings.Get("SettingsLanguageSystemDefault", ar), settingsVm.AvailableUiLanguages[0].DisplayName);
            AssertNavigationItemsLocalized(mainVm, ar);

            var confirmationVm = new ConfirmationPromptViewModel(
                new ConfirmationRequest
                {
                    Title = "T",
                    Message = "M",
                    Risk = RiskLevel.High,
                    ConfirmButtonText = "OK",
                },
                maskSerial: true,
                _ => { });
            Assert.Equal(
                string.Format(ar, Strings.Get("ConfirmationRiskFormat", ar), RiskLevel.High),
                confirmationVm.RiskLabel);

            AssertBrandMedallionLeftToRight(window, excludeSettingsView: true);
            var settingsView = window.GetVisualDescendants().OfType<SettingsView>().Last();
            AssertBrandMedallionLeftToRight(settingsView, excludeSettingsView: false);
            AssertMonoControlsLeftToRight(settingsView);

            mainVm.NavigateTo(NavigationSectionId.RepairCenter);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(FlowDirection.RightToLeft, window.FlowDirection);
            var repairView = window.GetVisualDescendants().OfType<RepairCenterView>().Last();
            AssertMonoControlsLeftToRight(repairView);

            mainVm.NavigateTo(NavigationSectionId.LogsAndHistory);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(FlowDirection.RightToLeft, window.FlowDirection);
            var logsView = window.GetVisualDescendants().OfType<LogsHistoryView>().Last();
            AssertMonoControlsLeftToRight(logsView);

            // 3. Revert live from "ar" -> "en", switch back to "ar", then revert live from "ar" -> "" (System Default)
            mainVm.NavigateTo(NavigationSectionId.Settings);
            Dispatcher.UIThread.RunJobs();

            await SwitchLanguageAsync(settingsVm, "en");
            Assert.Equal(FlowDirection.LeftToRight, window.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, mainVm.WorkspaceFlowDirection);
            Assert.Equal("System Default", settingsVm.AvailableUiLanguages[0].DisplayName);
            AssertNavigationItemsLocalized(mainVm, en);

            await SwitchLanguageAsync(settingsVm, "ar");
            Assert.Equal(FlowDirection.RightToLeft, window.FlowDirection);
            Assert.Equal(FlowDirection.RightToLeft, mainVm.WorkspaceFlowDirection);

            await SwitchLanguageAsync(settingsVm, string.Empty);
            Assert.Equal(FlowDirection.LeftToRight, window.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, mainVm.WorkspaceFlowDirection);
            Assert.Equal("System Default", settingsVm.AvailableUiLanguages[0].DisplayName);
            AssertNavigationItemsLocalized(mainVm, en);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
            window?.Close();
            Strings.ApplyLanguage(null);
        }
    }

    [AvaloniaFact]
    public async Task DeviceManagerView_AudioControlsAndLightThemeDangerButtons_BindAndRenderCleanly()
    {
        Strings.ApplyLanguage("en");
        var previousTheme = Avalonia.Application.Current?.RequestedThemeVariant;
        MainWindow? window = null;
        try
        {
            var runner = new Phase3TestProcessRunner();
            var fakeMirror = new FakeCleanMirrorService();
            using var sp = BuildDesktopProvider(runner, fakeMirror);
            await InitializeServicesAsync(sp);

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            window = new MainWindow { DataContext = mainVm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 1. Navigate to DeviceManager and verify pre-start audio status chip
            mainVm.NavigateTo(NavigationSectionId.DeviceManager);
            Dispatcher.UIThread.RunJobs();
            var deviceMgrVm = Assert.IsType<DeviceManagerViewModel>(mainVm.CurrentPage);
            var deviceMgrView = window.GetVisualDescendants().OfType<DeviceManagerView>().Last();

            var audioChip = deviceMgrView.FindControl<Border>("EmbeddedAudioStatusChip");
            Assert.NotNull(audioChip);
            var chipText = audioChip!.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Equal("Audio: Ready (Android 10+ opt-in)", chipText.Text);

            // 2. Start embedded mirror and exercise EmbeddedAudioMuteButton + EmbeddedAudioVolumeSlider
            await deviceMgrVm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(deviceMgrVm.IsEmbeddedMirrorActive);

            var muteButton = deviceMgrView.FindControl<Button>("EmbeddedAudioMuteButton");
            var volumeSlider = deviceMgrView.FindControl<Slider>("EmbeddedAudioVolumeSlider");
            Assert.NotNull(muteButton);
            Assert.NotNull(volumeSlider);
            Assert.True(muteButton!.IsEnabled);

            Assert.NotNull(muteButton.Command);
            muteButton.Command!.Execute(muteButton.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.True(fakeMirror.IsAudioMuted);
            Assert.True(deviceMgrVm.IsEmbeddedAudioMuted);

            volumeSlider!.Value = 42;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.42f, fakeMirror.AudioVolume, 3);
            Assert.Equal(42.0, deviceMgrVm.EmbeddedAudioVolume, 1);

            await deviceMgrVm.StopEmbeddedMirrorCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            // 3. Switch theme to Light and verify Button.danger controls on FirmwareCenter & UnlockCenter
            mainVm.NavigateTo(NavigationSectionId.Settings);
            Dispatcher.UIThread.RunJobs();
            var settingsVm = Assert.IsType<SettingsViewModel>(mainVm.CurrentPage);
            settingsVm.ThemeMode = AppThemeMode.Light;
            await settingsVm.SaveSettingsCommand.ExecuteAsync(null);
            if (Avalonia.Application.Current is App app)
            {
                app.ApplyThemeVariant(AppThemeMode.Light);
            }
            Dispatcher.UIThread.RunJobs();

            mainVm.NavigateTo(NavigationSectionId.FirmwareCenter);
            Dispatcher.UIThread.RunJobs();
            var firmwareView = window.GetVisualDescendants().OfType<FirmwareCenterView>().Last();
            AssertDangerButtonsAvoidWhiteForeground(firmwareView);

            mainVm.NavigateTo(NavigationSectionId.UnlockCenter);
            Dispatcher.UIThread.RunJobs();
            var unlockView = window.GetVisualDescendants().OfType<UnlockCenterView>().Last();
            AssertDangerButtonsAvoidWhiteForeground(unlockView);
        }
        finally
        {
            if (Avalonia.Application.Current is not null)
            {
                Avalonia.Application.Current.RequestedThemeVariant = previousTheme ?? ThemeVariant.Dark;
            }
            window?.Close();
            Strings.ApplyLanguage(null);
        }
    }

    private static void AssertNavigationItemsLocalized(MainWindowViewModel mainVm, CultureInfo culture)
    {
        Assert.Equal(12, mainVm.NavigationItems.Count);
        foreach (var item in mainVm.NavigationItems)
        {
            Assert.Equal(Strings.Get($"ModuleShortTitle{item.SectionId}", culture), item.Title);
            var groupKey = item.Descriptor.Group switch
            {
                NavigationGroup.Overview => "NavGroupOverview",
                NavigationGroup.Management => "NavGroupManagement",
                NavigationGroup.Servicing => "NavGroupServicing",
                NavigationGroup.System => "NavGroupSystem",
                _ => "NavGroupModules",
            };
            Assert.Equal(Strings.Get(groupKey, culture), item.GroupHeader);
        }
    }

    private static void AssertBrandMedallionLeftToRight(Control root, bool excludeSettingsView)
    {
        var logoCanvas = root.GetVisualDescendants()
            .OfType<Canvas>()
            .Single(c =>
                Math.Abs(c.Width - 256) < 0.01
                && Math.Abs(c.Height - 256) < 0.01
                && (!excludeSettingsView || c.FindAncestorOfType<SettingsView>() is null));
        var medallion = logoCanvas.FindAncestorOfType<Border>();
        Assert.NotNull(medallion);
        Assert.Equal(FlowDirection.LeftToRight, medallion!.FlowDirection);
    }

    private static void AssertMonoControlsLeftToRight(Control viewRoot)
    {
        var monoControls = viewRoot.GetVisualDescendants()
            .OfType<Control>()
            .Where(c => c.Classes.Contains("mono"))
            .ToList();
        Assert.NotEmpty(monoControls);
        Assert.All(monoControls, c => Assert.Equal(FlowDirection.LeftToRight, c.FlowDirection));
    }

    private static async Task SwitchLanguageAsync(SettingsViewModel settingsVm, string languageCode)
    {
        settingsVm.SelectedUiLanguage = settingsVm.AvailableUiLanguages.First(l =>
            string.Equals(l.Code, languageCode, StringComparison.OrdinalIgnoreCase));
        await settingsVm.SaveSettingsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
    }

    private static void AssertRenderedButtonText(Window window, string expectedText)
    {
        Assert.Contains(
            window.GetVisualDescendants().OfType<Button>(),
            b => string.Equals(b.Content?.ToString(), expectedText, StringComparison.Ordinal));
    }

    private static void AssertRenderedTextBlock(Window window, string expectedText)
    {
        Assert.Contains(
            window.GetVisualDescendants().OfType<TextBlock>(),
            t => string.Equals(t.Text, expectedText, StringComparison.Ordinal));
    }

    private static void AssertDangerButtonsAvoidWhiteForeground(Control viewRoot)
    {
        var dangerButtons = viewRoot.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.Classes.Contains("danger"))
            .ToList();
        Assert.NotEmpty(dangerButtons);

        var checkedTextBlocks = 0;
        foreach (var button in dangerButtons)
        {
            foreach (var childText in button.GetVisualDescendants().OfType<TextBlock>())
            {
                checkedTextBlocks++;
                var isWhite = childText.Foreground is ISolidColorBrush solid && solid.Color == Colors.White;
                Assert.False(isWhite, $"Button.danger child TextBlock '{childText.Text}' unexpectedly resolved Foreground to Colors.White in Light theme.");
            }
        }

        Assert.True(checkedTextBlocks > 0, $"Expected at least one TextBlock inside Button.danger controls on {viewRoot.GetType().Name}.");
    }

    private static async Task InitializeServicesAsync(IServiceProvider sp)
    {
        await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        await sp.GetRequiredService<IToolRegistry>().DetectAsync();
        await sp.GetRequiredService<IDeviceRegistry>().RefreshAsync();
    }

    private ServiceProvider BuildDesktopProvider(Phase3TestProcessRunner runner, ICleanMirrorService? cleanMirrorOverride = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new Phase3TestPlatformService(_tempDir, _fakeBinDir));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddDroidForgeDesktop();
        if (cleanMirrorOverride is not null)
        {
            services.AddSingleton(cleanMirrorOverride);
        }

        return services.BuildServiceProvider();
    }

    [GeneratedRegex(@"\{loc:Localize\s+([A-Za-z0-9_]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex LocalizeRegex();

    [GeneratedRegex(@"\{(\d+)(?:,[^}:]+)?(?::[^}]+)?\}", RegexOptions.CultureInvariant)]
    private static partial Regex FormatPlaceholderRegex();

    private sealed class FakeCleanMirrorService : ICleanMirrorService
    {
        public bool IsActive { get; private set; }
        public string? ActiveDeviceSerial { get; private set; }
        public CleanMirrorStartOptions? LastOptions { get; private set; }
        public MirrorAudioStatus AudioStatus { get; private set; } = new(MirrorAudioState.Disabled, false, false, 1.0f, "Audio idle");
        public bool IsAudioMuted { get; private set; }
        public float AudioVolume { get; private set; } = 1.0f;

        public event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived { add { } remove { } }
        public event EventHandler<string>? SessionEnded;
        public event EventHandler<MirrorAudioStatus>? AudioStatusChanged;

        public FfmpegStatusInfo GetFfmpegStatus() => new(true, "/usr/bin/ffmpeg", "Stub FFmpeg");

        public Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(
            bool lgplLicenseAccepted,
            FfmpegReleaseDescriptor release,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Success(GetFfmpegStatus()));

        public Task<Result> StartAsync(
            string serial,
            CleanMirrorStartOptions? options = null,
            CompanionHelperProfile? profileOverride = null,
            CancellationToken cancellationToken = default)
        {
            IsActive = true;
            ActiveDeviceSerial = serial;
            LastOptions = options;
            AudioStatus = options?.IncludeAudio ?? true
                ? new MirrorAudioStatus(
                    IsAudioMuted ? MirrorAudioState.Muted : MirrorAudioState.Active,
                    true,
                    IsAudioMuted,
                    AudioVolume,
                    IsAudioMuted ? "Audio muted (Stub Sink)" : "Audio streaming (Stub Sink)")
                : new MirrorAudioStatus(
                    MirrorAudioState.Disabled,
                    false,
                    IsAudioMuted,
                    AudioVolume,
                    "Audio disabled (--no-audio)");
            AudioStatusChanged?.Invoke(this, AudioStatus);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public void SetAudioMuted(bool muted)
        {
            IsAudioMuted = muted;
            AudioStatus = AudioStatus with
            {
                IsMuted = muted,
                State = AudioStatus.IsAudioActive ? (muted ? MirrorAudioState.Muted : MirrorAudioState.Active) : AudioStatus.State,
            };
            AudioStatusChanged?.Invoke(this, AudioStatus);
        }

        public void SetAudioVolume(float volume)
        {
            AudioVolume = Math.Clamp(volume, 0.0f, 1.0f);
            AudioStatus = AudioStatus with { Volume = AudioVolume };
            AudioStatusChanged?.Invoke(this, AudioStatus);
        }

        public Task StopAsync()
        {
            IsActive = false;
            var prev = ActiveDeviceSerial;
            ActiveDeviceSerial = null;
            AudioStatus = new MirrorAudioStatus(MirrorAudioState.Disabled, false, IsAudioMuted, AudioVolume, "Audio idle");
            AudioStatusChanged?.Invoke(this, AudioStatus);
            if (prev is not null)
            {
                SessionEnded?.Invoke(this, "Stopped");
            }

            return Task.CompletedTask;
        }

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Phase3TestProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var exe = Path.GetFileNameWithoutExtension(request.FileName).ToLowerInvariant();
            var args = string.Join(' ', request.Arguments);

            if (exe == "fastboot")
            {
                return Task.FromResult(args switch
                {
                    "--version" => new ProcessResult { ExitCode = 0, StandardOutput = "fastboot version 37.0.0\n" },
                    "devices -l" => new ProcessResult { ExitCode = 0, StandardOutput = string.Empty },
                    _ => new ProcessResult { ExitCode = 1 },
                });
            }

            return args switch
            {
                "version" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Android Debug Bridge version 1.0.41\nVersion 35.0.2\n",
                }),
                "devices -l" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "List of devices attached\nONLINE112233         device usb:1-1 model:Pixel_9 transport_id:1\n",
                }),
                "-s ONLINE112233 shell getprop" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "[ro.product.model]: [Pixel 9]\n[ro.product.manufacturer]: [Google]\n[ro.build.version.release]: [15]\n[ro.build.version.sdk]: [35]\n",
                }),
                "-s ONLINE112233 shell dumpsys battery" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "  level: 91\n  scale: 100\n  status: 5\n",
                }),
                "-s ONLINE112233 shell df -k /data" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Filesystem 1K-blocks Used Available Use% Mounted on\n/dev/dm-0 64000000 20000000 44000000 32% /data\n",
                }),
                "-s ONLINE112233 shell settings get global device_name" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "Pixel 9\n",
                }),
                "-s ONLINE112233 shell cat /proc/uptime" => Task.FromResult(new ProcessResult
                {
                    ExitCode = 0,
                    StandardOutput = "3600.0 7200.0\n",
                }),
                _ => Task.FromResult(new ProcessResult { ExitCode = 1, StandardError = "unhandled" }),
            };
        }
    }

    private sealed class Phase3TestPlatformService(string dataDir, string binDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Phase 3 UI Test Host";
        public string ApplicationDataDirectory => dataDir;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");

        public string GetExecutableFileName(string baseName) =>
            System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) =>
            [new ToolSearchLocation(binDir, ToolSource.SystemPath)];

        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => ["Check cable"];
        public IReadOnlyList<string> GetKnownLimitations() => ["Polling mode"];
    }
}
