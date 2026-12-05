using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Drivers;

namespace Overhaul.Views;

/// <summary>La pestaña Drivers de Actualizar. Lee los drivers del equipo la primera vez que se ve.</summary>
public partial class DriversView : UserControl
{
    public DriversView()
    {
        InitializeComponent();
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is not true) return;
            await Task.WhenAll(DriversState.Current.LoadAsync(), OemDriversState.Current.LoadAsync());
        };
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await DriversState.Current.SearchAsync();

    private async void Install_Click(object sender, RoutedEventArgs e) => await DriversState.Current.InstallAsync();

    private async void OemSearch_Click(object sender, RoutedEventArgs e) => await OemDriversState.Current.SearchAsync();

    private async void OemInstall_Click(object sender, RoutedEventArgs e) => await OemDriversState.Current.InstallAsync();

    private void OpenDeviceManager_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo("devmgmt.msc") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir el Administrador de dispositivos: {ex.Message}");
        }
    }
}
