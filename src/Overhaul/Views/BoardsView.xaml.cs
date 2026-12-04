using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Overhaul.Services;
using Overhaul.Services.Serial;

namespace Overhaul.Views;

/// <summary>Red e IoT › Placas USB: las placas conectadas y el monitor serie.</summary>
public partial class BoardsView : UserControl
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDevNodesChanged = 0x0007;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;

    // Al enchufar una placa llegan varios avisos seguidos: se espera un momento y se busca una sola vez.
    private readonly DispatcherTimer _deviceChanged = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private HwndSource? _window;

    public BoardsView()
    {
        InitializeComponent();
        _deviceChanged.Tick += DeviceChanged_Tick;
        IsVisibleChanged += OnIsVisibleChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private SerialMonitor Monitor => SerialMonitor.Current;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // El monitor sigue vivo aunque se cambie de sección: se recupera lo que ya había recibido.
        Output.Text = Monitor.Text;
        Output.ScrollToEnd();
        Monitor.TextAppended += Monitor_TextAppended;
        Monitor.TextReset += Monitor_TextReset;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Monitor.TextAppended -= Monitor_TextAppended;
        Monitor.TextReset -= Monitor_TextReset;
        StopWatchingDevices();
    }

    /// <summary>Las placas solo se buscan (y se vigila si se enchufan) mientras se ve la pestaña.</summary>
    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            StopWatchingDevices();
            return;
        }
        if (_window is null && Window.GetWindow(this) is { } window)
        {
            _window = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            _window?.AddHook(WindowMessage);
        }
        await BoardsState.Current.RefreshAsync();
    }

    private void StopWatchingDevices()
    {
        _window?.RemoveHook(WindowMessage);
        _window = null;
        _deviceChanged.Stop();
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // DEVNODES_CHANGED llega también con las placas sin driver, que no crean ningún puerto.
        if (message == WmDeviceChange && (int)wParam is DbtDeviceArrival or DbtDeviceRemoveComplete or DbtDevNodesChanged)
        {
            _deviceChanged.Stop();
            _deviceChanged.Start();
        }
        return IntPtr.Zero;
    }

    private async void DeviceChanged_Tick(object? sender, EventArgs e)
    {
        _deviceChanged.Stop();
        await BoardsState.Current.RefreshAsync();
    }

    // ---- Placas ----

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await BoardsState.Current.RefreshAsync();

    private void Driver_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is UsbBoard { DriverUrl.Length: > 0 } board) Explorer.OpenUrl(board.DriverUrl);
    }

    private void OpenMonitor_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UsbBoard { HasPort: true } board) return;
        if (Monitor.IsConnected && Monitor.SelectedPort != board.Port) Monitor.Disconnect();
        Monitor.SelectedPort = board.Port;
        if (!Monitor.IsConnected) Monitor.Connect();
        MonitorCard.BringIntoView();
        if (Monitor.IsConnected) Input.Focus();
    }

    // ---- Monitor serie ----

    private void Monitor_TextAppended(string text)
    {
        Output.AppendText(text);
        if (FollowCheck.IsChecked == true) Output.ScrollToEnd();
    }

    private void Monitor_TextReset()
    {
        Output.Text = Monitor.Text;
        if (FollowCheck.IsChecked == true) Output.ScrollToEnd();
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        Monitor.Toggle();
        if (Monitor.IsConnected) Input.Focus();
    }

    private async void Reset_Click(object sender, RoutedEventArgs e) => await Monitor.ResetAsync();

    private void Clear_Click(object sender, RoutedEventArgs e) => Monitor.Clear();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Monitor.Text.Length == 0) return;
        try
        {
            Clipboard.SetText(Monitor.Text);
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido copiar al portapapeles: {ex.Message}");
        }
    }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendAsync();

    private async void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SendAsync();
    }

    private async Task SendAsync()
    {
        var text = Input.Text;
        Input.Clear();
        await Monitor.SendAsync(text);
        Input.Focus();
    }
}
