using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Overhaul.Services.Iot;
using Overhaul.Services.Serial;

namespace Overhaul.Views;

/// <summary>
/// Red e IoT › Grabar placas: un firmware en un ESP32 o ESP8266 (con esptool) y MicroPython en una Raspberry Pi Pico.
/// Mientras se ve, las placas y la Pico se buscan solas al enchufar algo (como en Placas USB); esptool solo se usa al
/// pulsar un botón.
/// </summary>
public partial class FlashView : UserControl
{
    public FlashView()
    {
        InitializeComponent();
        IsVisibleChanged += OnIsVisibleChanged;
        Unloaded += (_, _) => BoardsState.Current.SetShown(this, false);
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        BoardsState.Current.SetShown(this, IsVisible);
        if (!IsVisible) return;
        PicoFlashState.Current.Refresh();
        await BoardsState.Current.RefreshAsync();
        EspFlashState.Current.OnShown();
    }

    private async void EspDetect_Click(object sender, RoutedEventArgs e) => await EspFlashState.Current.DetectAsync();

    private async void EspFlash_Click(object sender, RoutedEventArgs e) => await EspFlashState.Current.FlashAsync();

    private void EspChooseFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Elige el firmware", Filter = "Firmware de ESP32 (*.bin)|*.bin|Todos los archivos|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) EspFlashState.Current.CustomFile = dialog.FileName;
    }

    private async void PicoFlash_Click(object sender, RoutedEventArgs e) => await PicoFlashState.Current.FlashAsync();

    private void PicoChooseFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Elige el programa para la Pico", Filter = "Programa de Pico (*.uf2)|*.uf2" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) PicoFlashState.Current.CustomFile = dialog.FileName;
    }
}
