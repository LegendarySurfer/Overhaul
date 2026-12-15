using System.IO;
using Overhaul.Services.Apps;
using Overhaul.Services.Drivers;
using Overhaul.Services.Sheet;
using Overhaul.Services.Usb;

namespace Overhaul.Services;

/// <summary>
/// Al arrancar, en segundo plano: lo que las versiones anteriores guardaban en datos con más archivos y carpetas pasa al
/// formato de ahora de una vez, también lo de los otros equipos que hay en el USB, sin esperar a que se use cada sección.
/// (Los ajustes, el equipo.json y el registro de este equipo ya se pasan al leerlos, al arrancar.)
/// </summary>
internal static class OldDataCleanup
{
    public static void Run()
    {
        Try("los registros, el historial y las fichas de cada equipo", () =>
        {
            if (!Directory.Exists(AppPaths.Machines)) return;
            foreach (var folder in Directory.EnumerateDirectories(AppPaths.Machines))
            {
                var machineId = Path.GetFileName(folder);
                Log.MigrateOldLogs(folder);
                MachineData.Migrate(machineId);
                SheetReport.MigrateOldReports(folder);
            }
        });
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido pasar al formato nuevo {what}: {ex.Message}");
        }
    }
}
