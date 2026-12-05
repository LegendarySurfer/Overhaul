using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Overhaul.Services.Drivers;

/// <summary>Qué es cada actualización del fabricante: decide si sale marcada y con qué aviso.</summary>
public enum OemKind { Driver, Bios, Firmware, Software, Other }

/// <summary>
/// Una actualización que la herramienta del fabricante ofrece para este equipo.
/// Id: lo que entiende la herramienta (el número de SoftPaq en HP, el tipo de paquete en Lenovo…).
/// Installed: la versión que tiene ahora el equipo, si la herramienta la dice. Note: una explicación para mostrar debajo.
/// </summary>
public sealed record OemUpdate(string Id, string Name, OemKind Kind, string Version, string Installed, string Importance,
    DateTime? Date, long? Size, string Note = "");

/// <summary>
/// Lee los informes que dejan las herramientas de los fabricantes con lo que tienen para el equipo. Su formato no está
/// documentado (y puede cambiar de una versión a otra), así que no se depende de dónde está cada dato: se buscan las
/// entradas que tienen pinta de actualización (un número de SoftPaq en HP, un elemento «update» en Dell) y de ellas, y de
/// lo que las rodea, se sacan el nombre, la versión, el tipo…
/// </summary>
internal static partial class OemReports
{
    /// <summary>Un elemento del informe, sea JSON o XML: sus valores sencillos (texto) y lo que lleva dentro.</summary>
    private sealed record Node(string Name, Dictionary<string, string> Values, List<Node> Children);

    // ---- HP Image Assistant ----

    /// <summary>
    /// Las recomendaciones del informe que deja HP Image Assistant en su carpeta (/ReportFolder), en JSON o en XML.
    /// Null si no hay ningún informe que se pueda leer.
    /// </summary>
    public static List<OemUpdate>? ReadHpImageAssistant(string folder)
    {
        var roots = ReadAll(folder);
        if (roots.Count == 0) return null;
        var updates = new Dictionary<string, OemUpdate>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            Visit(root, [], (node, ancestors) =>
            {
                if (SoftPaqId(node) is not { } id) return;
                var values = Gather(node, ancestors);
                var update = new OemUpdate(id,
                    Pick(values, "Name", "Title", "SoftPaqName", "Description") is { Length: > 0 } name ? name : id,
                    KindOf(Pick(values, "Type", "Category", "SoftPaqCategory"), Pick(values, "TargetComponent"), ancestors),
                    Pick(values, "ReferenceVersion", "Version", "SoftPaqVersion"),
                    Pick(values, "TargetVersion", "InstalledVersion", "CurrentVersion"),
                    Pick(values, "RecommendationValue", "Selection", "Severity", "Criticality"),
                    DateOf(Pick(values, "ReleaseDate", "DateReleased", "Date")),
                    SizeOf(Pick(values, "Size", "FileSize")));
                // La misma SoftPaq puede salir varias veces (en la recomendación y en su solución): vale la más completa.
                if (!updates.TryGetValue(id, out var known) || Score(update) > Score(known)) updates[id] = update;
            });
        }
        return updates.Values.ToList();
    }

    /// <summary>«sp123456» si el elemento es una SoftPaq (tiene su número), o null.</summary>
    private static string? SoftPaqId(Node node)
    {
        foreach (var key in new[] { "SoftPaqId", "SoftPaqNumber", "Id", "Number" })
        {
            if (!node.Values.TryGetValue(key, out var value)) continue;
            var match = SoftPaqNumber().Match(value.Trim());
            // Con la clave «SoftPaqId» basta el número; con «Id» o «Number», que son genéricas, tiene que llevar «sp».
            if (match.Success && (match.Groups["sp"].Success || key.StartsWith("SoftPaq", StringComparison.OrdinalIgnoreCase)))
            {
                return "sp" + match.Groups["number"].Value;
            }
        }
        return null;
    }

    /// <summary>El número de una SoftPaq sin «sp», como lo pide HP Image Assistant en /SPList.</summary>
    public static string SoftPaqNumber(string id) => id.StartsWith("sp", StringComparison.OrdinalIgnoreCase) ? id[2..] : id;

    [GeneratedRegex(@"^(?<sp>sp)?(?<number>\d{4,7})$", RegexOptions.IgnoreCase)]
    private static partial Regex SoftPaqNumber();

    // ---- Dell Command | Update ----

    /// <summary>
    /// Las actualizaciones del informe de «dcu-cli /scan -report=carpeta» (DCUApplicableUpdates.xml). Null si no hay
    /// ningún informe que se pueda leer.
    /// </summary>
    public static List<OemUpdate>? ReadDellCommandUpdate(string folder)
    {
        var roots = ReadAll(folder, json: false);
        if (roots.Count == 0) return null;
        var updates = new List<OemUpdate>();
        foreach (var root in roots)
        {
            Visit(root, [], (node, ancestors) =>
            {
                if (!node.Name.Equals("update", StringComparison.OrdinalIgnoreCase)) return;
                var name = Pick(node.Values, "name", "title", "description");
                if (name.Length == 0) return;
                var id = Pick(node.Values, "release", "releaseId", "id", "file") is { Length: > 0 } release ? release : name;
                updates.Add(new OemUpdate(id, name,
                    KindOf(Pick(node.Values, "type"), Pick(node.Values, "category"), ancestors),
                    Pick(node.Values, "version"),
                    Pick(node.Values, "installedVersion", "currentVersion"),
                    Pick(node.Values, "urgency", "criticality", "severity"),
                    DateOf(Pick(node.Values, "date", "releaseDate")),
                    SizeOf(Pick(node.Values, "size", "bytes"))));
            });
        }
        return updates;
    }

    /// <summary>El valor de -updateType de dcu-cli para cada tipo.</summary>
    public static string DellUpdateType(OemKind kind) => kind switch
    {
        OemKind.Bios => "bios",
        OemKind.Firmware => "firmware",
        OemKind.Driver => "driver",
        OemKind.Software => "application",
        _ => "others",
    };

    // ---- Leer los informes ----

    /// <summary>Los informes JSON (si json) y XML de la carpeta y sus subcarpetas que se pueden leer.</summary>
    private static List<Node> ReadAll(string folder, bool json = true)
    {
        var roots = new List<Node>();
        if (!Directory.Exists(folder)) return roots;
        foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            var extension = Path.GetExtension(file).ToLowerInvariant();
            try
            {
                if (extension == ".json" && json)
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(file),
                        new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    roots.Add(FromJson(Path.GetFileNameWithoutExtension(file), document.RootElement));
                }
                else if (extension == ".xml")
                {
                    roots.Add(FromXml(XDocument.Load(file).Root!));
                }
            }
            catch (Exception ex) when (ex is JsonException or System.Xml.XmlException or IOException or UnauthorizedAccessException or NullReferenceException)
            {
                Log.Debug($"No se ha podido leer el informe {file}: {ex.Message}");
            }
        }
        return roots;
    }

    private static Node FromJson(string name, JsonElement element)
    {
        var node = new Node(name, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    switch (property.Value.ValueKind)
                    {
                        case JsonValueKind.Object:
                            node.Children.Add(FromJson(property.Name, property.Value));
                            break;
                        case JsonValueKind.Array:
                            // Cada elemento de una lista se llama como la lista: «Recommendations», «Drivers»…
                            foreach (var item in property.Value.EnumerateArray())
                            {
                                if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array) node.Children.Add(FromJson(property.Name, item));
                            }
                            break;
                        case JsonValueKind.Null or JsonValueKind.Undefined:
                            break;
                        default:
                            node.Values[property.Name] = property.Value.ValueKind == JsonValueKind.String
                                ? property.Value.GetString() ?? ""
                                : property.Value.GetRawText();
                            break;
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array) node.Children.Add(FromJson(name, item));
                }
                break;
        }
        return node;
    }

    /// <summary>Los atributos y los elementos que solo llevan texto son valores; los que llevan otros elementos, hijos.</summary>
    private static Node FromXml(XElement element)
    {
        var node = new Node(element.Name.LocalName, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
        foreach (var attribute in element.Attributes()) node.Values[attribute.Name.LocalName] = attribute.Value;
        foreach (var child in element.Elements())
        {
            if (child.HasElements || child.HasAttributes) node.Children.Add(FromXml(child));
            if (!child.HasElements) node.Values.TryAdd(child.Name.LocalName, child.Value.Trim());
        }
        return node;
    }

    private static void Visit(Node node, List<Node> ancestors, Action<Node, List<Node>> action)
    {
        action(node, ancestors);
        ancestors.Add(node);
        foreach (var child in node.Children) Visit(child, ancestors, action);
        ancestors.RemoveAt(ancestors.Count - 1);
    }

    /// <summary>
    /// Los valores del elemento y, para lo que no tenga, los de los dos elementos que lo rodean: en HP Image Assistant la
    /// versión instalada va en la recomendación y el nombre en la SoftPaq que la resuelve.
    /// </summary>
    private static Dictionary<string, string> Gather(Node node, List<Node> ancestors)
    {
        var values = new Dictionary<string, string>(node.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var ancestor in ancestors.AsEnumerable().Reverse().Take(2))
        {
            foreach (var (key, value) in ancestor.Values) values.TryAdd(key, value);
        }
        return values;
    }

    private static string Pick(Dictionary<string, string> values, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var value) && value.Trim() is { Length: > 0 } text) return text;
        }
        return "";
    }

    /// <summary>
    /// El tipo, por lo que diga su tipo o categoría; si no, por su componente; si no, por cómo se llama la lista en la que va
    /// («BIOS», «Drivers»…).
    /// </summary>
    private static OemKind KindOf(string type, string component, List<Node> ancestors)
    {
        foreach (var text in new[] { type, component }.Concat(ancestors.AsEnumerable().Reverse().Select(a => a.Name)))
        {
            if (KindFrom(text) is { } kind) return kind;
        }
        return OemKind.Other;
    }

    private static OemKind? KindFrom(string text)
    {
        var lower = text.ToLowerInvariant();
        if (lower.Contains("bios")) return OemKind.Bios;
        if (lower.Contains("firmware")) return OemKind.Firmware;
        if (lower.Contains("driver")) return OemKind.Driver;
        if (lower.Contains("software") || lower.Contains("application") || lower.Contains("utilit") || lower.Contains("uwp") ||
            lower.Contains("manageability") || lower.Contains("diagnostic")) return OemKind.Software;
        return null;
    }

    private static DateTime? DateOf(string text)
    {
        if (text.Length == 0) return null;
        string[] formats = ["yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK", "MM/dd/yyyy", "M/d/yyyy", "yyyyMMdd"];
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var exact)) return exact.Date;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date) ? date.Date : null;
    }

    /// <summary>El tamaño en bytes. Algunos informes lo dan con unidad («25.3 MB»).</summary>
    private static long? SizeOf(string text)
    {
        var match = SizeText().Match(text.Replace(',', '.'));
        if (!match.Success || !double.TryParse(match.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return null;
        var bytes = match.Groups["unit"].Value.ToUpperInvariant() switch
        {
            "KB" => number * 1e3,
            "MB" => number * 1e6,
            "GB" => number * 1e9,
            _ => number,
        };
        return bytes > 0 ? (long)bytes : null;
    }

    [GeneratedRegex(@"^\s*(?<number>\d+(?:\.\d+)?)\s*(?<unit>[KMG]B|bytes?)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SizeText();

    /// <summary>Cuántos datos tiene: para quedarse con la entrada más completa de una SoftPaq repetida.</summary>
    private static int Score(OemUpdate update) =>
        (update.Name != update.Id ? 4 : 0) + (update.Version.Length > 0 ? 2 : 0) + (update.Installed.Length > 0 ? 1 : 0) +
        (update.Kind != OemKind.Other ? 2 : 0) + (update.Date is not null ? 1 : 0) + (update.Size is not null ? 1 : 0);
}
