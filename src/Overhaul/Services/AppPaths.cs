using System.IO;

namespace Overhaul.Services;

/// <summary>
/// Carpetas de trabajo, siempre relativas a la carpeta del ejecutable (en el USB, X:\Overhaul),
/// porque la letra del USB cambia en cada equipo.
/// </summary>
public static class AppPaths
{
    public static string Root { get; } = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public static string Config => Path.Combine(Root, "config");
    public static string Tools => Path.Combine(Root, "tools");
    public static string Logs => Path.Combine(Root, "logs");
    public static string Reports => Path.Combine(Root, "informes");
    public static string Backups => Path.Combine(Root, "backups");

    /// <summary>Devuelve la carpeta y la crea si no existe.</summary>
    public static string Ensure(string folder)
    {
        Directory.CreateDirectory(folder);
        return folder;
    }
}
