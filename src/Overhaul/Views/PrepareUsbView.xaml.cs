using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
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

    private void OpenForm_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is UsbDiskView disk) UsbState.Current.OpenForm(disk.Disk);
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

    private void CloseForm_Click(object sender, RoutedEventArgs e) => UsbState.Current.CloseForm();

    private async void Prepare_Click(object sender, RoutedEventArgs e) => await UsbState.Current.PrepareAsync();
}
