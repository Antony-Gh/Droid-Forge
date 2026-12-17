using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Desktop.Localization;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class NavigationItemViewModel : ViewModelBase
{
    private readonly Action<NavigationSectionId> _navigate;

    public NavigationItemViewModel(ModuleDescriptor descriptor, bool showGroupHeader, Action<NavigationSectionId> navigate)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        ShowGroupHeader = showGroupHeader;
        _navigate = navigate ?? throw new ArgumentNullException(nameof(navigate));
    }

    public ModuleDescriptor Descriptor { get; }

    public NavigationSectionId SectionId => Descriptor.Id;

    public string Title => Strings.GetModuleShortTitle(Descriptor.Id, Descriptor.ShortTitle);

    public string IconGlyph => Descriptor.IconKey switch
    {
        "Dashboard" => "◈",
        "Devices" => "▣",
        "Connection" => "⇄",
        "Files" => "▤",
        "Apps" => "⊞",
        "Backup" => "⛁",
        "Repair" => "✚",
        "Firmware" => "⬡",
        "Recovery" => "↺",
        "Unlock" => "⚿",
        "History" => "≡",
        "Settings" => "⚙",
        _ => "•",
    };

    public bool ShowGroupHeader { get; }

    public string GroupHeader => Descriptor.Group switch
    {
        NavigationGroup.Overview => Strings.NavGroupOverview,
        NavigationGroup.Management => Strings.NavGroupManagement,
        NavigationGroup.Servicing => Strings.NavGroupServicing,
        NavigationGroup.System => Strings.NavGroupSystem,
        _ => Strings.NavGroupModules,
    };

    public bool IsPlanned => Descriptor.Availability == ModuleAvailability.Planned;

    public string? StatusBadge => Descriptor.Availability switch
    {
        ModuleAvailability.Planned => Strings.BadgePlanned,
        ModuleAvailability.Foundation => Strings.BadgeCore,
        _ => null,
    };

    public bool HasStatusBadge => !string.IsNullOrWhiteSpace(StatusBadge);

    [ObservableProperty]
    private bool _isSelected;

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(GroupHeader));
        OnPropertyChanged(nameof(StatusBadge));
        OnPropertyChanged(nameof(HasStatusBadge));
    }

    [RelayCommand]
    private void Select() => _navigate(SectionId);
}
