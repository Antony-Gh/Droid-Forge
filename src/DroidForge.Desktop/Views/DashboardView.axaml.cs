using Avalonia.Controls;

namespace DroidForge.Desktop.Views;

public partial class DashboardView : UserControl
{
    public DashboardView()
    {
        InitializeComponent();
        SizeChanged += OnDashboardSizeChanged;
    }

    private void OnDashboardSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (KpiStripGrid is not null)
        {
            KpiStripGrid.Columns = e.NewSize.Width < 780 ? 2 : 4;
        }
    }
}
