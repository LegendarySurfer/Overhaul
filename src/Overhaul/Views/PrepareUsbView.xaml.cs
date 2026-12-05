using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Overhaul.Services;
using Overhaul.Services.Usb;

namespace Overhaul.Views;

public partial class PrepareUsbView : UserControl
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;

    // Al conectar un USB llegan varios avisos seguidos: se espera un momento y se busca una sola vez.
    private readonly DispatcherTimer _deviceChanged = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private HwndSource? _window;

    public PrepareUsbView()
    {
        InitializeComponent();
        _deviceChanged.Tick += DeviceChanged_Tick;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } window)
        {
            _window = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            _window?.AddHook(WindowMessage);
        }
        await UsbState.Current.OpenAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _window?.RemoveHook(WindowMessage);
        _window = null;
        _deviceChanged.Stop();
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmDeviceChange && (wParam == DbtDeviceArrival || wParam == DbtDeviceRemoveComplete))
        {
            _deviceChanged.Stop();
            _deviceChanged.Start();
        }
        return IntPtr.Zero;
    }

    private async void DeviceChanged_Tick(object? sender, EventArgs e)
    {
        _deviceChanged.Stop();
        await UsbState.Current.RefreshDisksAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await UsbState.Current.RefreshDisksAsync();

    private async void Download_Click(object sender, RoutedEventArgs e) => await UsbState.Current.DownloadAsync();

    private async void OpenForm_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UsbDiskView disk) return;
        if (!disk.HostsOverhaul)
        {
            UsbState.Current.OpenForm(disk.Disk);
            return;
        }

        // El USB desde el que se ejecuta Overhaul: se prepara desde una copia en el equipo.
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"Overhaul se está ejecutando desde {disk.Title}, así que no puede prepararlo desde aquí.\n\n" +
            $"Se copiará entero (programa, ajustes, herramientas, registros e informes) a {TemporaryCopy.Folder} y se abrirá desde " +
            "ahí, con este USB ya elegido; esta ventana se cerrará. Al terminar, Overhaul vuelve al USB con todos sus datos y la " +
            "copia del equipo se borra.\n\n¿Continuar?",
            "Preparar este USB", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes && await UsbState.Current.PrepareFromTemporaryCopyAsync(disk.Disk))
        {
            Application.Current.Shutdown();
        }
    }

    private void OpenDownloads_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is UsbDiskView disk) UsbState.Current.OpenForm(disk.Disk, downloadOnly: true);
    }

    private async void UpdateVentoy_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UsbDiskView disk) return;
        var answer = MessageBox.Show(Window.GetWindow(this)!, disk.UpdateVentoyQuestion, "Actualizar Ventoy",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) await UsbState.Current.UpdateVentoyAsync(disk.Disk);
    }

    private async void Eject_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UsbDiskView disk) return;
        if (disk.HostsOverhaul) ((MainWindow)Window.GetWindow(this)!).CloseAndEjectUsb();
        else await UsbState.Current.EjectAsync(disk.Disk);
    }

    private void CloseForm_Click(object sender, RoutedEventArgs e) => UsbState.Current.CloseForm();

    private async void Prepare_Click(object sender, RoutedEventArgs e)
    {
        await UsbState.Current.PrepareAsync();

        // Los archivos que se guardaron del USB y no han vuelto todos siguen en el equipo.
        if (UsbState.Current.TakeKeptBackup() is var (diskName, folder))
        {
            var open = MessageBox.Show(Window.GetWindow(this)!,
                $"La preparación de {diskName} no ha terminado bien, o no todo lo que tenía ha vuelto a él (el registro lo explica). " +
                $"Lo que tenía sigue guardado en este equipo, en:\n\n{folder}\n\nSi falta algo en el USB, cópialo desde ahí y después " +
                "borra la carpeta. ¿Abrirla ahora?",
                "Archivos guardados", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
            if (open == MessageBoxResult.Yes) Explorer.OpenFolder(folder);
        }

        if (!UsbState.Current.CanReturnToUsb) return;

        // Desde la copia temporal: Overhaul ya ha vuelto al USB.
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            "Overhaul ya ha vuelto al USB, con sus ajustes, herramientas, registros e informes.\n\n" +
            "¿Abrirlo desde el USB? Esta ventana se cerrará y se borrará la copia temporal de este equipo.",
            "Volver al USB", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes) ReturnToUsb();
    }

    private void ReturnToUsb_Click(object sender, RoutedEventArgs e) => ReturnToUsb();

    private static void ReturnToUsb()
    {
        if (UsbState.Current.ReturnToUsb()) Application.Current.Shutdown();
    }
}
