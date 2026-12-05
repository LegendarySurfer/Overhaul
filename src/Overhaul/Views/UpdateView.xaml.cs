using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Updates;

namespace Overhaul.Views;

public partial class UpdateView : UserControl
{
    public UpdateView()
    {
        InitializeComponent();
        Loaded += async (_, _) => await UpdatesState.Current.LoadStatusAsync();
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await UpdatesState.Current.SearchAsync();

    private async void Install_Click(object sender, RoutedEventArgs e) => await UpdatesState.Current.InstallAsync();

    private async void AppsSearch_Click(object sender, RoutedEventArgs e) => await AppUpdatesState.Current.SearchAsync();

    private async void AppsUpdate_Click(object sender, RoutedEventArgs e) => await AppUpdatesState.Current.UpdateAsync();

    private async void NiniteUpdate_Click(object sender, RoutedEventArgs e) => await AppUpdatesState.Current.UpdateWithNiniteAsync();

    private async void StoreUpdate_Click(object sender, RoutedEventArgs e) => await StoreUpdatesState.Current.RequestAsync();

    private void OpenStoreDownloads_Click(object sender, RoutedEventArgs e) => StoreUpdates.OpenDownloadsPage();

    /// <summary>La página del «Instalador de aplicaciones» (que trae winget) en la Microsoft Store.</summary>
    private void OpenAppInstaller_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo("ms-windows-store://pdp/?ProductId=9NBLGGH4NNS1") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir la Microsoft Store: {ex.Message}");
        }
    }

    private void Reboot_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            "El equipo se reiniciará en unos segundos. Guarda antes lo que tengas abierto en otros programas.\n\n¿Reiniciar ahora?",
            "Overhaul", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            Log.Info("Reiniciando el equipo para terminar de instalar las actualizaciones.");
            Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 5 /c \"Overhaul: reinicio para terminar de instalar las actualizaciones.\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido reiniciar el equipo", ex);
        }
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo("ms-settings:windowsupdate") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir Windows Update en Configuración: {ex.Message}");
        }
    }

    private void OpenSheet_Click(object sender, RoutedEventArgs e)
    {
        EquipmentView.OpenSheetNext = true;
        if (Window.GetWindow(this) is MainWindow window) window.Navigate(Sections.Equipment);
    }
}
