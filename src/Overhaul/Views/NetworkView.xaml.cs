using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Overhaul.Services;
using Overhaul.Services.Network;

namespace Overhaul.Views;

public partial class NetworkView : UserControl
{
    public NetworkView()
    {
        InitializeComponent();
        Loaded += (_, _) => NetworkState.Current.LoadNetworks();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await NetworkState.Current.ScanAsync();

    private static DeviceView? DeviceOf(object sender) => (sender as FrameworkElement)?.DataContext as DeviceView;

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

    private void CopyIp_Click(object sender, RoutedEventArgs e) => Copy(DeviceOf(sender)?.Ip);

    private void CopyMac_Click(object sender, RoutedEventArgs e) => Copy(DeviceOf(sender)?.Mac);

    private static void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text) || text == "—") return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido copiar al portapapeles: {ex.Message}");
        }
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
