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
        Monitor.TextTrimmed += Monitor_TextTrimmed;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Monitor.TextAppended -= Monitor_TextAppended;
        Monitor.TextReset -= Monitor_TextReset;
        Monitor.TextTrimmed -= Monitor_TextTrimmed;
        BoardsState.Current.SetShown(this, false);
    }

    /// <summary>
    /// Las placas se buscan al abrir la pestaña y, mientras se ve, a cada aviso de conexión (DEVNODES_CHANGED llega también
    /// con las placas sin driver, que no crean ningún puerto).
    /// </summary>
    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        BoardsState.Current.SetShown(this, IsVisible);
        if (IsVisible) await BoardsState.Current.RefreshAsync();
    }

    // ---- Placas ----

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await BoardsState.Current.RefreshAsync();

    private void Driver_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is UsbBoard { DriverUrl.Length: > 0 } board) Explorer.OpenUrl(board.DriverUrl);
    }

    private async void OpenMonitor_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UsbBoard { HasPort: true } board) return;
        if (Monitor.IsConnected && Monitor.SelectedPort != board.Port) Monitor.Disconnect();
        Monitor.SelectedPort = board.Port;
        MonitorCard.BringIntoView();
        if (!Monitor.IsConnected) await Monitor.ConnectAsync();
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

    /// <summary>Se quita solo el principio: volver a poner todo el texto congelaría la ventana con placas muy habladoras.</summary>
    private void Monitor_TextTrimmed(int removed)
    {
        // Lo que tuviera seleccionado el usuario (para copiarlo) se mantiene, menos la parte que se va.
        var start = Output.SelectionStart;
        var end = start + Output.SelectionLength;
        Output.Select(0, removed);
        Output.SelectedText = "";
        if (end > removed) Output.Select(Math.Max(start - removed, 0), end - Math.Max(start, removed));
        if (FollowCheck.IsChecked == true) Output.ScrollToEnd();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        await Monitor.ToggleAsync();
        if (Monitor.IsConnected) Input.Focus();
    }

    private async void Reset_Click(object sender, RoutedEventArgs e) => await Monitor.ResetAsync();

    private void Clear_Click(object sender, RoutedEventArgs e) => Monitor.Clear();

    private void Copy_Click(object sender, RoutedEventArgs e) => ClipboardText.Copy(Monitor.Text);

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
