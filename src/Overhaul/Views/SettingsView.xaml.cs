using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;

namespace Overhaul.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private async void RunTest_Click(object sender, RoutedEventArgs e)
    {
        var fail = FailCheck.IsChecked == true;
        await TaskManager.Current.RunAsync("Tarea de prueba", context => SimulatedTask.RunAsync(context, seconds: 20, fail));
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Explorer.ShowLogs();
}
