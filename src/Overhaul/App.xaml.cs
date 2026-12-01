using System.Windows;
using Overhaul.Services;

namespace Overhaul;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Empezar a detectar el equipo mientras se abre la ventana.
        _ = MachineInfo.GetAsync();
    }
}
