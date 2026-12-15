using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Network;

/// <summary>
/// El fabricante de un aparato por el principio de su MAC, según los registros oficiales del IEEE, que es quien reparte
/// esos prefijos: MA-L (6 cifras), MA-M (7) y MA-S (9). Overhaul lleva dentro una copia (fabricantes.gz, unos 550 KB), así
/// que funciona sin internet y no descarga nada. La lista se renueva con cada versión: Fabricantes.ps1 la rehace.
/// </summary>
internal static partial class Vendors
{
    private static readonly Lazy<Dictionary<string, string>> Prefixes = new(LoadBundled);

    /// <summary>Lee la lista (la primera vez, unas décimas de segundo; después ya está en memoria).</summary>
    public static void Load() => _ = Prefixes.Value;

    /// <summary>La copia de dentro del .exe: una línea por prefijo, «PREFIJO&lt;tab&gt;nombre oficial».</summary>
    private static Dictionary<string, string> LoadBundled()
    {
        var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var resource = typeof(Vendors).Assembly.GetManifestResourceStream("fabricantes.gz");
            if (resource is null) return prefixes;
            using var reader = new StreamReader(new GZipStream(resource, CompressionMode.Decompress), Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                var tab = line.IndexOf('\t');
                if (tab is 6 or 7 or 9) prefixes[line[..tab]] = Friendly(line[(tab + 1)..]);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            Log.Warning($"No se ha podido leer la lista de fabricantes que lleva Overhaul: {ex.Message}");
        }
        return prefixes;
    }

    /// <summary>Fabricante de una MAC (00-11-22-AA-BB-CC), o null si no está en la lista. Primero el prefijo más largo.</summary>
    public static string? Lookup(string mac)
    {
        var hex = mac.Replace("-", "").Replace(":", "").ToUpperInvariant();
        if (hex.Length != 12) return null;
        foreach (var length in new[] { 9, 7, 6 })
        {
            if (Prefixes.Value.TryGetValue(hex[..length], out var name)) return name;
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
        ("AVM Audiovisuelles", "AVM (FRITZ!)"), ("Cisco", "Cisco"), ("Synology", "Synology"), ("QNAP", "QNAP"),
        ("Apple", "Apple"), ("Samsung", "Samsung"), ("Xiaomi", "Xiaomi"), ("HUAWEI", "Huawei"), ("OPPO", "Oppo"),
        ("vivo Mobile", "Vivo"), ("Motorola", "Motorola"), ("OnePlus", "OnePlus"), ("Google", "Google"), ("Amazon", "Amazon"),
        ("Sonos", "Sonos"), ("Nintendo", "Nintendo"), ("Sony", "Sony"), ("LG Electronics", "LG"),
        ("Dell Inc", "Dell"), ("Hewlett Packard", "HP"), ("HP Inc", "HP"), ("Lenovo", "Lenovo"), ("Intel Corporate", "Intel"),
        ("Microsoft", "Microsoft"), ("Realtek", "Realtek"), ("Hon Hai", "Foxconn"), ("Liteon", "Lite-On"), ("AzureWave", "AzureWave"),
        ("Brother", "Brother"), ("Seiko Epson", "Epson"), ("Canon Inc", "Canon"), ("Konica Minolta", "Konica Minolta"), ("Xerox", "Xerox"),
        ("Hikvision", "Hikvision"), ("Dahua", "Dahua"), ("Reolink", "Reolink"), ("Yealink", "Yealink"),
    ];

    /// <summary>El nombre corto de una marca («Samsung Electronics Co., Ltd.» → «Samsung»), o vacío si no hay.</summary>
    internal static string ShortName(string official) => official.Trim().Length == 0 ? "" : Friendly(official);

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
        return name.Any(char.IsLower) ? name : MachineInfo.Spanish.TextInfo.ToTitleCase(name.ToLowerInvariant());
    }

    [GeneratedRegex(@"[,\s]+(?:co\.?,?\s*ltd\.?|co\.?\s*,?\s*limited|corporation|corp\.?|inc\.?|incorporated|limited|ltd\.?|llc|gmbh|s\.?a\.?|s\.?l\.?|s\.?r\.?l\.?|ag|b\.?v\.?|pte\.?|oy|ab|a/s|kg)$", RegexOptions.IgnoreCase)]
    private static partial Regex LegalSuffix();
}
