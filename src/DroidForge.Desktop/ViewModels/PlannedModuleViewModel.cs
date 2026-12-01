using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

/// <summary>
/// Honest, informative workspace view for modules scheduled for Phases 2–6.
/// Never displays fake buttons or simulated functionality.
/// </summary>
public sealed partial class PlannedModuleViewModel : ViewModelBase, IDisposable
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;

    [ObservableProperty]
    private string _selectedDeviceReadiness = string.Empty;

    public PlannedModuleViewModel(
        ModuleDescriptor descriptor,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _deviceRegistry.StateChanged += OnStateChanged;
        _workspace.PrivacyChanged += OnStateChanged;
        UpdateReadiness();
    }

    public ModuleDescriptor Descriptor { get; }

    public string Title => Descriptor.Title;

    public string Subtitle => Descriptor.Subtitle;

    public string RoadmapPhase => Descriptor.RoadmapPhase;

    public IReadOnlyList<string> ActiveCapabilities => Descriptor.ActiveCapabilities;

    public bool HasActiveCapabilities => Descriptor.ActiveCapabilities.Count > 0;

    public IReadOnlyList<string> PlannedCapabilities => Descriptor.PlannedCapabilities;

    public IReadOnlyList<string> SafetyAndPlatformNotes => Descriptor.SafetyAndPlatformNotes;

    public bool HasSafetyNotes => Descriptor.SafetyAndPlatformNotes.Count > 0;

    [RelayCommand]
    private void OpenDashboard() => _workspace.NavigateTo(NavigationSectionId.Dashboard);

    [RelayCommand]
    private void OpenDeviceManager() => _workspace.NavigateTo(NavigationSectionId.DeviceManager);

    [RelayCommand]
    private void OpenConnectionCenter() => _workspace.NavigateTo(NavigationSectionId.ConnectionCenter);

    public void Dispose()
    {
        _deviceRegistry.StateChanged -= OnStateChanged;
        _workspace.PrivacyChanged -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) =>
        _dispatcher.Post(UpdateReadiness);

    private void UpdateReadiness()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (selected is null)
        {
            SelectedDeviceReadiness = "No active device selected. Connect an Android device and verify USB debugging in Connection Center.";
            return;
        }

        var serial = _workspace.MaskSerialNumbers ? SerialMasker.Mask(selected.Serial) : selected.Serial;
        SelectedDeviceReadiness = $"Active device context preserved: {selected.DisplayName} ({serial}) — State: {selected.Status}, Mode: {selected.Mode}.";
    }
}
