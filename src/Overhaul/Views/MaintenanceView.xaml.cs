using System.Windows;
using System.Windows.Controls;
using Overhaul.Services.Maintenance;

namespace Overhaul.Views;

public partial class MaintenanceView : UserControl
{
    public MaintenanceView()
    {
        InitializeComponent();
        Loaded += async (_, _) => await WindowsAppsState.Current.ScanAsync();
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        var state = WindowsAppsState.Current;
        var names = state.SelectedNames;
        if (names.Count == 0) return;
        var list = string.Join("\n", names.Take(12).Select(name => $"   • {name}")) + (names.Count > 12 ? $"\n   … y {names.Count - 12} más" : "");
        var whom = state.IsAdministrator
            ? "Se quitan para todos los usuarios del equipo y Windows no las volverá a instalar."
            : "Sin permisos de administrador solo se quitan para tu usuario.";
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"{list}\n\n{whom} Si echas alguna de menos, se puede volver a instalar desde la Microsoft Store.\n\n" +
            $"¿Quitar {(names.Count == 1 ? "esta app" : $"estas {names.Count} apps")}?",
            "Quitar apps de Windows", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) await state.RemoveAsync();
    }

    private async void BlockSuggestions_Click(object sender, RoutedEventArgs e) => await WindowsAppsState.Current.BlockSuggestionsAsync();

    private void SelectRecommended_Click(object sender, RoutedEventArgs e) => WindowsAppsState.Current.SelectRecommended();

    private void SelectNone_Click(object sender, RoutedEventArgs e) => WindowsAppsState.Current.SelectNone();

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await WindowsAppsState.Current.ScanAsync(force: true);
}
