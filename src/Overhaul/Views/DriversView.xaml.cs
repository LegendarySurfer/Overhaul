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

    private async void Load_Click(object sender, RoutedEventArgs e) => await DriversState.Current.LoadAsync();

    private async void Search_Click(object sender, RoutedEventArgs e) => await DriversState.Current.SearchAsync();

    private async void Install_Click(object sender, RoutedEventArgs e) => await DriversState.Current.InstallAsync();

    private async void OemSearch_Click(object sender, RoutedEventArgs e) => await OemDriversState.Current.SearchAsync();

    private async void OemInstall_Click(object sender, RoutedEventArgs e) => await OemDriversState.Current.InstallAsync();

    private void OpenDeviceManager_Click(object sender, RoutedEventArgs e) =>
        Explorer.OpenShell("devmgmt.msc", "el Administrador de dispositivos");
}
