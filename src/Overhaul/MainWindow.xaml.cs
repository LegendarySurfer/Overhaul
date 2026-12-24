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
    private bool _closing;
    private bool _followLog = true;

    public MainWindow()
    {
        InitializeComponent();
        TaskManager.Current.PropertyChanged += Tasks_PropertyChanged;
        LogList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(LogList_ScrollChanged));
        Log.Entries.CollectionChanged += LogEntries_CollectionChanged;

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
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevNodesChanged = 0x0007; // Los lectores MTP (Kindle de 2024 en adelante) no traen unidad: solo avisan así.

    /// <summary>
    /// Windows avisa de que se ha conectado o quitado un dispositivo, con o sin unidad. Solo esta ventana escucha esos avisos;
    /// las secciones que los necesitan (Ebook y Placas USB) se apuntan aquí. Llegan varios seguidos: cada una espera un momento antes de mirar.
    /// </summary>
    public static event Action? DevicesChanged;

    // Al conectar un USB llegan varios avisos seguidos y Windows tarda un poco en montarlo: se espera y se mira una vez.
    private readonly DispatcherTimer _usbChanged = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>
    /// Al abrir Overhaul y cada vez que se conecta o se quita un USB, se buscan los USB una sola vez: así la lista de Preparar
    /// USB está al día, se sabe si Overhaul se ejecuta desde uno y se oculta la partición VTOYEFI de los que tienen Ventoy
    /// para que cada uno salga como una sola unidad en este equipo.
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
        _usbChanged.Tick += async (_, _) =>
        {
            _usbChanged.Stop();
            await UsbState.Current.RefreshDisksAsync();
        };
        _ = UsbState.Current.RefreshDisksAsync();

        SelfUpdateState.Current.Start();
        if (SelfUpdater.FailedUpdate is { } reason)
        {
            Dispatcher.BeginInvoke(() => MessageBox.Show(this,
                $"No se ha podido instalar la versión nueva de Overhaul: {reason}\n\nSigues con la versión {AppInfo.Version}. Puedes volver a probar desde Ajustes › Actualizaciones.",
                "Actualizar Overhaul", MessageBoxButton.OK, MessageBoxImage.Warning), DispatcherPriority.ApplicationIdle);
        }
    }

    // ---- Actualizaciones de Overhaul ----

    /// <summary>El aviso de versión nueva lleva a Ajustes › Actualizaciones, donde se instala (también si ya se está en Ajustes).</summary>
    private void NewVersion_Click(object sender, RoutedEventArgs e)
    {
        SettingsView.ShowUpdates();
        Navigate(Sections.Settings);
        PageScroller?.ScrollToTop();
    }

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
        if (answer != MessageBoxResult.Yes || TaskManager.Current.IsBusy) return;
        TaskManager.Current.Freeze(); // Que no empiece nada (una comprobación de Inicio en cola) mientras se cierra.
        if (UsbState.Current.CloseAndEject()) Application.Current.Shutdown();
        else TaskManager.Current.Unfreeze();
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmDeviceChange) return IntPtr.Zero;
        if (wParam == DbtDeviceArrival || wParam == DbtDeviceRemoveComplete)
        {
            _usbChanged.Stop();
            _usbChanged.Start();
        }
        if (wParam == DbtDeviceArrival || wParam == DbtDeviceRemoveComplete || wParam == DbtDevNodesChanged) DevicesChanged?.Invoke();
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

    /// <summary>
    /// El Cancelar de la barra (con una sola tarea a la vista): también quita lo que «Comprobar todo» tenía en cola, para que
    /// no empiece otra comprobación justo después.
    /// </summary>
    private void CancelTask_Click(object sender, RoutedEventArgs e)
    {
        Services.Checks.CheckRunner.Current.ClearQueue("Cancelado: no se ha comprobado.");
        TaskManager.Current.Cancel();
    }

    /// <summary>«Cancelar todo» de la lista de tareas: lo que está en marcha y lo que está en cola en Inicio.</summary>
    private void CancelAllTasks_Click(object sender, RoutedEventArgs e)
    {
        Services.Checks.CheckRunner.Current.ClearQueue("Cancelado: no se ha comprobado.");
        TaskManager.Current.CancelAll();
        TasksToggle.IsChecked = false;
    }

    /// <summary>Al quedar una tarea o ninguna, la lista de tareas se cierra (su botón ya no se ve).</summary>
    private void Tasks_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskManager.HasSeveral) && !TaskManager.Current.HasSeveral) TasksToggle.IsChecked = false;
    }

    /// <summary>El Cancelar de una tarea de la lista (cuando hay varias a la vez).</summary>
    private void CancelOneTask_Click(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as RunningTask)?.Cancel();

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        var tasks = TaskManager.Current;
        if (_closeConfirmed || !tasks.IsBusy) return;

        e.Cancel = true;
        if (_closing) return; // Ya se está esperando a que terminen.
        var running = tasks.Running.ToList();
        if (!running.All(t => t.IsCancelling))
        {
            var fixedTasks = running.Where(t => !t.IsCancellable).ToList();
            if (fixedTasks.Count > 0)
            {
                MessageBox.Show(this, fixedTasks.Count == 1
                        ? $"«{fixedTasks[0].Name}» no se puede interrumpir. Espera a que termine para cerrar Overhaul."
                        : $"{Names(fixedTasks)} no se pueden interrumpir. Espera a que terminen para cerrar Overhaul.",
                    "Overhaul", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var answer = MessageBox.Show(this, running.Count == 1
                    ? $"Hay una tarea en curso: «{running[0].Name}».\n\n¿Quieres cancelarla y salir?"
                    : $"Hay {running.Count} tareas en curso: {Names(running)}.\n\n¿Quieres cancelarlas y salir?",
                "Overhaul", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        // Que no empiece nada más (las comprobaciones de Inicio en cola) y se cancele todo lo que está en marcha.
        _closing = true;
        tasks.Freeze();
        Services.Checks.CheckRunner.Current.ClearQueue(null);
        tasks.CancelAll();
        await tasks.WhenIdleAsync();
        _closeConfirmed = true;

        // Si la tarea ya había terminado, seguimos dentro del evento Closing y WPF no deja llamar a Close():
        // se cierra un instante después, fuera del evento.
        _ = Dispatcher.InvokeAsync(Close);
    }

    /// <summary>«A», «A» y «B», «A», «B» y «C».</summary>
    private static string Names(IReadOnlyList<RunningTask> tasks)
    {
        var names = tasks.Select(t => $"«{t.Name}»").ToArray();
        return names.Length == 1 ? names[0] : string.Join(", ", names[..^1]) + " y " + names[^1];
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

    private static void CopyToClipboard(IEnumerable<LogEntry> entries) =>
        ClipboardText.Copy(string.Join(Environment.NewLine, entries.Select(entry => entry.ToString())));
}
