using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.SelfUpdate;

namespace Overhaul.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        // El orden de la lista es el de AppTheme: Como Windows, Claro, Oscuro.
        ThemeBox.SelectedIndex = (int)Preferences.Current.Theme;
    }

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeBox.SelectedIndex >= 0) Preferences.Current.Theme = (AppTheme)ThemeBox.SelectedIndex;
    }

    private async void RunTest_Click(object sender, RoutedEventArgs e)
    {
        var fail = FailCheck.IsChecked == true;
        await TaskManager.Current.RunAsync("Tarea de prueba", context => SimulatedTask.RunAsync(context, seconds: 20, fail));
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Explorer.ShowLogs();

    // ---- Actualizaciones de Overhaul ----

    private static SelfUpdateState Updates => SelfUpdateState.Current;

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await Updates.CheckAsync();

    private void OpenReleases_Click(object sender, RoutedEventArgs e) => Explorer.OpenUrl(Updates.ReleasesPage);

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!Updates.CanInstall) return;
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"Se descarga Overhaul {Updates.LatestVersion} de GitHub y se comprueba su firma. Después Overhaul se " +
            "cierra, se cambia por la versión nueva y se vuelve a abrir solo (unos segundos).\n\n" +
            "Tus ajustes, registros, informes y herramientas no se tocan.\n\n¿Actualizar ahora?",
            "Actualizar Overhaul", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes) await Updates.InstallAsync();
    }
}
