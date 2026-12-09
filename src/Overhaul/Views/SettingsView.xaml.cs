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

    // La pestaña que se ha pedido desde fuera (por su nombre: GeneralTab o UsbTab), para Ajustes abierto o el próximo.
    private static string? _requestedTab;
    private static event Action? TabRequested;

    public SettingsView()
    {
        InitializeComponent();
        // El orden de la lista es el de AppTheme: Como Windows, Claro, Oscuro.
        ThemeBox.SelectedIndex = (int)Preferences.Current.Theme;
        Loaded += (_, _) =>
        {
            TabRequested += SelectRequestedTab;
            SelectRequestedTab();
            UpdateOfflineNote();
        };
        Unloaded += (_, _) => TabRequested -= SelectRequestedTab;
    }

    /// <summary>Hace que Ajustes muestre la pestaña Preparar USB (ya, si está abierto, o la próxima vez que se abra).</summary>
    public static void ShowPrepareUsb() => RequestTab(nameof(UsbTab));

    /// <summary>Hace que Ajustes muestre la pestaña General, la de las actualizaciones de Overhaul.</summary>
    public static void ShowGeneral() => RequestTab(nameof(GeneralTab));

    private static void RequestTab(string tab)
    {
        _requestedTab = tab;
        TabRequested?.Invoke();
    }

    private void SelectRequestedTab()
    {
        var tab = _requestedTab switch
        {
            nameof(UsbTab) => UsbTab,
            nameof(GeneralTab) => GeneralTab,
            _ => null,
        };
        _requestedTab = null;
        if (tab is not null) tab.IsChecked = true;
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
            "Tus datos (ajustes, equipos y descargas) no se tocan.\n\n¿Actualizar ahora?",
            "Actualizar Overhaul", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes) await Updates.InstallAsync();
    }
}
