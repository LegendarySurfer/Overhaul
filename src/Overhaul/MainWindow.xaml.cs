using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Overhaul.Services;

namespace Overhaul;

public partial class MainWindow : Window
{
    private bool _closeConfirmed;
    private bool _followLog = true;

    public MainWindow()
    {
        InitializeComponent();
        LogList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(LogList_ScrollChanged));
        Log.Entries.CollectionChanged += LogEntries_CollectionChanged;
        TaskManager.Current.PropertyChanged += TaskManager_PropertyChanged;
    }

    public void Navigate(Section section) => NavList.SelectedItem = section;

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Nunca dejar el menú sin sección seleccionada (Ctrl+clic la deselecciona).
        if (NavList.SelectedItem is null && e.RemovedItems.Count > 0)
        {
            NavList.SelectedItem = e.RemovedItems[0];
            return;
        }
        PageScroller?.ScrollToTop();
    }

    // ---- Tareas ----

    private void TaskManager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Al empezar una tarea se abre el registro para ver lo que va haciendo.
        if (e.PropertyName == nameof(TaskManager.IsBusy) && TaskManager.Current.IsBusy) LogToggle.IsChecked = true;
    }

    private void CancelTask_Click(object sender, RoutedEventArgs e) => TaskManager.Current.Cancel();

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        var tasks = TaskManager.Current;
        if (_closeConfirmed || !tasks.IsBusy) return;

        e.Cancel = true;
        if (!tasks.IsCancelling)
        {
            if (!tasks.IsCancellable)
            {
                MessageBox.Show(this, $"«{tasks.Title}» no se puede interrumpir. Espera a que termine para cerrar Overhaul.",
                    "Overhaul", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var answer = MessageBox.Show(this, $"Hay una tarea en curso: «{tasks.Title}».\n\n¿Quieres cancelarla y salir?",
                "Overhaul", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
            tasks.Cancel();
        }

        await tasks.WhenIdleAsync();
        _closeConfirmed = true;

        // Si la tarea ya había terminado, seguimos dentro del evento Closing y WPF no deja llamar a Close():
        // se cierra un instante después, fuera del evento.
        _ = Dispatcher.InvokeAsync(Close);
    }

    // ---- Registro ----

    // El registro sigue la última línea, salvo que el usuario suba para leer algo anterior;
    // al volver abajo del todo, lo sigue otra vez.
    private void LogList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var userScrolled = e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0;
        if (userScrolled && e.OriginalSource is ScrollViewer viewer)
        {
            _followLog = viewer.VerticalOffset >= viewer.ScrollableHeight - 0.5;
        }
    }

    private void LogEntries_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _followLog && LogList.Items.Count > 0)
        {
            LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Explorer.ShowLogs();

    private void CopyLog_CanExecute(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = LogList.SelectedItems.Count > 0;

    private void CopyLog_Executed(object sender, ExecutedRoutedEventArgs e) => CopyToClipboard(SelectedLogEntries());

    private void CopySelectedLog_Click(object sender, RoutedEventArgs e) => CopyToClipboard(SelectedLogEntries());

    private void CopyAllLog_Click(object sender, RoutedEventArgs e) => CopyToClipboard(Log.Entries);

    private IEnumerable<LogEntry> SelectedLogEntries() =>
        LogList.SelectedItems.Cast<LogEntry>().OrderBy(Log.Entries.IndexOf);

    private static void CopyToClipboard(IEnumerable<LogEntry> entries)
    {
        var text = string.Join(Environment.NewLine, entries.Select(entry => entry.ToString()));
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido copiar al portapapeles: {ex.Message}");
        }
    }
}
