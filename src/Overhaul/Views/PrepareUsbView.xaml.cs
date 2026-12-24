using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Usb;

namespace Overhaul.Views;

/// <summary>
/// Preparar USB (en Ajustes). La lista de USB se pone al día sola: la ventana avisa a UsbState al conectar o quitar uno
/// (ver MainWindow).
/// </summary>
public partial class PrepareUsbView : UserControl
{
    public PrepareUsbView()
    {
        InitializeComponent();
        Loaded += async (_, _) => await UsbState.Current.OpenAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await UsbState.Current.RefreshDisksAsync();

    private async void Download_Click(object sender, RoutedEventArgs e) => await UsbState.Current.DownloadAsync();

    private async void CheckLatest_Click(object sender, RoutedEventArgs e) => await UsbState.Current.CheckLatestAsync();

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
            $"Se copiará con todos sus datos (ajustes, equipos y descargas) a {TemporaryCopy.Folder} y se abrirá desde " +
            "ahí, con este USB ya elegido; esta ventana se cerrará. Al terminar, Overhaul vuelve al USB con todos sus datos y la " +
            "copia del equipo se borra.\n\n¿Continuar?",
            "Preparar este USB", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes && await UsbState.Current.PrepareFromTemporaryCopyAsync(disk.Disk))
        {
            TaskManager.Current.Freeze(); // Que no empiece nada mientras se cierra.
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
            "Overhaul ya ha vuelto al USB con todos sus datos (ajustes, equipos y descargas).\n\n" +
            "¿Abrirlo desde el USB? Esta ventana se cerrará y se borrará la copia temporal de este equipo.",
            "Volver al USB", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes) ReturnToUsb();
    }

    private void ReturnToUsb_Click(object sender, RoutedEventArgs e) => ReturnToUsb();

    private static void ReturnToUsb()
    {
        if (TaskManager.Current.IsBusy)
        {
            MessageBox.Show(Application.Current.MainWindow!, "Hay una tarea en curso: espera a que termine (o cancélala) para volver al USB.",
                "Volver al USB", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        TaskManager.Current.Freeze(); // Que no empiece nada mientras se cierra.
        if (UsbState.Current.ReturnToUsb()) Application.Current.Shutdown();
        else TaskManager.Current.Unfreeze();
    }
}
