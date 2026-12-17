---
phase: 3
researched_at: 2026-12-17
discovery_level: 2
---

# Phase 3 Research

## Objective
Answer the three technical and UI design questions required to plan Phase 3 (`REQ-05` & `REQ-06`):
1. How `{loc:Localize Key}` works today and the exact Avalonia `11.3.23` (`AvaloniaUseCompiledBindingsByDefault=true`) binding/markup-extension pattern to update all UI strings and Arabic RTL `FlowDirection` live when `UiLanguageCode` changes.
2. What Device Manager embedded audio controls (Phase 2 backend already wired in `DeviceManagerViewModel.cs`) and cross-view UI/UX, style, and layout consistency improvements are missing or needed across `Styles/DroidForgeStyles.axaml`, `Themes/DroidForgePalette.axaml`, `Themes/FileManagerIcons.axaml`, `ModuleCatalog.cs`, and all 12 navigation views.
3. The exact UI strings/keys across the 12 navigation views, shell header, command palette, `SettingsView`, and confirmation overlay — plus existing test assertions — so `Strings.resx` and its 4 satellite `.resx` files (`es`, `fr`, `de`, `ar`) can be expanded without breaking headless UI tests.

## Discovery Level
**Level 2** — Standard research across `src/DroidForge.Desktop`, `src/DroidForge.Modules`, `tests/DroidForge.Desktop.Tests`, and Avalonia `11.3.23` binding contracts.

---

## Key Decisions

### Decision 1: Reactive `{loc:Localize}` & Compiled-Binding Compatibility
**Question:** How does `{loc:Localize Key}` work today, and what exact Avalonia `11.3.23` pattern updates UI strings live when `UiLanguageCode` changes while remaining compatible with `<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>`?

**Current Mechanism:**
- `DroidForge.Desktop.csproj:9` enables `<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>`.
- `LocalizeExtension` (`src/DroidForge.Desktop/Localization/LocalizeExtension.cs:9-22`) is a `MarkupExtension` whose `ProvideValue(IServiceProvider)` returns `Strings.Get(Key)` as a plain `string` once at XAML instantiation time.
- `Strings` (`src/DroidForge.Desktop/Localization/Strings.cs:10-73`) is a static class wrapping `ResourceManager` (`DroidForge.Desktop.Resources.Strings`) with `CultureInfo? Culture { get; set; }` and `ApplyLanguage(string? languageCode)` (`Strings.cs:50-66`), but it exposes **no** `INotifyPropertyChanged`, **no** `LanguageChanged` event, and **no** `FlowDirection` state.
- `SettingsViewModel.SaveSettingsAsync` (`src/DroidForge.Desktop/ViewModels/SettingsViewModel.cs:278`) calls `Strings.ApplyLanguage(_settingsService.Current.UiLanguageCode)`, which does not notify open views (`SettingsView.axaml:93` explicitly notes `"applied to newly opened views"`).
- `App.axaml.cs:46-58, 124` constructs `MainWindow` and `MainWindowViewModel` (and all 12 singleton page ViewModels) in `OnFrameworkInitializationCompleted()` **before** `InitializeRuntimeAsync` calls `Strings.ApplyLanguage(settingsService.Current.UiLanguageCode)` at line 124. Consequently, even on cold launch with a saved non-English language, `MainWindow.axaml` `{loc:Localize ...}` expressions evaluate with `Culture == null`.

**Options Considered:**
1. **Singleton `LocalizationService.Instance` (`INotifyPropertyChanged` + `string this[string key]`) with `Avalonia.Data.Binding`:**
   - `LocalizationService.Instance` exposes `public string this[string key] => Strings.Get(key);`, `public FlowDirection CurrentFlowDirection`, `public event EventHandler? LanguageChanged`, and raises `PropertyChanged` for `"Item"` and `"Item[]"` (plus `nameof(CurrentFlowDirection)`) inside `ApplyLanguage(...)`.
   - `LocalizeExtension.ProvideValue(IServiceProvider)` returns `new Avalonia.Data.Binding($"[{Key}]", BindingMode.OneWay) { Source = LocalizationService.Instance }`.
   - *Pros:* Standard Avalonia pattern; compatible with `AvaloniaUseCompiledBindingsByDefault=true` because `ProvideValue` returns an `IBinding` at runtime (XamlX does not treat custom `MarkupExtension` outputs as `{Binding}` compiled directives).
   - *Cons:* Uses reflection at runtime to resolve the indexer `Item[Key]` (would require `[DynamicDependency]`/`TrimmerRootDescriptor` if `PublishTrimmed`/`PublishAot` were ever enabled; currently neither is enabled in `DroidForge.Desktop.csproj:1-34`).
2. **Zero-Reflection `IBinding` + `InstancedBinding.OneWay(IObservable<object?>)` (or `LocalizedTextObservable : IObservable<object?>`):**
   - `LocalizeExtension` implements `IBinding` directly (or returns a tiny `LocalizedStringBinding(string key) : IBinding` whose `Initiate(AvaloniaObject target, AvaloniaProperty targetProperty, object? anchor, bool enableDataValidation)` returns `InstancedBinding.OneWay(new LocalizedStringObservable(key), BindingPriority.LocalValue)` — confirmed present in Avalonia `11.3.23` `Avalonia.Base.xml:18842,18928,18984`).
   - *Pros:* Zero reflection, 100% NativeAOT / trimming safe (matches `LocalizeExtension.cs:7` docstring), works identically for every `AvaloniaProperty` (`TextBlock.Text`, `Button.Content`, `CheckBox.Content`, `TextBox.Watermark`, `ToolTip.Tip`, `AutomationProperties.Name`, `MenuItem.Header`, `ToggleSwitch.OnContent`/`OffContent`), and handles `Strings.Culture` synchronization cleanly via `LocalizationService.LanguageChanged`.
   - *Cons:* ~35 lines of custom `IBinding`/`IObservable<object?>` boilerplate instead of 3 lines with `Avalonia.Data.Binding`.

**Decision:** Prefer **Option 2 (`LocalizedStringBinding : IBinding` returning `InstancedBinding.OneWay(...)` subscribed to `LocalizationService.Instance` / `Strings.LanguageChanged`)**, or **Option 1 (`Avalonia.Data.Binding($"[{Key}]") { Source = LocalizationService.Instance }`)** if simplicity is prioritized. Both work cleanly under `<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>` and update every live control instantaneously when `ApplyLanguage(...)` runs. Pair with `LocalizationService` / `IWorkspaceContext` exposing `UiLanguageCode`, `CurrentFlowDirection`, and `LanguageChanged` so C#-constructed strings in `MainWindowViewModel`, `NavigationItemViewModel`, `SettingsViewModel`, and `DeviceManagerViewModel` also refresh immediately (and on startup in `App.axaml.cs:124`).
**Confidence:** High (verified `IBinding.Initiate` and `InstancedBinding.OneWay` in installed `Avalonia 11.3.23` XML docs, and verified `AvaloniaUseCompiledBindingsByDefault=true` in `DroidForge.Desktop.csproj:9`).

**Test Impact Warning:**
`tests/DroidForge.Desktop.Tests/Phase9DesktopViewModelTests.cs:567-568` currently asserts:
```csharp
var ext = new DroidForge.Desktop.Localization.LocalizeExtension("ModeAdvanced");
Assert.Equal("Advanced Mode", ext.ProvideValue(new DummyServiceProvider()));
```
Changing `LocalizeExtension.ProvideValue` to return an `IBinding` instead of a `string` will break line 568 unless that test is updated alongside `LocalizeExtension` (e.g., asserting `ProvideValue` returns an `IBinding` and verifying live text resolution via `LocalizationService.Instance["ModeAdvanced"]` or applying the binding to a headless `TextBlock`).

---

### Decision 2: Arabic (`ar`) RTL `FlowDirection` Strategy
**Question:** How should Arabic RTL `FlowDirection` work across `MainWindow` and technical/mirror/QR controls?

**Decision:**
- Add `FlowDirection WorkspaceFlowDirection` (compiled-bindable property on `MainWindowViewModel`, backed by `IWorkspaceContext` / `LocalizationService`) returning `FlowDirection.RightToLeft` when the effective UI culture's `TextInfo.IsRightToLeft` is `true` (specifically `ar` / `ar-*`), and `FlowDirection.LeftToRight` otherwise.
- Bind `FlowDirection="{Binding WorkspaceFlowDirection}"` on `<Window>` in `src/DroidForge.Desktop/Views/MainWindow.axaml:1-16`. Because `Avalonia.Visual.FlowDirection` (`Avalonia.Base.xml:37763`) is an inherited property, RTL propagates automatically to the sidebar, header, status bar, modal confirmation overlay, command palette, and all 12 navigation views.
- Pin `FlowDirection="LeftToRight"` explicitly on controls where horizontal mirroring or bidi reordering would corrupt coordinates or technical strings:
  1. `DeviceManagerView.axaml:334-348` (`EmbeddedMirrorViewportFocusHost` and `EmbeddedMirrorImage`) — touch coordinate mapping (`PointerPressed`/`PointerMoved`) and Android screen orientation must never mirror in RTL.
  2. `ConnectionCenterView.axaml:104-116` (QR pairing `Canvas`) and brand logo `Canvas`es (`MainWindow.axaml:78-95`, `SettingsView.axaml:240-251`).
  3. Monospace technical identifiers/paths/commands (`TextBlock.mono`, `SelectableTextBlock.mono` in `Styles/DroidForgeStyles.axaml:52-61`, plus monospace `TextBox` path bars like `FileManagerView.axaml` address bar and `ConnectionCenterView.axaml:137,157,193` `IP:Port` inputs) so POSIX paths (`/storage/emulated/0`), `IP:port` endpoints, SHA-256 hex digests, and `adb`/`fastboot` commands never reorder under RTL.
  4. Replace the sidebar's hardcoded right border `BorderThickness="0,0,1,0"` (`MainWindow.axaml:67`) with a `FlowDirection`-aware separator (or a `1px` `Border` column between sidebar and workspace in `MainWindow.axaml:59`) so the divider always sits on the inner edge in both LTR and RTL.
**Confidence:** High.

---

### Decision 3: Device Manager Embedded Audio Controls (`REQ-05`)
**Question:** What Phase 2 audio properties/commands exist in `DeviceManagerViewModel.cs` and what is missing in `DeviceManagerView.axaml`?

**Findings (`DeviceManagerViewModel.cs` vs `DeviceManagerView.axaml`):**
- `DeviceManagerViewModel.cs` already implements and unit-tests (`tests/DroidForge.Desktop.Tests/DeviceManagerAudioTests.cs:73-158`) the full embedded clean-room audio surface:
  - `IsEmbeddedAudioActive` (`bool`, line 148)
  - `IsEmbeddedAudioMuted` (`bool`, line 151; partial `OnIsEmbeddedAudioMutedChanged` calls `_cleanMirrorService?.SetAudioMuted(value)` at lines 357-363 unless `_syncingAudioStatusFromService`)
  - `EmbeddedAudioVolume` (`double`, 0..100 default `100.0`, line 154; partial `OnEmbeddedAudioVolumeChanged` scales to `[0.0f, 1.0f]` via `_cleanMirrorService?.SetAudioVolume(...)` at lines 365-371)
  - `EmbeddedAudioStatusText` (`string`, line 157: `"Audio: Idle"`, `"Audio: Ready (Android 10+ opt-in)"`, `"Audio: Disabled (--no-audio)"`, or live `MirrorAudioStatus.Description` at lines 1480, 1693-1695, 1843-1850)
  - `ToggleEmbeddedAudioMuteCommand` (`CanExecute = nameof(CanStopEmbeddedMirror)`, lines 1275-1276)
  - `StartEmbeddedMirrorAsync` passes `IncludeAudio: !ScrcpyDisableAudio` (`DeviceManagerViewModel.cs:1237`) and pushes preset `IsEmbeddedAudioMuted` / `EmbeddedAudioVolume` before `StartAsync` (lines 1239-1240).
- `DeviceManagerView.axaml:277-353` (**Embedded Clean-Room Mirroring**) currently has **zero** UI controls bound to any of these 5 audio members!

**Decision:** Add a dedicated Embedded Audio control strip inside `DeviceManagerView.axaml:278-352`:
1. **Pre-start & live audio status:** Display `EmbeddedAudioStatusText` with an active status badge (`IsEmbeddedAudioActive`) in the Embedded Mirroring header or toolbar, plus an explicit opt-in/opt-out checkbox or clear link to the shared audio toggle (keeping `CheckBox` `"Mute Audio (--no-audio)"` at `DeviceManagerView.axaml:253-259` intact because `HeadlessDesktopUiTests.cs:350-351` asserts that exact label!). Optionally add a bound `CheckBox` (`IsChecked="{Binding !ScrcpyDisableAudio}"` or `EmbeddedMirrorIncludeAudio` wrapper property synced with `ScrcpyDisableAudio`) or status pill in the embedded card so users see Android 10+ opt-in audio readiness right next to `Codec` / `Mbps`.
2. **Active session audio toolbar (`IsEmbeddedMirrorActive`, `DeviceManagerView.axaml:319-333`):**
   - Mute / Unmute toggle button bound to `ToggleEmbeddedAudioMuteCommand` (with `Classes.primary="{Binding IsEmbeddedAudioMuted}"` or dynamic icon/label `Mute` / `Unmute`).
   - Volume `Slider` (`Minimum="0"`, `Maximum="100"`, `Width="110"`, `Value="{Binding EmbeddedAudioVolume, Mode=TwoWay}"`) with percentage readout (`EmbeddedAudioVolume, StringFormat='{}{0:0}%'`).
   - Live audio status pill bound to `EmbeddedAudioStatusText` (`IsEmbeddedAudioActive` accent styling).
3. Add vector `StreamGeometry` icons (`IconVolumeHigh`, `IconVolumeMuted`) to `Themes/FileManagerIcons.axaml`.
**Confidence:** High.

---

## Findings

### 1. Style, Theme & Visual Consistency Audit (`DroidForgeStyles.axaml`, `DroidForgePalette.axaml`, 12 Views)
1. **Missing style definitions used in Views:**
   - `Classes="chip"` is used at `ConnectionCenterView.axaml:184, 293`, but **no** `Border.chip` selector exists in `Styles/DroidForgeStyles.axaml:1-671` (renders as an unstyled `Border`; should either define `Border.chip` in `DroidForgeStyles.axaml` or unify on `Classes="badge"`).
   - `Classes="caption"` is used 10 times (`DeviceManagerView.axaml:275, 505`, `ConnectionCenterView.axaml:185, 190, 211, 291, 294, 320`, `SettingsView.axaml:186, 213`), yet **no** `TextBlock.caption` style exists in `DroidForgeStyles.axaml` (renders at default `13px` `TextPrimaryBrush` instead of subtle `11px` `TextMutedBrush`).
2. **Button CSS cascade bug in `DroidForgeStyles.axaml:184-239`:**
   - `Button.primary` is defined at lines `184-210`, followed by `Button.secondary` at lines `212-239`. Both have single-class selector specificity.
   - Controls using `Classes="secondary" Classes.primary="{Binding ...}"` (`AppManagerView.axaml:17,20,23,26,29,32`, `RepairCenterView.axaml:140,152-162`) rely on `.primary` overriding `.secondary` when the boolean is `true`, which fails or is fragile because `Button.secondary` appears *after* `Button.primary`. Adding `Button.secondary.primary` (or `Button.pill-active`) after `Button.secondary` fixes active state styling on all scope/logcat filter pills.
3. **Hardcoded `#FFFFFF` inside `Button.danger` breaks Light theme contrast:**
   - `FirmwareCenterView.axaml:88-92` (`Flash (Fastboot)`) and `UnlockCenterView.axaml:75-79` (`Run Official 'fastboot flashing unlock'`) put `<TextBlock Foreground="#FFFFFF" ... />` inside `Button.danger`.
   - `Button.danger` idle background is `ErrorTintBrush` (`#1FDC2626` in Light theme at `DroidForgePalette.axaml:63`, `#24F87171` in Dark theme at line 38). White text on light translucent pink (`#FFFFFF` over `#FFFFFF` card) is illegible in Light theme. Removing hardcoded `Foreground="#FFFFFF"` from `Button.danger` children lets `Button.danger`'s `Foreground="{DynamicResource ErrorBrush}"` (and `:pointerover` `#FFFFFF`) work in both Dark and Light themes.
   - Similarly, 14 `Button.primary` instances wrap `<TextBlock Foreground="#FFFFFF" />` redundantly (`DroidForgeStyles.axaml:186` already sets `Foreground="#FFFFFF"` on `Button.primary`).
4. **Hardcoded dark hex colors in views:**
   - `DeviceManagerView.axaml:314` uses `Background="#05080F"` with no `BorderBrush` on the embedded mirror frame.
   - `MainWindow.axaml:82-83` and `SettingsView.axaml:241` use `Background="#0E1624" BorderBrush="#23344E"` for the brand icon badge (intentional dark brand medallion, acceptable if consistent, or tokenize as `BrandMedallionBgBrush`).
   - `FileManagerView.axaml:813-917` empty-state SVG illustrations use hardcoded dark colors (`#1B273A`, `#101826`, `#1D2E47`) that contrast starkly against Light theme cards.
5. **Responsive / Minimum-Viewport Layout Refinements (`MainWindow.axaml:13-14`: `MinWidth="920"`, `MinHeight="600"`):**
   - With `SidebarWidth="256"` (`MainWindowViewModel.cs:122`), only ~`634px` workspace width remains at `920px` window width.
   - Fixed pixel columns clip or starve sibling columns at `920px`:
     - `DeviceManagerView.axaml:8`: `ColumnDefinitions="340,*"` (leaves `< 280px` for 3-column `UniformGrid` at line 89 and `ColumnDefinitions="*,260"` at line 570).
     - `FirmwareCenterView.axaml:22`: `ColumnDefinitions="430,*"` + non-wrapping 4-button `StackPanel` at line 83.
     - `RecoveryCenterView.axaml:27`: `ColumnDefinitions="*,440"` (starves left OTA column).
     - `RepairCenterView.axaml:35`: `ColumnDefinitions="460,*"` + non-wrapping 5-button `StackPanel` at line 17.
     - `UnlockCenterView.axaml:28`: `ColumnDefinitions="460,*"` + non-wrapping long `CheckBox.Content` at line 74.
     - `BackupRestoreView.axaml:54`: `ColumnDefinitions="420,*"` + non-wrapping long `CheckBox.Content` at line 193.
     - `AppManagerView.axaml:14-43`: 7 scope filter buttons in a single horizontal `StackPanel` (`ColumnDefinitions="Auto,*,Auto"`), overflowing at `920px`; converting to `WrapPanel` or 2-row responsive toolbar prevents clipping.
     - `SettingsView.axaml:8`: `HorizontalAlignment="Left"` with `MaxWidth="920"`; fixed `ColumnDefinitions="260,160,*"` (lines 54,62,78,87,103,111) squeezes hint text.
6. **Consistent Card/Feedback/Icon Polish across 12 Views:**
   - Outer view margins differ (`Margin="0,0,4,16"` in `ScrollViewer` views vs `Margin="0,0,2,4"` in fixed-Grid views).
   - 5 views (`BackupRestoreView`, `RepairCenterView`, `FirmwareCenterView`, `RecoveryCenterView`, `UnlockCenterView`) use an ad-hoc `Border Grid.Row="1" Classes="card" BorderBrush="{DynamicResource PrimaryBlueBrush}"` for `FeedbackMessage` instead of `Classes="banner-info"` (`DroidForgeStyles.axaml:136`).
   - `NavigationItemViewModel.cs:33-48` uses Unicode symbol glyphs (`◈ ▣ ⇄ ▤ ⊞ ⛁ ✚ ⬡ ↺ ⚿ ≡ ⚙`) that vary across OS fonts; adding clean `StreamGeometry` vector icons in `FileManagerIcons.axaml` (while keeping `IconGlyph` property for any existing bindings/tests) enables crisp uniform `PathIcon` rendering in the sidebar.

---

### 2. Complete UI String / Resource Key Inventory (`REQ-06`)

**Currently in `Resources/Strings.resx` (16 keys) & `Strings.cs` (16 properties) + 4 satellites (`es`, `fr`, `de`, `ar`):**
`AppTitle`, `AppTagline`, `ModeNormal`, `ModeAdvanced`, `ActionSave`, `ActionCancel`, `ActionClear`, `ActionResetDefaults`, `SettingsPlatformToolsTitle`, `SettingsPreferencesTitle`, `SettingsAppearanceTheme`, `SettingsAppearanceThemeHint`, `SettingsDataRetentionTitle`, `SettingsCompanionTitle`, `SettingsStorageTitle`, `SettingsAboutTitle`.

**Literal UI strings extracted across Views & Shell C# ViewModels:**

| Area / File | Literal Count (Unique) | Key Categories to Add to `Strings.*.resx` |
|---|---|---|
| `MainWindow.axaml` + `MainWindowViewModel.cs` | 18 XAML + ~25 C# | Shell header (`Target:`, `Scan Devices`, `Dismiss`, `Ctrl+K`, `INTERFACE MODE`, sidebar collapse/expand tooltips), status bar (`ADB`, `connected`, `authorized`, `Idle`, `Running:`, `Last op:`), Command Palette (`Watermark`, `Esc`, `↑↓ select • Enter execute • Esc close`, categories `Navigate`/`Actions`/`Wireless`/`Device`/`Diagnostics`/`Applications`, ~11 palette titles/subtitles) |
| `ConfirmationOverlay` (`MainWindow.axaml:298-356` + `ModalConfirmationService.cs:25`) | 4 XAML + 1 C# | `Target Device`, `Warning: This operation may modify or erase user data on the target device.`, `Cancel`, `Risk: {0}` |
| `ModuleCatalog` (`src/DroidForge.Modules/*/*Module.cs`) + `NavigationItemViewModel.cs` | 12 modules × 3 strings + 4 group headers + 2 badges | `NavGroupOverview`/`Management`/`Servicing`/`System`, `BadgePlanned`/`BadgeCore`, plus `Title`/`ShortTitle`/`Subtitle` for all 12 modules (`Dashboard`, `DeviceManager`, `ConnectionCenter`, `FileManager`, `AppManager`, `BackupRestore`, `RepairCenter`, `FirmwareCenter`, `RecoveryCenter`, `UnlockCenter`, `LogsAndHistory`, `Settings`) |
| `SettingsView.axaml` + `SettingsViewModel.cs` | 55 XAML + ~12 C# | Platform tools override headers/watermarks, auto-refresh/timeout/mask/advanced/language labels & hints, retention policy, `Save & Apply Settings`, `Reset Form to Defaults`, Companion profile section, FFmpeg LGPL-2.1 section, storage labels, About MIT line, `"System Default"` language option |
| `DashboardView.axaml` | 53 XAML | Banners (`ADB Enumeration Error`, `Device Attention Required`, `Re-detect Tools`, `Configure in Settings`), 4 KPI titles/hints, ADB/Fastboot engine strips, device cards (`Selected`, `Model`, `Android`, `Serial`, `Transport`, `Mode`, `Battery`), Selected Device Context + Quick Actions (`Inspect Device`, `Connection Diagnostics`, `Reboot Device`), Recent Operations, Advanced Telemetry |
| `DeviceManagerView.axaml` | 97 XAML | Detected Devices / Scan / empty state, `Copy Device Info`, 17 hardware/build/battery/storage labels, Mirroring/Screenshot/Bugreport buttons + scrcpy options + Clean-Room Embedded Mirroring + **new Audio controls** (`Mute`, `Unmute`, `Volume`, audio status), Developer Quick Toggles (8 buttons), Authorized Power & Mode Transitions (4 reboot buttons), Profiles/Fleet/Undo Journal, ADB Port Forwarding (Advanced), Property Inspector |
| `ConnectionCenterView.axaml` | 57 XAML | ADB & Fastboot Engine cards, Wireless Debugging & QR Pairing panel, 1. Pair New Device, 2. Connect/Disconnect, 3. Legacy `adb tcpip` Bridge, Discovered mDNS, Active Wireless, Quirk Hints, Optional Companion Helper, Live Diagnostics, USB Troubleshooting & Platform Limitations, Evaluated Search Directories |
| `FileManagerView.axaml` | 114 XAML | Toolbar buttons/tooltips (`Upload...`, `New Folder`, `New File`, `Paste`, `Rename`, `Select`, `Conflict:`, `Cut`, `Copy`, `Select All`, `Done`), Storage Roots rail, Column headers (`NAME`, `TYPE`, `SIZE`, `MODIFIED`), Empty/No-Match/Restricted states, 13 Context Menu items, Properties drawer (`PROPERTIES`, `POSIX PERMISSIONS`, `ANDROID PATH`, `DIRECTORY SUMMARY`, `Copy Remote Path`), Drag-drop prompt (`Copy Here`, `Move Here`, `Cancel`) |
| `AppManagerView.axaml` | 92 XAML | Scope filters (`User`, `System`, `Disabled`, `Archived`, `All`, `Catalog`, `Select Safe`), Search watermark, `Install APK / Bundle...`, 6 install flags (`Bypass low targetSdk block (Android 14+)`), `Restore System App`, Selection bar, Table headers (`APPLICATION`, `INSTALLER`, `TYPE`, `STATE`), Status badges, Package Inspector labels & actions (`Open App`, `Export APK`, `Force Stop`, `Clear Data`), Permissions/App Ops headers, APK Install Modal (`PAYLOAD SIZE`, `NATIVE ABIS`, `SIGNING CERTIFICATE`, `INCLUDED APK COMPONENTS`, `REQUESTED PERMISSIONS`, `Install Now`) |
| `BackupRestoreView.axaml` | 21 XAML | Disclosure banner, `Export USB PIM...`, `Import Archive...`, `Create Selective Backup`, `Start SHA-256 Verified Backup`, `Backup Archives`, `Archive Inspector & Selective Restore`, `Verify Integrity`, `Preview Restore`, `Select New Only`, `Select All`, overwrite checkbox, `Restore Selected Files` |
| `RepairCenterView.axaml` | 31 XAML | Policy banner, `Run Health Check`, `Memory Info`, `Screenshot...`, `Bugreport...`, `Export Report...`, `Device Health Report`, `RAM & Top Processes`, `Documented Maintenance Workflows`, `Run`, `Authorized Logcat & Crash Buffer`, `Snapshot`, `Clear`, `Copy`, buffers (`Crash`, `Main`, `System`, `All`), levels (`V+`..`E+`), `Privacy Redaction`, filter watermark |
| `FirmwareCenterView.axaml` | 23 XAML | Policy banner, `Import Local Firmware`, 6 watermarks + `Browse...`, `Import & Verify SHA-256`, `Local Firmware Library`, `11-Point Pre-Flash Compatibility & Audit`, `Verify & Inspect`, `Run 11-Point Check`, `Flash (Fastboot)`, `Audit Trail` |
| `RecoveryCenterView.axaml` | 15 XAML | Banner, `Reboot Recovery`, `Reboot Sideload`, `Authorized OTA Package Verification & ADB Sideload`, `Browse...`, `Validate OTA Archive`, `Start ADB Sideload`, `Recovery Log Inspector (/tmp/recovery.log)`, `Read Recovery Log`, `OEM Recovery Entry Guides` |
| `UnlockCenterView.axaml` | 10 XAML | Warning banner, `Inspect Bootloader State`, `Bootloader Lock & OEM Status`, `BOOTLOADER LOCK`, `OEM UNLOCK ABILITY`, `Mandatory Prerequisites`, `Audited Official Fastboot Unlock (Advanced Mode)`, erasure checkbox, `Run Official 'fastboot flashing unlock'`, `Official Manufacturer Bootloader Unlock Guidance` |
| `LogsHistoryView.axaml` | 12 XAML | `Operation Audit Trail & Diagnostic Logs`, `Export Log Bundle (.zip)`, `Clear Completed History`, `Recorded Operations`, `Selected Operation Audit Log`, `Device Session History`, `Refresh`, `Live Application Log Buffer`, `Clear Buffer` |
| `TransferQueueView.axaml` | 10 XAML | `TRANSFER QUEUE`, `Selected device only`, `Start Queued`, `Clear Finished`, `Dismiss`, `Cancel`, `Retry` |

**Total Estimated Keys:** ~380–420 clean semantic keys (reusing shared actions like `ActionCancel`, `ActionClear`, `ActionRefresh`, `ActionBrowse`, `ActionDismiss`, `ActionCopy`, `ActionRemove`, `ActionClose`).

### 3. Existing Tests That Assert Exact English UI Strings (Must Remain Passing!)
Do **not** alter the English (`Strings.resx`) phrasing of these test-asserted strings:
- `tests/DroidForge.Desktop.Tests/HeadlessDesktopUiTests.cs:175`: `mainVm.ModeLabel == "Advanced Mode"`
- `HeadlessDesktopUiTests.cs:344`: Button `"Inspect Companion"` (`ConnectionCenterView.axaml:302`)
- `HeadlessDesktopUiTests.cs:346`: Button `"Enable TCP/IP Mode..."` (`ConnectionCenterView.axaml:199`)
- `HeadlessDesktopUiTests.cs:351`: CheckBox `"Mute Audio (--no-audio)"` (`DeviceManagerView.axaml:254`)
- `HeadlessDesktopUiTests.cs:353`: CheckBox `"Virtual Display (--new-display)"` (`DeviceManagerView.axaml:261`)
- `HeadlessDesktopUiTests.cs:355`: Button `"Save Preset"` (`DeviceManagerView.axaml:497`)
- `HeadlessDesktopUiTests.cs:360`: CheckBox `"Bypass low targetSdk block (Android 14+)"` (`AppManagerView.axaml:106`)
- `HeadlessDesktopUiTests.cs:365`: TextBlock `"Android Platform Tools"` (`SettingsView.axaml:17` -> `SettingsPlatformToolsTitle`)
- `tests/DroidForge.Desktop.Tests/OptionCManagementUiTests.cs:154-157, 166-169`: Satellite `.resx` values for `"ModeAdvanced"` (`"Modo Avanzado"`, `"Mode Avancé"`, `"Erweiterter Modus"`, `"الوضع المتقدم"`) and `Strings.Culture?.Name == "es"` after `SettingsViewModel.SaveSettingsCommand`.
- `tests/DroidForge.Desktop.Tests/Phase9DesktopViewModelTests.cs:544-569`: All 16 existing `Strings.*` properties + `LocalizeExtension("ModeAdvanced").ProvideValue(...)` (note: line 568 expects `"Advanced Mode"` as string — update this assertion or test helper when converting `LocalizeExtension` to return `IBinding`).
- `tests/DroidForge.Desktop.Tests/DeviceManagerAudioTests.cs:95,108,141,153,157`: `EmbeddedAudioStatusText` strings (`"Audio: Ready (Android 10+ opt-in)"`, `"Audio: Disabled (--no-audio)"`).

---

## Patterns to Follow
- **Compiled Bindings Everywhere in Views:** Keep `x:DataType` on every `UserControl` and `DataTemplate`; bind `Window.FlowDirection` to a typed property on `MainWindowViewModel` (`WorkspaceFlowDirection`) so `AvaloniaUseCompiledBindingsByDefault=true` compiles it statically.
- **Culture-Aware Reactive `IBinding` in `LocalizeExtension`:** Return `IBinding` from `LocalizeExtension.ProvideValue` backed by a `LocalizationService` / `Strings.LanguageChanged` notification so `{loc:Localize Key}` works identically across `Text`, `Content`, `Watermark`, `ToolTip.Tip`, `Header`, `OnContent`, `OffContent`, and `AutomationProperties.Name`.
- **Single-Source ResX Parity:** Keep the exact same set of `<data name="...">` keys in `Strings.resx`, `Strings.es.resx`, `Strings.fr.resx`, `Strings.de.resx`, and `Strings.ar.resx` (and verify 100% key parity via an automated test in Phase 3/4).
- **Theme-Tokenized Controls:** Always bind foreground/background/border to `{DynamicResource ...Brush}` tokens from `Themes/DroidForgePalette.axaml` instead of raw hex colors, and never override `Button.danger` inner `TextBlock.Foreground` with `#FFFFFF`.

## Anti-Patterns to Avoid
- **One-shot `ProvideValue` string returns:** Returning `string` from `LocalizeExtension.ProvideValue` prevents live language switching without restarting or recreating the window.
- **Initializing language after `MainWindow` creation without notifying:** `App.axaml.cs:124` applies `UiLanguageCode` after `MainWindow` is constructed; without reactive bindings + `LanguageChanged` re-synchronization, cold-start language overrides are missed.
- **Mirroring Android device screens or POSIX paths in RTL:** Applying `FlowDirection.RightToLeft` to `EmbeddedMirrorViewportFocusHost`, QR `Canvas`, or `.mono` paths/IPs breaks touch input coordinates and bidi path readability.
- **Undefined XAML style classes or cascade shadowing:** Leaving `Classes="chip"` / `Classes="caption"` undefined or defining `Button.secondary` after `Button.primary` without a `.secondary.primary` selector silently drops visual styling.

## Dependencies Identified
| Package | Version | Purpose |
|---------|---------|---------|
| `Avalonia` / `Avalonia.Desktop` / `Avalonia.Themes.Fluent` | `11.3.23` | `IBinding`, `InstancedBinding.OneWay`, `FlowDirection`, `Slider`, `PathIcon` (`Directory.Packages.props:4,9-12`) |
| `CommunityToolkit.Mvvm` | `8.4.2` | `[ObservableProperty]`, `[RelayCommand]` (`Directory.Packages.props:14`) |
| `Avalonia.Headless.XUnit` | `11.3.23` | Headless UI tests verifying live localization, RTL `FlowDirection`, and audio controls (`Directory.Packages.props:13`) |

## Risks
- **Test Breakage on `LocalizeExtension.ProvideValue` Return Type:** `Phase9DesktopViewModelTests.cs:568` expects `string` from `ProvideValue`. *Mitigation:* Update that test in the same plan as `LocalizeExtension` to verify the returned `IBinding` and resolved value via `LocalizationService`/`Strings.Get` + headless `TextBlock`.
- **ResX Key Typos or Missing Satellite Keys:** With ~400 keys across 5 `.resx` files, silent fallback to English or raw key names can slip in. *Mitigation:* Add a unit test asserting every `{loc:Localize Key}` used in `.axaml` exists in `Strings.resx` and all 4 satellite `.resx` files (`es`, `fr`, `de`, `ar`) have identical non-empty key sets.
- **RTL Layout Regressions on Narrow (`920×600`) Windows:** Asymmetric margins, fixed column widths, and non-wrapping toolbars can clip translated strings (especially German, which is ~20–30% longer than English). *Mitigation:* Replace rigid horizontal `StackPanel` button strips with `WrapPanel`, soften fixed column widths (`*` / `MinWidth` / `MaxWidth` or `GridSplitter`/proportional columns), and test `ar` + `de` in headless `MainWindow` tests.

## Recommendations for Planning
1. **Plan 3.1 — Reactive Localization Core & RTL `FlowDirection` Infrastructure (`REQ-06`):**
   - Introduce `LocalizationService` (singleton `INotifyPropertyChanged` + `LanguageChanged` event + `CurrentFlowDirection`) integrated with `Strings.cs`, `IWorkspaceContext` (`UiLanguageCode`, `FlowDirection`), `App.axaml.cs` (apply saved language & `LanguageChanged` cleanly), and convert `LocalizeExtension` to return a reactive `IBinding` (`InstancedBinding.OneWay` / `Binding`).
   - Bind `FlowDirection="{Binding WorkspaceFlowDirection}"` on `MainWindow.axaml` and pin `FlowDirection="LeftToRight"` on mirror viewport, QR/brand canvases, and `.mono` technical fields.
   - Update `MainWindowViewModel`, `NavigationItemViewModel`, `ModuleCatalog` lookup/display, and `SettingsViewModel` so C#-cached titles/labels/command-palette items refresh live on `LanguageChanged`. Update `Phase9DesktopViewModelTests.cs:568`.
2. **Plan 3.2 — Device Manager Audio Controls & Cross-View UI/UX Polish (`REQ-05`):**
   - Wire `DeviceManagerView.axaml` clean-room mirroring panel to `IsEmbeddedAudioActive`, `IsEmbeddedAudioMuted`, `EmbeddedAudioVolume`, `EmbeddedAudioStatusText`, and `ToggleEmbeddedAudioMuteCommand` (plus `IconVolumeHigh`/`IconVolumeMuted` in `FileManagerIcons.axaml`).
   - Fix `DroidForgeStyles.axaml` (`Button.secondary.primary` specificity, define `Border.chip` and `TextBlock.caption`, fix `Button.danger` Light-theme text contrast by removing `#FFFFFF` overrides, replace hardcoded `#05080F`/empty-state dark hexes with theme tokens, add sidebar `PathIcon` vector geometries, and make narrow `920px` toolbars/columns responsive).
3. **Plan 3.3 — Full `.resx` Expansion & View Localization Sweep (`REQ-06`):**
   - Expand `Strings.resx` and `Strings.{es,fr,de,ar}.resx` with all ~400 keys covering Shell, Confirmation Overlay, Command Palette, `ModuleCatalog`, `SettingsView`, and all remaining 11 navigation views + `TransferQueueView`.
   - Replace literal XAML strings with `{loc:Localize ...}` (preserving exact English wording for all headless test assertions in `HeadlessDesktopUiTests.cs`).
   - Add ResX key-parity + XAML key-coverage validation tests and headless `ar` RTL + live language switch tests (coordinating with `REQ-07`).

---
*Last updated: 2026-12-17*
