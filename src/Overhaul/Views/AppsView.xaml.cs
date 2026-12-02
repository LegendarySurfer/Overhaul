using System.Windows;
using System.Windows.Controls;
using Overhaul.Services.Apps;

namespace Overhaul.Views;

public partial class AppsView : UserControl
{
    public AppsView()
    {
        InitializeComponent();
        Loaded += async (_, _) => await AppsState.Current.LoadAsync();
    }

    private async void Install_Click(object sender, RoutedEventArgs e) => await AppsState.Current.InstallAsync();

    private void ClearSelection_Click(object sender, RoutedEventArgs e) => AppsState.Current.ClearSelection();

    private async void Retry_Click(object sender, RoutedEventArgs e) => await AppsState.Current.LoadAsync(force: true);
}
