using System.IO;
using System.Text.Json;

namespace Overhaul.Services.Iot;

/// <summary>Un modelo de Raspberry Pi de la lista oficial, con las etiquetas de los sistemas que le sirven.</summary>
/// <param name="Exclusive">Si solo le sirven los sistemas que lo nombran (la Pi 5); si no, también los que no nombran ninguno.</param>
public sealed record PiModel(string Name, string Description, IReadOnlyList<string> Tags, bool Exclusive)
{
    /// <summary>«Sin filtrar»: todos los sistemas.</summary>
    public bool ShowsAll => Tags.Count == 0;

    public bool Fits(PiImage image) =>
        ShowsAll || (image.Devices.Count == 0 ? !Exclusive : image.Devices.Any(d => Tags.Contains(d, StringComparer.OrdinalIgnoreCase)));

    public override string ToString() => Name;
}

/// <summary>Un sistema de la lista oficial, listo para descargar.</summary>
/// <param name="Group">Dentro de su categoría, de dónde cuelga («Ubuntu», «Domótica › Home Assistant»).</param>
/// <param name="InitFormat">Cómo se configura antes del primer arranque: «cloudinit», «cloudinit-rpi», «systemd» o «none».</param>
public sealed record PiImage(string Name, string Description, string Category, string Group, string Url, long ExtractSize,
    string? ExtractSha256, long DownloadSize, string? DownloadSha256, string Released, string InitFormat, IReadOnlyList<string> Devices)
{
    /// <summary>Si se le puede dejar puesto el usuario, el Wi-Fi y el SSH antes de grabarlo.</summary>
    public bool CanCustomize => InitFormat is "cloudinit" or "cloudinit-rpi" or "systemd";

    /// <summary>El nombre del archivo que se descarga.</summary>
    public string FileName => Path.GetFileName(new Uri(Url).LocalPath);
}

/// <summary>
/// La lista oficial de sistemas para Raspberry Pi, la misma que usa Raspberry Pi Imager (downloads.raspberrypi.com): los
/// modelos y, por categorías, cada sistema con su descarga, su tamaño y su huella.
/// </summary>
internal static class RaspberryImages
{
    private const string ListUrl = "https://downloads.raspberrypi.com/os_list_imagingutility_v4.json";

    /// <summary>Los formatos que se saben descomprimir al grabar (ver SdCardWriter).</summary>
    private static readonly string[] Formats = [".img.xz", ".img.gz", ".img.bz2", ".img.zst", ".zip", ".img", ".xz", ".gz", ".bz2", ".zst"];

    /// <summary>Las categorías de la lista, en español. Las que no estén aquí se quedan como vienen.</summary>
    private static readonly Dictionary<string, string> Categories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Raspberry Pi OS (other)"] = RaspberryPiOs,
        ["Other general-purpose OS"] = "Otros sistemas",
        ["Media player OS"] = "Reproductores multimedia",
        ["Emulation and game OS"] = "Emulación y juegos",
        ["Other specific-purpose OS"] = "Para un uso concreto",
        ["Freemium and paid-for OS"] = "Con versión de pago",
        ["Misc utility images"] = "Utilidades",
        ["Home automation"] = "Domótica",
        ["3D printing"] = "Impresión 3D",
        ["Digital signage and kiosks"] = "Cartelería y quioscos",
        ["Digital signage OS"] = "Cartelería",
    };

    public const string RaspberryPiOs = "Raspberry Pi OS";

    public static async Task<(IReadOnlyList<PiModel> Models, IReadOnlyList<PiImage> Images)> LoadAsync(CancellationToken token)
    {
        using var json = JsonDocument.Parse(await Web.GetStringAsync(ListUrl, token, timeoutSeconds: 60));
        return Parse(json.RootElement);
    }

    internal static (IReadOnlyList<PiModel> Models, IReadOnlyList<PiImage> Images) Parse(JsonElement root)
    {
        var models = new List<PiModel>();
        if (root.TryGetProperty("imager", out var imager) && imager.TryGetProperty("devices", out var devices))
        {
            foreach (var device in devices.EnumerateArray())
            {
                var tags = Strings(device, "tags");
                var name = Text(device, "name");
                models.Add(new PiModel(tags.Count == 0 ? "Todos los modelos (sin filtrar)" : name, Text(device, "description"), tags,
                    Text(device, "matching_type") == "exclusive"));
            }
        }

        var images = new List<PiImage>();
        foreach (var item in root.GetProperty("os_list").EnumerateArray())
        {
            var name = Text(item, "name");
            if (item.TryGetProperty("subitems", out var subitems))
            {
                var category = Categories.GetValueOrDefault(name, name);
                Collect(subitems, category, "", images);
            }
            else if (ToImage(item, RaspberryPiOs, "") is { } image)
            {
                images.Add(image);
            }
        }
        return (models, images);
    }

    private static void Collect(JsonElement items, string category, string group, List<PiImage> images)
    {
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("subitems", out var subitems))
            {
                var name = Text(item, "name");
                name = Categories.GetValueOrDefault(name, name);
                Collect(subitems, category, group.Length > 0 ? $"{group} › {name}" : name, images);
            }
            else if (ToImage(item, category, group) is { } image)
            {
                images.Add(image);
            }
            // Los que traen su lista aparte (subitems_url) no se ven: casi no los hay y cada uno es otra descarga.
        }
    }

    private static PiImage? ToImage(JsonElement item, string category, string group)
    {
        var url = Text(item, "url");
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return null;
        var file = Path.GetFileName(new Uri(url).LocalPath).ToLowerInvariant();
        if (!Formats.Any(f => file.EndsWith(f, StringComparison.Ordinal))) return null;
        var extractSize = Number(item, "extract_size");
        if (extractSize <= 0) return null;
        return new PiImage(Text(item, "name"), Text(item, "description"), category, group, url, extractSize,
            Sha(item, "extract_sha256"), Number(item, "image_download_size"), Sha(item, "image_download_sha256"),
            Text(item, "release_date"), Text(item, "init_format") is { Length: > 0 } format ? format : "none", Strings(item, "devices"));
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static long Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;

    private static string? Sha(JsonElement item, string name) =>
        Text(item, name) is { Length: 64 } hash && hash.All(Uri.IsHexDigit) ? hash.ToLowerInvariant() : null;

    private static List<string> Strings(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString() ?? "").Where(s => s.Length > 0).ToList()
            : [];
}
