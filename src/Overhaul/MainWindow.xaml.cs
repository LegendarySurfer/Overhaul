using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Overhaul.Services;
using Overhaul.Services.Usb;

namespace Overhaul;

public partial class MainWindow : Window
{
    private bool _closeConfirmed;
    private bool _followLog = true;

    public MainWindow()
    {
        InitializeComponent();
        LogList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(LogList_ScrollChanged));
        Log.Entries.CollectionChanged += LogEntries_CollectionChanged;
        TaskManager.Current.PropertyChanged += TaskManager_PropertyChanged;

        // La copia temporal del equipo se abre para preparar un USB: se va directo a esa sección.
        if (TemporaryCopy.IsRunningFromIt) Navigate(Sections.PrepareUsb);
    }

    public void Navigate(Section section) => NavList.SelectedItem = section;

    // ---- USB con Ventoy ----

    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;

    // Al conectar un USB llegan varios avisos seguidos y Windows tarda un poco en montarlo: se espera y se mira una vez.
    private readonly DispatcherTimer _usbArrived = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>
    /// Al abrir Overhaul y cada vez que se conecta un USB, se oculta la partición VTOYEFI de los USB con Ventoy para que
    /// cada uno salga como una sola unidad en este equipo.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NetworkStatus.Current.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(NetworkStatus.State) or nameof(NetworkStatus.NeedsSignIn)) UpdateOfflineBanner();
        };
        NetworkStatus.Current.Start(Dispatcher);

        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
        _usbArrived.Tick += async (_, _) =>
        {
            _usbArrived.Stop();
            await VentoyEfi.HideAsync();
        };
        _ = VentoyEfi.HideAsync();
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmDeviceChange && wParam == DbtDeviceArrival)
        {
            _usbArrived.Stop();
            _usbArrived.Start();
        }
        return IntPtr.Zero;
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Nunca dejar el menú sin sección seleccionada (Ctrl+clic la deselecciona).
        if (NavList.SelectedItem is null && e.RemovedItems.Count > 0)
        {
            NavList.SelectedItem = e.RemovedItems[0];
            return;
        }
        PageScroller?.ScrollToTop();
        UpdateOfflineBanner();
    }

    // ---- Conexión a internet ----

    /// <summary>En las secciones que necesitan internet, si no lo hay, se avisa arriba de qué no va a funcionar.</summary>
    private void UpdateOfflineBanner()
    {
        if (OfflineBanner is null) return;
        var network = NetworkStatus.Current;
        if (NavList.SelectedItem is not Section { OfflineNote: { } note } || network.HasInternet)
        {
            OfflineBanner.Visibility = Visibility.Collapsed;
            return;
        }
        OfflineTitle.Text = network.State == ConnectionState.Offline ? "Sin conexión a internet"
            : network.NeedsSignIn ? "La red pide iniciar sesión para dar internet"
            : "Conectado a la red, pero sin internet";
        OfflineText.Text = note;
        OfflineButton.Content = network.NeedsSignIn ? "Iniciar sesión" : "Configuración de red";
        OfflineBanner.Visibility = Visibility.Visible;
    }

    private void NetworkIndicator_Click(object sender, RoutedEventArgs e) => NetworkStatus.Current.OpenSettings();

    // ---- Tareas ----

    private void TaskManager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Al empezar una tarea se abre el registro para ver lo que va haciendo.
        if (e.PropertyName == nameof(TaskManager.IsBusy) && TaskManager.Current.IsBusy) LogToggle.IsChecked = true;
    }

    private void CancelTask_Click(object sender, RoutedEventArgs e) => TaskManager.Current.Cancel();

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        var tasks = TaskManager.Current;
        if (_closeConfirmed || !tasks.IsBusy) return;

        e.Cancel = true;
        if (!tasks.IsCancelling)
        {
            if (!tasks.IsCancellable)
            {
                MessageBox.Show(this, $"«{tasks.Title}» no se puede interrumpir. Espera a que termine para cerrar Overhaul.",
                    "Overhaul", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var answer = MessageBox.Show(this, $"Hay una tarea en curso: «{tasks.Title}».\n\n¿Quieres cancelarla y salir?",
                "Overhaul", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
            tasks.Cancel();
        }

        await tasks.WhenIdleAsync();
        _closeConfirmed = true;

        // Si la tarea ya había terminado, seguimos dentro del evento Closing y WPF no deja llamar a Close():
        // se cierra un instante después, fuera del evento.
        _ = Dispatcher.InvokeAsync(Close);
    }

    // ---- Registro ----

    // El registro sigue la última línea, salvo que el usuario suba para leer algo anterior;
    // al volver abajo del todo, lo sigue otra vez.
    private void LogList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var userScrolled = e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0;
        if (userScrolled && e.OriginalSource is ScrollViewer viewer)
        {
            _followLog = viewer.VerticalOffset >= viewer.ScrollableHeight - 0.5;
        }
    }

    private void LogEntries_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _followLog && LogList.Items.Count > 0)
        {
            LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Explorer.ShowLogs();

    private void CopyLog_CanExecute(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = LogList.SelectedItems.Count > 0;

    private void CopyLog_Executed(object sender, ExecutedRoutedEventArgs e) => CopyToClipboard(SelectedLogEntries());

    private void CopySelectedLog_Click(object sender, RoutedEventArgs e) => CopyToClipboard(SelectedLogEntries());

    private void CopyAllLog_Click(object sender, RoutedEventArgs e) => CopyToClipboard(Log.Entries);

    private IEnumerable<LogEntry> SelectedLogEntries() =>
        LogList.SelectedItems.Cast<LogEntry>().OrderBy(Log.Entries.IndexOf);

    private static void CopyToClipboard(IEnumerable<LogEntry> entries)
    {
        var text = string.Join(Environment.NewLine, entries.Select(entry => entry.ToString()));
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido copiar al portapapeles: {ex.Message}");
        }
    }
}
