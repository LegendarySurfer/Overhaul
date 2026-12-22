using System.IO;
using Overhaul.Services.Apps;
using Overhaul.Services.Drivers;
using Overhaul.Services.Sheet;
using Overhaul.Services.Usb;

namespace Overhaul.Services;

/// <summary>
/// Al arrancar, en segundo plano: lo que las versiones anteriores guardaban en datos con más archivos y carpetas pasa al
/// formato de ahora de una vez, también lo de los otros equipos que hay en el USB, sin esperar a que se use cada sección.
/// (Los ajustes, el equipo.json y el registro de este equipo ya se pasan al leerlos, al arrancar: aquí solo su ficha.)
/// </summary>
internal static class OldDataCleanup
{
    public static void Run(string thisMachine)
    {
        IEnumerable<string> folders;
        try
        {
            folders = Directory.Exists(AppPaths.Machines) ? Directory.EnumerateDirectories(AppPaths.Machines).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido mirar la carpeta de los equipos: {ex.Message}");
            folders = [];
        }
        // Uno a uno: si falla uno, los demás se pasan igual.
        foreach (var folder in folders)
        {
            var machineId = Path.GetFileName(folder);
            Try($"lo del equipo {machineId}", () =>
            {
                if (!machineId.Equals(thisMachine, StringComparison.OrdinalIgnoreCase))
                {
                    Log.MigrateOldLogs(folder);
                    MachineData.Migrate(machineId);
                }
                SheetReport.MigrateOldReports(folder);
            });
        }
        Try("los logos", AppIcons.DeleteConvertedWebp);
        Try("HP Image Assistant", HpImageAssistant.MigrateOldFolder);
        Try("Ventoy", VentoyDownloads.MigrateOldFolder);
    }

    private static void Try(string what, Action migrate)
    {
        try
        {
            migrate();
        }
        catch (Exception ex)
        {
            // En segundo plano nadie espera esta tarea: lo que falle se apunta aquí y no se pierde.
            Log.Debug($"No se ha podido pasar al formato nuevo {what}: {ex}");
        }
    }
}
