using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Overhaul.Services;
using Overhaul.Services.Serial;

namespace Overhaul.Views;

/// <summary>Red e IoT › Placas USB: las placas conectadas y el monitor serie.</summary>
public partial class BoardsView : UserControl
{
    /// <summary>
    /// Los avisos de conexión de la ventana van a BoardsState una sola vez y para siempre (la vista se crea de nuevo cada
    /// vez que se abre la sección): así el monitor serie se reconecta aunque se esté en otra sección.
    /// </summary>
    static BoardsView() => MainWindow.DevicesChanged += BoardsState.Current.OnDevicesChanged;

    public BoardsView()
    {
        InitializeComponent();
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
        BoardsState.Current.IsShown = false;
    }

    /// <summary>
    /// Las placas se buscan al abrir la pestaña y, mientras se ve, a cada aviso de conexión (DEVNODES_CHANGED llega también
    /// con las placas sin driver, que no crean ningún puerto).
    /// </summary>
    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        BoardsState.Current.IsShown = IsVisible;
        if (IsVisible) await BoardsState.Current.RefreshAsync();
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
