using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Overhaul.Services;

/// <summary>
/// Un archivo JSON con una sección por módulo (datos\ajustes.json y el equipo.json de cada equipo): cada módulo lee y
/// escribe solo la suya, con sus propias opciones de JSON. Se lee una vez y después se trabaja en memoria.
/// <para>
/// Las escrituras van de una en una y con SafeFile: un corte (el USB retirado a medias) no deja el archivo roto. Si aun así
/// está estropeado (no es JSON), se aparta como «&lt;nombre&gt;.dañado.json» y se empieza de cero, para que un archivo roto
/// no deje a Overhaul sin guardar nada más. Si solo está ocupado (un antivirus, una copia de seguridad) y no se puede
/// leer, no se da por vacío: leer lanza IOException y no se guarda nada en él hasta poder leerlo, para no borrar lo que
/// tiene.
/// </para>
/// <para>
/// Antes cada sección era un archivo suelto: la primera vez que se lee, <c>migrate</c> pasa lo de esos archivos a sus
/// secciones y devuelve qué archivos y carpetas viejos sobran, que se borran solo si lo nuevo se ha podido guardar.
/// </para>
/// </summary>
public sealed class JsonSections(string path, Func<JsonObject, IReadOnlyList<string>> migrate)
{
    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Tildes legibles en el archivo.
    };

    private readonly object _sync = new();
    private JsonObject? _root;

    public string FilePath => path;

    /// <summary>
    /// Una sección, o default si no la hay. Lanza JsonException si su contenido no encaja con <typeparamref name="T"/>, e
    /// IOException si el archivo no se puede leer ahora.
    /// </summary>
    public T? Read<T>(string section, JsonSerializerOptions? options = null)
    {
        lock (_sync)
        {
            return Root()[section] is { } node ? node.Deserialize<T>(options) : default;
        }
    }

    /// <summary>Sustituye una sección y guarda el archivo. Lanza si no se puede guardar.</summary>
    public void Write<T>(string section, T value, JsonSerializerOptions? options = null) =>
        Update(section, _ => JsonSerializer.SerializeToNode(value, options));

    /// <summary>
    /// Cambia una sección a partir de lo que tenga (null si no hay) y guarda el archivo; si <paramref name="change"/>
    /// devuelve null, la sección se quita. Lanza si no se puede guardar (o leer, para no pisar lo que tiene).
    /// </summary>
    public void Update(string section, Func<JsonNode?, JsonNode?> change)
    {
        lock (_sync)
        {
            var root = Root();
            var current = root[section];
            root.Remove(section); // Suelta el nodo de root, para poder cambiarlo y volver a ponerlo.
            JsonNode? updated;
            try
            {
                updated = change(current);
            }
            catch
            {
                // Que un cambio fallido no se lleve la sección: el siguiente guardado la borraría del archivo.
                if (current is not null) root[section] = current;
                throw;
            }
            if (updated is not null) root[section] = updated;
            Save(root);
        }
    }

    /// <summary>Lee el archivo (y pasa los archivos sueltos de antes) si aún no se ha leído.</summary>
    public void Load()
    {
        lock (_sync) Root();
    }

    /// <summary>El archivo en memoria; si no se puede leer ahora, lanza (y se vuelve a probar la próxima vez).</summary>
    private JsonObject Root()
    {
        if (_root is not null) return _root;
        var root = ReadFile();
        MigrateOldFiles(root);
        return _root = root;
    }

    private JsonObject ReadFile()
    {
        if (!File.Exists(path)) return [];
        string text;
        try
        {
            text = SafeFile.Retry(() => File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"No se puede leer {path} ahora ({ex.Message}): no se guarda nada en él hasta poder leerlo.");
            throw new IOException($"No se puede leer {Path.GetFileName(path)}: {ex.Message}", ex);
        }
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? throw new JsonException("no es un objeto JSON");
        }
        catch (JsonException ex)
        {
            var damaged = Path.ChangeExtension(path, ".dañado.json");
            Log.Warning($"No se puede leer {path} ({ex.Message}): se aparta como {Path.GetFileName(damaged)} y se empieza de cero.");
            try
            {
                File.Move(path, damaged, overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido apartar {path}: {moveEx.Message}");
            }
            return [];
        }
    }

    private void Save(JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SafeFile.WriteAllText(path, root.ToJsonString(FileJson), new UTF8Encoding(false));
    }

    private void MigrateOldFiles(JsonObject root)
    {
        IReadOnlyList<string> old;
        try
        {
            old = migrate(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se han podido leer los archivos antiguos de {Path.GetFileName(path)}: {ex.Message}");
            return;
        }
        if (old.Count == 0) return;

        // Primero se guarda lo nuevo; solo si se ha podido, se borra lo viejo.
        try
        {
            Save(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se han podido pasar los archivos antiguos a {path}: {ex.Message}");
            return;
        }
        foreach (var item in old)
        {
            try
            {
                if (Directory.Exists(item)) Directory.Delete(item, recursive: true);
                else File.Delete(item);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido borrar {item}: {ex.Message}");
            }
        }
        Log.Debug($"Los archivos sueltos de antes ({old.Count}) se han pasado a {path}.");
    }

    /// <summary>
    /// Para <c>migrate</c>: pasa cada archivo viejo que exista a su sección (si la sección aún no está) y lo apunta para
    /// borrarlo. Uno dañado también se borra: ya no sirve.
    /// </summary>
    public static void MoveOldFiles(JsonObject root, IEnumerable<(string Section, string File)> files, List<string> old)
    {
        foreach (var (section, file) in files)
        {
            if (!File.Exists(file)) continue;
            if (root[section] is null && ReadOld(file) is { } node) root[section] = node;
            old.Add(file);
        }
    }

    /// <summary>Un archivo JSON viejo, o null si está dañado.</summary>
    public static JsonNode? ReadOld(string file)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(file));
        }
        catch (JsonException ex)
        {
            Log.Debug($"{file} está dañado, no se pasa: {ex.Message}");
            return null;
        }
    }
}
