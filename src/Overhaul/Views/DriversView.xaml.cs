using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Drivers;

namespace Overhaul.Views;

/// <summary>La pestaña Drivers de Actualizar. No lee nada al abrirla: los drivers se leen al pulsar «Ver los drivers» o «Buscar actualizaciones».</summary>
public partial class DriversView : UserControl
{
    public DriversView()
    {
        InitializeComponent();
    }

    // Al leer los drivers del equipo se mira también de quién son la gráfica y el procesador (sin internet), para la tarjeta
    // de NVIDIA, AMD e Intel.
    private async void Load_Click(object sender, RoutedEventArgs e) =>
        await Task.WhenAll(DriversState.Current.LoadAsync(), VendorDriversState.Current.LoadAsync());

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        _ = VendorDriversState.Current.LoadAsync();
        await DriversState.Current.SearchAsync();
    }

    private async void VendorSearch_Click(object sender, RoutedEventArgs e) => await VendorDriversState.Current.SearchAsync();

    private async void VendorInstall_Click(object sender, RoutedEventArgs e) => await VendorDriversState.Current.InstallAsync();

    private async void Install_Click(object sender, RoutedEventArgs e) => await DriversState.Current.InstallAsync();

    private async void OemSearch_Click(object sender, RoutedEventArgs e) => await OemDriversState.Current.SearchAsync();

    private async void OemInstall_Click(object sender, RoutedEventArgs e) => await OemDriversState.Current.InstallAsync();

    private void OpenDeviceManager_Click(object sender, RoutedEventArgs e) =>
        Explorer.OpenShell("devmgmt.msc", "el Administrador de dispositivos");
}
