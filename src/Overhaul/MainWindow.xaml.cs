using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Overhaul.Services;
using Overhaul.Services.SelfUpdate;
using Overhaul.Services.Usb;
using Overhaul.Views;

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

        // La copia temporal del equipo se abre para preparar un USB: se va directo a Ajustes › Preparar USB.
        if (TemporaryCopy.IsRunningFromIt) OpenPrepareUsb();
    }

    public void Navigate(Section section) => NavList.SelectedItem = section;

    /// <summary>Abre Ajustes en la pestaña Preparar USB.</summary>
    public void OpenPrepareUsb()
    {
        SettingsView.ShowPrepareUsb();
        Navigate(Sections.Settings);
    }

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

        WindowPin.Attach(this);

        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
        _usbArrived.Tick += async (_, _) =>
        {
            _usbArrived.Stop();
            await VentoyEfi.HideAsync();
        };
        // La primera búsqueda de USB también oculta su VTOYEFI y dice si Overhaul se ejecuta desde uno (para «Cerrar y expulsar»).
        _ = UsbState.Current.RefreshDisksAsync();

        SelfUpdateState.Current.Start();
        if (SelfUpdater.FailedUpdate is { } reason)
        {
            Dispatcher.BeginInvoke(() => MessageBox.Show(this,
                $"No se ha podido instalar la versión nueva de Overhaul: {reason}\n\nSigue la versión {AppInfo.Version}. Puedes volver a probar desde Ajustes.",
                "Actualizar Overhaul", MessageBoxButton.OK, MessageBoxImage.Warning), DispatcherPriority.ApplicationIdle);
        }
    }

    // ---- Actualizaciones de Overhaul ----

    private void NewVersion_Click(object sender, RoutedEventArgs e) => Navigate(Sections.Settings);

    // ---- Cerrar y expulsar el USB de Overhaul ----

    private void CloseAndEject_Click(object sender, RoutedEventArgs e) => CloseAndEjectUsb();

    /// <summary>Cierra Overhaul y, una vez cerrado, expulsa el USB desde el que se ejecutaba (ver UsbEject).</summary>
    public void CloseAndEjectUsb()
    {
        if (UsbState.Current.HostDisk is not { } disk || TaskManager.Current.IsBusy) return;
        var letter = disk.Partitions.FirstOrDefault(p => p.Letter is not null)?.Letter is { } l ? $" ({l}:)" : "";
        var answer = MessageBox.Show(this,
            $"Overhaul se cerrará y después se expulsará {disk.Name}{letter}. Cuando se pueda retirar, aparecerá un aviso.\n\n" +
            "Antes, cierra lo que tengas abierto del USB (carpetas, documentos, programas…): si algo lo está usando, Windows no " +
            "deja expulsarlo.\n\n¿Cerrar Overhaul y expulsar el USB?",
            "Cerrar y expulsar", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes && UsbState.Current.CloseAndEject()) Application.Current.Shutdown();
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
        _pageOfflineNote = null; // La vista nueva pone el suyo, si lo tiene.
        UpdateOfflineBanner();
    }

    // ---- Conexión a internet ----

    /// <summary>Lo que no funciona sin internet en la pestaña abierta de la sección (Ajustes › Preparar USB), o null.</summary>
    private string? _pageOfflineNote;

    /// <summary>Para las pestañas que necesitan internet dentro de una sección que no: su aviso, o null al dejarlas.</summary>
    public void SetPageOfflineNote(string? note)
    {
        _pageOfflineNote = note;
        UpdateOfflineBanner();
    }

    /// <summary>En las secciones que necesitan internet, si no lo hay, se avisa arriba de qué no va a funcionar.</summary>
    private void UpdateOfflineBanner()
    {
        if (OfflineBanner is null) return;
        var network = NetworkStatus.Current;
        var note = _pageOfflineNote ?? (NavList.SelectedItem as Section)?.OfflineNote;
        if (note is null || network.HasInternet)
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
