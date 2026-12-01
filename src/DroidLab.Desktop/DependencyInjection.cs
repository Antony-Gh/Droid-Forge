using DroidLab.Core.Interfaces;
using DroidLab.Desktop.Dialogs;
using DroidLab.Desktop.Navigation;
using DroidLab.Desktop.Services;
using DroidLab.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace DroidLab.Desktop;

public static class DependencyInjection
{
    public static IServiceCollection AddDroidLabDesktop(
        this IServiceCollection services,
        IUiDispatcher? customDispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IUiDispatcher>(customDispatcher ?? new AvaloniaUiDispatcher());
        services.AddSingleton<IWorkspaceContext, WorkspaceContext>();
        services.AddSingleton<ModalConfirmationService>();
        services.AddSingleton<IConfirmationService>(sp => sp.GetRequiredService<ModalConfirmationService>());

        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<DeviceManagerViewModel>();
        services.AddSingleton<ConnectionCenterViewModel>();
        services.AddSingleton<LogsHistoryViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainWindowViewModel>();

        return services;
    }
}
