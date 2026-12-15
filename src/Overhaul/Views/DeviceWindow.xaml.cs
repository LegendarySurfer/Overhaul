using System.ComponentModel;
using System.Windows;
using Overhaul.Services;
using Overhaul.Services.Network;

namespace Overhaul.Views;

/// <summary>La ficha de un aparato de la red: todo lo que se sabe de él y, si se pide, todos sus puertos abiertos.</summary>
public partial class DeviceWindow : Window
{
    private readonly DeviceSheet _sheet;

    public DeviceWindow(DeviceView device)
    {
        InitializeComponent();
        _sheet = new DeviceSheet(device);
        DataContext = _sheet;
        _sheet.PropertyChanged += Sheet_PropertyChanged;
        Closed += (_, _) => _sheet.Close();
    }

    private void Sheet_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceSheet.Ports)) PortsBox.Text = string.Join("\n", _sheet.Ports);
    }

    private async void ScanPorts_Click(object sender, RoutedEventArgs e) => await _sheet.ScanPortsAsync();

    private void OpenWeb_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DeviceService { IsWeb: true } service) Explorer.OpenUrl(service.Url);
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => ClipboardText.Copy(_sheet.AllText);

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
