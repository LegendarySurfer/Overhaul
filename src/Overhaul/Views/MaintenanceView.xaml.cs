using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Overhaul.Services;
using Overhaul.Services.Maintenance;

namespace Overhaul.Views;

public partial class MaintenanceView : UserControl
{
    public MaintenanceView()
    {
        InitializeComponent();
        TabRequest.Apply(this);
        StartupState.Current.ConfirmDisable = item => MessageBox.Show(Window.GetWindow(this),
            $"{item.Description}\n\n«{item.Name}» es mejor dejarlo activado. ¿Desactivarlo igualmente? Lo puedes volver a activar cuando quieras.",
            "Programas al iniciar", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        var state = WindowsAppsState.Current;
        var names = state.SelectedNames;
        if (names.Count == 0) return;
        var list = string.Join("\n", names.Take(12).Select(name => $"   • {name}")) + (names.Count > 12 ? $"\n   … y {names.Count - 12} más" : "");
        var whom = state.IsAdministrator
            ? "Se quitan para todos los usuarios del equipo y no volverán con las actualizaciones de Windows."
            : "Sin permisos de administrador solo se quitan para tu usuario.";
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"{list}\n\n{whom} Si echas alguna de menos, casi todas se pueden volver a instalar desde la Microsoft Store " +
            "(las retiradas por Microsoft, no).\n\n" +
            $"¿Quitar {(names.Count == 1 ? "esta app" : $"estas {names.Count} apps")}?",
            "Quitar apps de Windows", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) await state.RemoveAsync();
    }

    private async void BlockSuggestions_Click(object sender, RoutedEventArgs e) => await WindowsAppsState.Current.BlockSuggestionsAsync();

    private void SelectRecommended_Click(object sender, RoutedEventArgs e) => WindowsAppsState.Current.SelectRecommended();

    private void SelectNone_Click(object sender, RoutedEventArgs e) => WindowsAppsState.Current.SelectNone();

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await WindowsAppsState.Current.ScanAsync(force: true);

    /// <summary>Pulsar la descripción de una app hace lo mismo que pulsar su casilla.</summary>
    private void AppDescription_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WindowsAppItem item } && TaskManager.Current.IsIdle) item.IsChecked = !item.IsChecked;
    }

    // ---- Reparar Windows ----

    private void RepairTab_Checked(object sender, RoutedEventArgs e) => RepairState.Current.LoadLastRun();

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        var state = RepairState.Current;
        state.CheckRestart();
        if (state.RestartPending)
        {
            // Con un reinicio pendiente SFC no puede reparar y DISM suele fallar: lo que se propone es reiniciar primero.
            var choice = MessageBox.Show(Window.GetWindow(this),
                "Windows tiene cambios a medio instalar que esperan un reinicio. Hasta que reinicies, SFC no puede reparar y DISM " +
                "suele fallar, así que lo mejor es reiniciar ahora y reparar después.\n\n" +
                "   • Sí: reiniciar ahora (guarda antes lo que tengas abierto en otros programas).\n" +
                "   • No: reparar igualmente (de 10 a 30 minutos, y puede no terminar).\n" +
                "   • Cancelar: no hacer nada.\n\n¿Reiniciar el equipo ahora?",
                "Reparar Windows", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (choice == MessageBoxResult.Yes) RestartPrompt.Restart(RestartReason);
            if (choice != MessageBoxResult.No) return;
        }
        else
        {
            var answer = MessageBox.Show(Window.GetWindow(this),
                "Se comprobarán y repararán los archivos de Windows con DISM y SFC. Tarda de 10 a 30 minutos y puedes seguir " +
                "usando el equipo mientras tanto; tus programas y tus archivos no se tocan.\n\n¿Reparar Windows ahora?",
                "Reparar Windows", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (answer != MessageBoxResult.Yes) return;
        }
        await state.RepairAsync();
    }

    private const string RestartReason = "para terminar los cambios pendientes de Windows";

    private void Restart_Click(object sender, RoutedEventArgs e) => RestartPrompt.Ask(this, RestartReason);

    // ---- Reparar discos ----

    /// <summary>Al abrir la pestaña solo se lee lo guardado (para el aviso de reinicio pendiente); los discos, al revisar.</summary>
    private async void DisksTab_Checked(object sender, RoutedEventArgs e) => await DiskCheckState.Current.ShowSavedAsync();

    private async void ScanDisks_Click(object sender, RoutedEventArgs e) => await DiskCheckState.Current.ScanAsync();

    private async void ScanDisk_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DiskCheckItem item) await DiskCheckState.Current.ScanAsync(item);
    }

    private async void RepairDisk_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DiskCheckItem item) return;
        var letter = $"{item.Volume.Letter}:";
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"{letter} tiene errores. Para repararlos, Windows lo revisará la próxima vez que reinicies el equipo, antes de arrancar, " +
            "cuando no hay nada abierto en él. Puede tardar unos minutos (más en discos duros grandes): no apagues el equipo mientras tanto.\n\n" +
            $"¿Dejar {letter} preparado para repararlo al reiniciar?",
            "Reparar el disco", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes) await DiskCheckState.Current.ScheduleRepairAsync(item);
    }

    private void RestartForDisks_Click(object sender, RoutedEventArgs e) => RestartPrompt.Ask(this, "para revisar y reparar los discos");

    // ---- Programas al iniciar ----

    private async void Rescan_Startup_Click(object sender, RoutedEventArgs e) => await StartupState.Current.ScanAsync(force: true);

    private async void RemoveStartup_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not StartupItem item) return;
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"{item.BrokenText}\n\n¿Quitar la entrada de «{item.Name}»?",
            "Programas al iniciar", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes) await StartupState.Current.RemoveAsync(item);
    }

    // ---- Liberar espacio ----

    private void SpaceTab_Checked(object sender, RoutedEventArgs e) => FreeSpaceState.Current.ShowDrive();

    private async void Rescan_Space_Click(object sender, RoutedEventArgs e) => await FreeSpaceState.Current.ScanAsync();

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        var state = FreeSpaceState.Current;
        var items = state.Selected;
        if (items.Count == 0) return;
        var list = string.Join("\n", items.Select(i => $"   • {i.Name} ({FreeSpaceState.FormatSize(i.Bytes)})"));
        var warnings = string.Join("\n", items.Select(i => i.Warning).OfType<string>().Select(w => $"   ⚠ {w}"));
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"{list}\n\n" + (warnings.Length > 0 ? $"{warnings}\n\n" : "") +
            $"Lo borrado no va a la papelera. ¿Liberar hasta {FreeSpaceState.FormatSize(state.SelectedBytes)}?",
            "Liberar espacio", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) await state.CleanAsync();
    }
}
