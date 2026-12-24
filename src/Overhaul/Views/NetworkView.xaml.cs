using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Overhaul.Services;
using Overhaul.Services.Network;
using Microsoft.Win32;

namespace Overhaul.Views;

public partial class NetworkView : UserControl
{
    /// <summary>Con menos sitio que esto para la columna Servicios, los servicios pasan debajo del nombre (IsCompact).</summary>
    private const double CompactBelow = 240;

    public static readonly DependencyProperty IsCompactProperty =
        DependencyProperty.Register(nameof(IsCompact), typeof(bool), typeof(NetworkView), new PropertyMetadata(false));

    public NetworkView()
    {
        InitializeComponent();
        // Al abrir solo se miran las redes del equipo (para elegir cuál escanear); los aparatos, al pulsar «Escanear la red».
        Loaded += (_, _) => NetworkState.Current.LoadNetworks();
    }

    /// <summary>
    /// La ventana es estrecha: los servicios van debajo del nombre en vez de en su columna, que se quedaría en nada.
    /// (Al pasar debajo, la columna del nombre se ensancha y la de servicios aún encoge más, así que no va y viene.)
    /// </summary>
    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    private void ServicesColumn_SizeChanged(object sender, SizeChangedEventArgs e) => IsCompact = e.NewSize.Width < CompactBelow;

    private async void Scan_Click(object sender, RoutedEventArgs e) => await NetworkState.Current.ScanAsync();

    private static DeviceView? DeviceOf(object sender) => (sender as FrameworkElement)?.DataContext as DeviceView;

    // ---- Router ----

    private void OpenRouter_Click(object sender, RoutedEventArgs e)
    {
        if (NetworkState.Current.SelectedRouterUrl is { } url) Explorer.OpenUrl(url);
    }

    /// <summary>
    /// La forma de verdad de echar a un aparato de la red: bloquearlo en el router. Overhaul no puede pulsar sus botones
    /// (cada router es distinto), así que copia la MAC, explica dónde pegarla y abre su página.
    /// </summary>
    private void Block_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceOf(sender) is not { CanBlock: true } device || NetworkState.Current.ScannedRouterUrl is not { } url) return;
        ClipboardText.Copy(device.Device.Mac);
        var message =
            $"Para que «{device.Name}» no vuelva a entrar en tu red, bloquéalo en el router:\n\n" +
            $"1. Overhaul abrirá la página del router ({url}).\n" +
            "2. Entra con tu usuario y contraseña (suelen venir en una pegatina del propio router).\n" +
            "3. Busca «Filtrado MAC», «Control de acceso» o «Dispositivos bloqueados».\n" +
            $"4. Añade esta MAC, que ya está copiada:  {device.Device.Mac}\n\n" +
            "Si no encuentras esa opción, cambiar la contraseña del Wi-Fi echa de golpe a todo el que no la sepa.\n\n" +
            (device.IsPrivateMac
                ? "Ojo: este aparato usa una MAC privada (inventada por él). Si la cambia (los móviles lo hacen, por ejemplo, al " +
                  "olvidar la red y volver a conectarse), el bloqueo dejará de servir y podrá volver a entrar. Para echarlo de " +
                  "verdad, cambia la contraseña del Wi-Fi.\n\n"
                : "") +
            "¿Abro la página del router?";
        if (MessageBox.Show(Window.GetWindow(this)!, message, "Bloquear en el router", MessageBoxButton.OKCancel,
                MessageBoxImage.Information) == MessageBoxResult.OK)
        {
            Explorer.OpenUrl(url);
        }
    }

    private async void Ping_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceOf(sender) is { CanPingOnce: true } device) await device.PingAsync();
    }

    private void ContinuousPing_Click(object sender, RoutedEventArgs e) => DeviceOf(sender)?.ToggleContinuousPing();

    private void ClearChanges_Click(object sender, RoutedEventArgs e) => NetworkState.Current.ClearChanges();

    /// <summary>Guarda en CSV los aparatos que se ven en la tabla y ofrece abrir el archivo.</summary>
    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Exportar los aparatos de la red",
            FileName = NetworkState.CsvFileName,
            DefaultExt = ".csv",
            Filter = "CSV, se abre con Excel (*.csv)|*.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        var window = Window.GetWindow(this)!;
        if (dialog.ShowDialog(window) != true) return;
        try
        {
            var count = NetworkState.Current.ExportCsv(dialog.FileName);
            if (MessageBox.Show(window, $"{(count == 1 ? "Guardado 1 aparato" : $"Guardados {count} aparatos")} en {dialog.FileName}.\n\n¿Abrir el archivo?", "Exportar a CSV",
                    MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                Explorer.OpenShell(dialog.FileName, "el archivo CSV");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(window, $"No se ha podido guardar el archivo: {ex.Message}", "Exportar a CSV", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---- Servicios ----

    private void OpenWeb_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DeviceService { IsWeb: true } service) Explorer.OpenUrl(service.Url);
    }

    // ---- Menú ⋯ ----

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        // Después de que se cierre el menú: si no, al devolver el foco al botón el editor lo perdería nada más abrirse.
        if (DeviceOf(sender) is { CanRename: true } device) Dispatcher.BeginInvoke(device.BeginEdit, DispatcherPriority.ContextIdle);
    }

    private void RemoveName_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceOf(sender) is { } device) NetworkState.Current.Rename(device, "");
    }

    private void Wake_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceOf(sender) is { } device) NetworkState.Current.Wake(device);
    }

    /// <summary>
    /// La ficha del aparato: lo de los tooltips de la fila (que con el teclado o en una pantalla táctil no se pueden ver),
    /// las IP que ha tenido y todos sus puertos abiertos.
    /// </summary>
    private void Details_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceOf(sender) is not { } device) return;
        new DeviceWindow(device) { Owner = Window.GetWindow(this) }.Show();
    }

    private void CopyIp_Click(object sender, RoutedEventArgs e) => Copy(DeviceOf(sender)?.Ip);

    private void CopyMac_Click(object sender, RoutedEventArgs e) => Copy(DeviceOf(sender)?.Mac);

    private static void Copy(string? text)
    {
        if (text != "—") ClipboardText.Copy(text);
    }

    // ---- Diagnóstico ----

    private async void Test_Click(object sender, RoutedEventArgs e) => await DiagnosticsState.Current.TestAsync();

    /// <summary>Empieza a capturar o, si ya captura, pregunta dónde guardar y para.</summary>
    private async void Capture_Click(object sender, RoutedEventArgs e)
    {
        var state = DiagnosticsState.Current;
        if (!state.IsCapturing)
        {
            await state.StartCaptureAsync();
            return;
        }
        var dialog = new SaveFileDialog
        {
            Title = "Guardar la captura del tráfico",
            FileName = DiagnosticsState.CaptureFileName,
            DefaultExt = ".pcapng",
            Filter = "Captura de red, se abre con Wireshark (*.pcapng)|*.pcapng",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        // Si no se elige dónde, se sigue capturando.
        if (dialog.ShowDialog(Window.GetWindow(this)!) == true) await state.StopCaptureAsync(dialog.FileName);
    }

    private void OpenCaptureFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Path.GetDirectoryName(DiagnosticsState.Current.SavedCapture) is { Length: > 0 } folder) Explorer.OpenFolder(folder);
    }

    // ---- Editor del nombre ----

    private void NameEditor_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox { IsVisible: true } box) return;
        box.Dispatcher.BeginInvoke(() =>
        {
            box.Focus();
            Keyboard.Focus(box);
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void NameEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: DeviceView device } box) return;
        if (e.Key == Key.Enter)
        {
            NetworkState.Current.Rename(device, box.Text);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            device.IsEditing = false;
            e.Handled = true;
        }
    }

    /// <summary>Al hacer clic en otro sitio, se guarda lo escrito (como en el Explorador de Windows).</summary>
    private void NameEditor_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: DeviceView { IsEditing: true } device } box) NetworkState.Current.Rename(device, box.Text);
    }
}
