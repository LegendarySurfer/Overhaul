using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Health;

namespace Overhaul.Views;

public partial class EquipmentView : UserControl
{
    public EquipmentView()
    {
        InitializeComponent();
    }

    private async void CheckHealth_Click(object sender, RoutedEventArgs e) => await HealthState.Current.RunAsync();

    /// <summary>Abre el Diagnóstico de memoria de Windows, que pregunta si reiniciar ahora o en el próximo arranque.</summary>
    private void MemoryTest_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("mdsched.exe") { UseShellExecute = true })?.Dispose();
            Log.Info("Abierto el Diagnóstico de memoria de Windows.");
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido abrir el Diagnóstico de memoria de Windows", ex);
        }
    }
}
