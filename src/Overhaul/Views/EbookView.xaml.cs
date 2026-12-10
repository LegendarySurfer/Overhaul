using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Overhaul.Services.Ebook;

namespace Overhaul.Views;

public partial class EbookView : UserControl
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevNodesChanged = 0x0007; // Los lectores MTP (Kindle de 2024 en adelante) no traen unidad: solo avisan así.

    // Al conectar un lector llegan varios avisos seguidos: se espera un momento y se busca una sola vez.
    private readonly DispatcherTimer _deviceChanged = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private HwndSource? _window;

    private static EbookState State => EbookState.Current;

    public EbookView()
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
        await State.OpenAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _window?.RemoveHook(WindowMessage);
        _window = null;
        _deviceChanged.Stop();
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmDeviceChange && (wParam == DbtDeviceArrival || wParam == DbtDeviceRemoveComplete || wParam == DbtDevNodesChanged))
        {
            _deviceChanged.Stop();
            _deviceChanged.Start();
        }
        return IntPtr.Zero;
    }

    private async void DeviceChanged_Tick(object? sender, EventArgs e)
    {
        _deviceChanged.Stop();
        await State.RefreshReadersAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await State.RefreshReadersAsync(reloadLibrary: true);

    private async void Eject_Click(object sender, RoutedEventArgs e) => await State.EjectAsync();

    // ---- Añadir libros ----

    private void DropZone_DragEnter(object sender, DragEventArgs e)
    {
        var files = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        if (files) DropZone.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        e.Handled = true;
    }

    private void DropZone_DragLeave(object sender, DragEventArgs e) => DropZone.Background = System.Windows.Media.Brushes.Transparent;

    private void DropZone_Drop(object sender, DragEventArgs e)
    {
        DropZone.Background = System.Windows.Media.Brushes.Transparent;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) State.AddFiles(paths);
    }

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        var patterns = string.Join(';', BookSources.Extensions.Select(x => "*" + x));
        var dialog = new OpenFileDialog
        {
            Title = "Elegir libros",
            Multiselect = true,
            Filter = $"Libros y documentos ({string.Join(", ", BookSources.Extensions.Select(x => x.TrimStart('.').ToUpperInvariant()).Distinct())})|{patterns}|Todos los archivos|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) State.AddFiles(dialog.FileNames);
    }

    private void RemovePending_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PendingBook pending) State.RemovePending(pending);
    }

    private void ClearFinished_Click(object sender, RoutedEventArgs e) => State.ClearFinished();

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (State.HasReader)
        {
            await State.SendAsync();
            return;
        }
        // Sin lector: se guardan en una carpeta del equipo.
        var dialog = new OpenFolderDialog
        {
            Title = "Carpeta donde guardar los libros convertidos",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true && Directory.Exists(dialog.FolderName)) await State.SaveToFolderAsync(dialog.FolderName);
    }

    // ---- Espacio ----

    private async void AnalyzeSpace_Click(object sender, RoutedEventArgs e) => await State.AnalyzeSpaceAsync();

    private void CloseSpace_Click(object sender, RoutedEventArgs e) => State.CloseSpace();

    private async void DeleteSpace_Click(object sender, RoutedEventArgs e)
    {
        var (count, size, hasBooks, warnings) = State.SpaceSelection;
        if (count == 0) return;
        var what = count == 1 ? "1 elemento" : $"{count} elementos";
        var message = $"¿Borrar {what} del {State.ReaderTitle}? Se liberan {ReaderBook.FormatSize(size)}." +
                      (hasBooks ? "\n\nLos libros se borran con sus notas y subrayados." : "") +
                      (warnings.Count > 0 ? "\n\n" + string.Join("\n", warnings.Select(w => "• " + w)) : "") +
                      "\n\nNo se puede deshacer.";
        var answer = MessageBox.Show(Window.GetWindow(this)!, message, "Liberar espacio", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) await State.DeleteSpaceAsync();
    }

    // ---- Actualizar el Kindle ----

    private void ChangeModel_Click(object sender, RoutedEventArgs e) => State.ChangeModel();

    private async void RetryFirmware_Click(object sender, RoutedEventArgs e) => await State.CheckFirmwareAsync();

    // Elegido otro modelo, ya se ha cerrado al cambiar; si se cerró sin cambiar nada, se esconde la lista.
    private void ModelPicker_DropDownClosed(object? sender, EventArgs e) => State.HideModelPicker();

    private async void InstallFirmware_Click(object sender, RoutedEventArgs e)
    {
        if (State.AvailableUpdate is not { } update) return;
        var size = update.Size > 0 ? $" ({ReaderBook.FormatSize(update.Size)})" : "";
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"Se descarga de Amazon la actualización oficial {update.Version} para el {update.Model.Name}{size} y se copia a la raíz del Kindle " +
            "(quitando antes las actualizaciones viejas que haya ahí).\n\nNo se instala sola: después la instalas desde el propio Kindle, " +
            "con los pasos que salen aquí.\n\n¿Seguir?",
            "Actualizar el Kindle", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes) await State.InstallFirmwareAsync();
    }

    // ---- Biblioteca ----

    private async void RepairCovers_Click(object sender, RoutedEventArgs e) => await State.RepairCoversAsync();

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ReaderBook book) return;
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"¿Borrar «{book.Title}» del {State.ReaderTitle}?\n\nSe borran el libro y sus notas y subrayados ({book.File.Path.Replace('/', '\\')}). No se puede deshacer.",
            "Borrar libro", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) await State.DeleteAsync(book);
    }

    // Con el teclado: Supr en un libro (o en su botón de borrar) hace lo mismo que el botón, con la misma pregunta.
    private void Book_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Delete || !Services.TaskManager.Current.IsIdle) return;
        e.Handled = true;
        Delete_Click(sender, e);
    }
}
