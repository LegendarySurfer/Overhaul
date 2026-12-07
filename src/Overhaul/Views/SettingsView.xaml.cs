using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.SelfUpdate;

namespace Overhaul.Views;

public partial class SettingsView : UserControl
{
    /// <summary>Lo que no funciona sin internet en Preparar USB (se avisa arriba, como en las demás secciones).</summary>
    private const string UsbOfflineNote =
        "Sin internet no se pueden descargar Ventoy ni las ISO. Preparar un USB con el Ventoy ya descargado sí funciona.";

    private static bool _usbRequested;
    private static event Action? UsbRequested;

    public SettingsView()
    {
        InitializeComponent();
        // El orden de la lista es el de AppTheme: Como Windows, Claro, Oscuro.
        ThemeBox.SelectedIndex = (int)Preferences.Current.Theme;
        Loaded += (_, _) =>
        {
            UsbRequested += SelectUsbTab;
            if (_usbRequested) SelectUsbTab();
            UpdateOfflineNote();
        };
        Unloaded += (_, _) => UsbRequested -= SelectUsbTab;
    }

    /// <summary>Hace que Ajustes muestre la pestaña Preparar USB (ya, si está abierto, o la próxima vez que se abra).</summary>
    public static void ShowPrepareUsb()
    {
        _usbRequested = true;
        UsbRequested?.Invoke();
    }

    private void SelectUsbTab()
    {
        _usbRequested = false;
        UsbTab.IsChecked = true;
    }

    private void UsbTab_Changed(object sender, RoutedEventArgs e)
    {
        if (UsbTab.IsChecked == true) UsbHost.Content ??= new PrepareUsbView();
        UpdateOfflineNote();
    }

    private void UpdateOfflineNote()
    {
        if (IsLoaded && Window.GetWindow(this) is MainWindow window) window.SetPageOfflineNote(UsbTab.IsChecked == true ? UsbOfflineNote : null);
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
