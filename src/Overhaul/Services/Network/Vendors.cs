using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Network;

/// <summary>
/// El fabricante de un aparato por el principio de su MAC, según los registros oficiales del IEEE, que es quien reparte
/// esos prefijos: MA-L (6 cifras), MA-M (7) y MA-S (9). Se descargan una vez a datos\descargas\fabricantes (unos 5 MB) y se
/// renuevan cada 90 días; sin internet se usa la copia que haya.
/// </summary>
internal static partial class Vendors
{
    private static readonly (string File, string Url)[] Registries =
    [
        ("oui.csv", "https://standards-oui.ieee.org/oui/oui.csv"),
        ("mam.csv", "https://standards-oui.ieee.org/oui28/mam.csv"),
        ("oui36.csv", "https://standards-oui.ieee.org/oui36/oui36.csv"),
    ];

    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(90);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Dictionary<string, string>? _prefixes;

    private static string Folder => Path.Combine(AppPaths.Tools, "fabricantes");

    public static bool IsLoaded => _prefixes is not null;

    /// <summary>Carga la lista; la descarga si no está o si tiene más de 90 días. Devuelve si hay lista con la que trabajar.</summary>
    public static async Task<bool> EnsureLoadedAsync(TaskContext context)
    {
        if (_prefixes is not null) return true;
        await Gate.WaitAsync(context.Token);
        try
        {
            if (_prefixes is not null) return true;
            var folder = AppPaths.Ensure(Folder);
            foreach (var (file, url) in Registries)
            {
                var path = Path.Combine(folder, file);
                if (File.Exists(path) && DateTime.Now - File.GetLastWriteTime(path) < MaxAge) continue;
                await DownloadAsync(url, path, context);
            }

            var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (file, _) in Registries)
            {
                var path = Path.Combine(folder, file);
                if (File.Exists(path)) Load(path, prefixes);
            }
            if (prefixes.Count > 0)
            {
                _prefixes = prefixes;
                Log.Debug($"Lista de fabricantes: {prefixes.Count:N0} prefijos.");
            }
            return _prefixes is not null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Se descarga a un archivo aparte y se cambia al final: un corte de internet no deja una lista a medias.</summary>
    private static async Task DownloadAsync(string url, string path, TaskContext context)
    {
        var partial = path + ".part";
        try
        {
            context.Report("Descargando la lista oficial de fabricantes (solo la primera vez)…");
            await Web.DownloadAsync(url, partial, null, context.Token);
            File.Move(partial, path, overwrite: true);
            Log.Info($"Lista de fabricantes descargada: {Path.GetFileName(path)}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning($"No se ha podido descargar la lista de fabricantes ({Path.GetFileName(path)}): {ex.Message}" +
                        (File.Exists(path) ? " Se usa la copia que ya había." : ""));
        }
        finally
        {
            try { File.Delete(partial); } catch (Exception) { /* No había. */ }
        }
    }

    private static void Load(string path, Dictionary<string, string> prefixes)
    {
        foreach (var line in File.ReadLines(path, Encoding.UTF8).Skip(1))
        {
            var fields = SplitCsv(line);
            if (fields.Count < 3) continue;
            var prefix = fields[1].Trim().ToUpperInvariant();
            if (prefix.Length is 6 or 7 or 9 && prefix.All(Uri.IsHexDigit)) prefixes[prefix] = Friendly(fields[2]);
        }
    }

    /// <summary>Fabricante de una MAC (00-11-22-AA-BB-CC), o null si no está en la lista. Primero el prefijo más largo.</summary>
    public static string? Lookup(string mac)
    {
        var hex = mac.Replace("-", "").Replace(":", "").ToUpperInvariant();
        if (hex.Length != 12 || _prefixes is null) return null;
        foreach (var length in new[] { 9, 7, 6 })
        {
            if (_prefixes.TryGetValue(hex[..length], out var name)) return name;
        }
        return null;
    }

    /// <summary>
    /// MAC «administrada localmente» (el segundo bit del primer byte): no es la de fábrica, la ha inventado el aparato.
    /// Lo hacen los móviles (una distinta para cada red, por privacidad) y las máquinas virtuales.
    /// </summary>
    public static bool IsPrivate(string mac) =>
        mac.Length >= 2 && byte.TryParse(mac[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var first) && (first & 0x02) != 0;

    // ---- Nombres ----

    /// <summary>Nombre corto de las marcas habituales (se busca ese texto en el nombre oficial).</summary>
    private static readonly (string Contains, string Name)[] KnownBrands =
    [
        ("Espressif", "Espressif (ESP32/ESP8266)"), ("Ai-Thinker", "Ai-Thinker (ESP)"), ("Raspberry Pi", "Raspberry Pi"),
        ("Tuya", "Tuya"), ("Allterco", "Shelly"), ("Sonoff", "Sonoff"), ("Signify", "Philips Hue"),
        ("TP-LINK", "TP-Link"), ("Ubiquiti", "Ubiquiti"), ("NETGEAR", "Netgear"), ("ASUSTek", "ASUS"), ("AVM GmbH", "AVM (FRITZ!)"),
        ("Cisco", "Cisco"), ("Synology", "Synology"), ("QNAP", "QNAP"),
        ("Apple", "Apple"), ("Samsung", "Samsung"), ("Xiaomi", "Xiaomi"), ("HUAWEI", "Huawei"), ("OPPO", "Oppo"),
        ("vivo Mobile", "Vivo"), ("Motorola", "Motorola"), ("OnePlus", "OnePlus"), ("Google", "Google"), ("Amazon", "Amazon"),
        ("Sonos", "Sonos"), ("Nintendo", "Nintendo"), ("Sony", "Sony"), ("LG Electronics", "LG"),
        ("Dell Inc", "Dell"), ("Hewlett Packard", "HP"), ("HP Inc", "HP"), ("Lenovo", "Lenovo"), ("Intel Corporate", "Intel"),
        ("Microsoft", "Microsoft"), ("Realtek", "Realtek"), ("Hon Hai", "Foxconn"), ("Liteon", "Lite-On"), ("AzureWave", "AzureWave"),
        ("Brother", "Brother"), ("Seiko Epson", "Epson"), ("Canon Inc", "Canon"), ("Konica Minolta", "Konica Minolta"), ("Xerox", "Xerox"),
        ("Hikvision", "Hikvision"), ("Dahua", "Dahua"), ("Reolink", "Reolink"), ("Yealink", "Yealink"),
    ];

    private static string Friendly(string official)
    {
        var name = official.Trim();
        foreach (var (contains, brand) in KnownBrands)
        {
            if (name.Contains(contains, StringComparison.OrdinalIgnoreCase)) return brand;
        }

        // Fuera las formas jurídicas («Co., Ltd.», «Inc.», «GmbH»…), que alargan sin aportar.
        string previous;
        do
        {
            previous = name;
            name = LegalSuffix().Replace(name, "").Trim().TrimEnd(',', '.').Trim();
        } while (name != previous && name.Length > 0);
        if (name.Length == 0) name = official.Trim();

        // Los que vienen todo en mayúsculas, en formato título («SHENZHEN BILIAN» → «Shenzhen Bilian»).
        return name.Any(char.IsLower) ? name : CultureInfo.GetCultureInfo("es-ES").TextInfo.ToTitleCase(name.ToLowerInvariant());
    }

    [GeneratedRegex(@"[,\s]+(?:co\.?,?\s*ltd\.?|co\.?\s*,?\s*limited|corporation|corp\.?|inc\.?|incorporated|limited|ltd\.?|llc|gmbh|s\.?a\.?|s\.?l\.?|s\.?r\.?l\.?|ag|b\.?v\.?|pte\.?|oy|ab|a/s|kg)$", RegexOptions.IgnoreCase)]
    private static partial Regex LegalSuffix();

    /// <summary>Separa una línea CSV respetando los campos entre comillas (que pueden llevar comas).</summary>
    private static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (c == ',' && !quoted)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        fields.Add(current.ToString());
        return fields;
    }
}
