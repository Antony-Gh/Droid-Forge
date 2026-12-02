using DroidForge.Core.Interfaces;
using DroidForge.Desktop.Dialogs;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace DroidForge.Desktop;

public static class DependencyInjection
{
    public static IServiceCollection AddDroidForgeDesktop(
        this IServiceCollection services,
        IUiDispatcher? customDispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IUiDispatcher>(customDispatcher ?? new AvaloniaUiDispatcher());
        services.AddSingleton<IHostFilePicker, AvaloniaHostFilePicker>();
        services.AddSingleton<IHostFileOpener, ShellHostFileOpener>();
        services.AddSingleton<IImageThumbnailDecoder, AvaloniaImageThumbnailDecoder>();
        services.AddSingleton<IClipboardService, AvaloniaClipboardService>();
        services.AddSingleton<IWorkspaceContext, WorkspaceContext>();
        services.AddSingleton<ModalConfirmationService>();
        services.AddSingleton<IConfirmationService>(sp => sp.GetRequiredService<ModalConfirmationService>());

        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<DeviceManagerViewModel>();
        services.AddSingleton<ConnectionCenterViewModel>();
        services.AddSingleton<TransferQueueViewModel>();
        services.AddSingleton<FileManagerViewModel>();
        services.AddSingleton<AppManagerViewModel>();
        services.AddSingleton<BackupRestoreViewModel>();
        services.AddSingleton<RepairCenterViewModel>();
        services.AddSingleton<FirmwareCenterViewModel>();
        services.AddSingleton<RecoveryCenterViewModel>();
        services.AddSingleton<UnlockCenterViewModel>();
        services.AddSingleton<LogsHistoryViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainWindowViewModel>();

        return services;
    }
}
