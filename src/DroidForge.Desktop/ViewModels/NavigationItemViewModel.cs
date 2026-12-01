using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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

        GroupHeader = descriptor.Group switch
        {
            NavigationGroup.Overview => "WORKSPACE",
            NavigationGroup.Management => "DEVICE MANAGEMENT",
            NavigationGroup.Servicing => "SERVICING & FIRMWARE",
            NavigationGroup.System => "SYSTEM",
            _ => "MODULES",
        };
    }

    public ModuleDescriptor Descriptor { get; }

    public NavigationSectionId SectionId => Descriptor.Id;

    public string Title => Descriptor.ShortTitle;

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

    public string GroupHeader { get; }

    public bool IsPlanned => Descriptor.Availability == ModuleAvailability.Planned;

    public string? StatusBadge => Descriptor.Availability switch
    {
        ModuleAvailability.Planned => "Planned",
        ModuleAvailability.Foundation => "Core",
        _ => null,
    };

    public bool HasStatusBadge => !string.IsNullOrWhiteSpace(StatusBadge);

    [ObservableProperty]
    private bool _isSelected;

    [RelayCommand]
    private void Select() => _navigate(SectionId);
}
