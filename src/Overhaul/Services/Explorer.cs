using System.Diagnostics;
using System.IO;

namespace Overhaul.Services;

public static class Explorer
{
    /// <summary>
    /// Abre una dirección web en el navegador. Se le pasa a explorer.exe, que la entrega al Explorador del usuario: así el
    /// navegador se abre normal y no como administrador, como Overhaul.
    /// </summary>
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            Log.Warning($"Dirección no válida: {url}");
            return;
        }
        try
        {
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{uri.AbsoluteUri}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir {url}: {ex.Message}");
        }
    }

    /// <summary>
    /// Abre algo que Windows sabe abrir por sí mismo: una página de Configuración (ms-settings:…), de la Microsoft Store
    /// (ms-windows-store:…) o una consola (devmgmt.msc). what es lo que se abre, para el aviso si falla.
    /// </summary>
    public static void OpenShell(string target, string what)
    {
        try
        {
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir {what}: {ex.Message}");
        }
    }

    /// <summary>Abre una carpeta en el Explorador.</summary>
    public static void OpenFolder(string folder)
    {
        try
        {
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir {folder}: {ex.Message}");
        }
    }

    /// <summary>Abre la carpeta de registros de este equipo con el log de esta sesión seleccionado.</summary>
    public static void ShowLogs()
    {
        try
        {
            WindowPin.LetOthersInFront();
            var startInfo = Log.FilePath is { } file && File.Exists(file)
                ? new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"")
                : new ProcessStartInfo(AppPaths.Ensure(AppPaths.Logs)) { UseShellExecute = true };
            Process.Start(startInfo)?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir la carpeta de registros: {ex.Message}");
        }
    }
}
