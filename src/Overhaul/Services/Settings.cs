using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Overhaul.Services;

/// <summary>
/// Las preferencias y lo que recuerda cada módulo, en un único archivo junto al programa: datos\ajustes.json (ver
/// JsonSections), con una sección por módulo. Viaja con el USB. Antes era la carpeta datos\ajustes, con un archivo por
/// módulo: la primera vez se pasan aquí y se borra la carpeta.
/// </summary>
public static class Settings
{
    /// <summary>Las preferencias de Ajustes (Preferences).</summary>
    public const string General = "general";
    public const string Apps = "apps";
    public const string WindowsApps = "apps-de-windows";
    public const string FreeSpace = "liberar-espacio";
    public const string Network = "red";
    public const string Kindles = "kindles";
    public const string KindleVersions = "kindle-versiones";
    public const string Updates = "actualizaciones";
    /// <summary>Lo que se deja puesto al grabar una Raspberry Pi (nunca las contraseñas).</summary>
    public const string Raspberry = "raspberry-pi";

    /// <summary>El archivo de cada sección en la carpeta de antes.</summary>
    private static readonly (string Section, string File)[] OldFiles =
    [
        (General, "ajustes.json"), (Apps, "apps.json"), (WindowsApps, "apps-de-windows.json"), (FreeSpace, "liberar-espacio.json"),
        (Network, "red.json"), (Kindles, "kindles.json"), (KindleVersions, "kindle-versiones.json"), (Updates, "actualizaciones.json"),
    ];

    private static readonly JsonSections Sections = new(Path.Combine(AppPaths.Data, "ajustes.json"), MigrateOldFiles);

    public static string FilePath => Sections.FilePath;

    /// <summary>Una sección, o default si no la hay. Lanza si su contenido no encaja con <typeparamref name="T"/>.</summary>
    public static T? Read<T>(string section, JsonSerializerOptions? options = null) => Sections.Read<T>(section, options);

    /// <summary>Sustituye una sección y guarda el archivo. Lanza si no se puede guardar.</summary>
    public static void Write<T>(string section, T value, JsonSerializerOptions? options = null) => Sections.Write(section, value, options);

    private static List<string> MigrateOldFiles(JsonObject root)
    {
        var old = new List<string>();
        var folder = AppPaths.OldSettings;
        if (!Directory.Exists(folder)) return old;
        JsonSections.MoveOldFiles(root, OldFiles.Select(f => (f.Section, Path.Combine(folder, f.File))), old);

        // La carpeta se borra entera si no queda nada más que esos archivos (y el .part de alguno que se guardó a medias).
        var known = OldFiles.Select(f => f.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rest = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName)
            .Where(name => !known.Contains(name!) && !name!.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (rest.Count == 0) old.Add(folder);
        else Log.Debug($"En {folder} quedan archivos que no son de Overhaul ({string.Join(", ", rest)}): la carpeta se queda.");
        return old;
    }
}
