using System.Diagnostics;
using System.IO;

namespace Overhaul.Services;

public static class Explorer
{
    /// <summary>Abre la carpeta de logs con el log de esta sesión seleccionado.</summary>
    public static void ShowLogs()
    {
        try
        {
            var startInfo = Log.FilePath is { } file && File.Exists(file)
                ? new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"")
                : new ProcessStartInfo(AppPaths.Ensure(AppPaths.Logs)) { UseShellExecute = true };
            Process.Start(startInfo)?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir la carpeta de logs: {ex.Message}");
        }
    }
}
