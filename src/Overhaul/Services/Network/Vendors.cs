using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Network;

/// <summary>
/// El fabricante de un aparato por el principio de su MAC, según los registros oficiales del IEEE, que es quien reparte
/// esos prefijos: MA-L (6 cifras), MA-M (7) y MA-S (9). Overhaul lleva dentro una copia (fabricantes.gz, unos 550 KB;
/// se rehace con Fabricantes.ps1), así que funciona sin internet desde el primer escaneo. Además, los registros se
/// descargan a datos\descargas\fabricantes (unos 5 MB) y se renuevan cada 90 días, para conocer también los prefijos
/// nuevos. La descarga va en segundo plano: el escaneo usa lo que haya. Si falla (sin internet, o el servidor del IEEE no
/// responde, que pasa), no se vuelve a probar hasta el día siguiente.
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
    private static readonly TimeSpan RetryAfter = TimeSpan.FromDays(1);

    /// <summary>Lo más que puede durar una descarga: si el servidor va muy lento, mejor probar otro día.</summary>
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(3);

    private static readonly object Sync = new();
    private static Dictionary<string, string>? _prefixes;
    private static Task _download = Task.CompletedTask;

    private static string Folder => Path.Combine(AppPaths.Tools, "fabricantes");

    /// <summary>Se crea al fallar una descarga; su fecha dice cuándo se puede volver a probar.</summary>
    private static string FailureMark => Path.Combine(Folder, "descarga-fallida.txt");

    public static bool IsLoaded => _prefixes is not null;

    /// <summary>
    /// Carga la copia que haya y, si falta algún registro o tiene más de 90 días, empieza a descargarlo en segundo plano.
    /// Devuelve esa descarga (o una tarea ya terminada), por si el escaneo quiere esperarla un poco cuando aún no hay lista.
    /// </summary>
    public static Task StartLoading()
    {
        lock (Sync)
        {
            if (!_download.IsCompleted) return _download;
            var folder = AppPaths.Ensure(Folder);
            _prefixes ??= LoadAll(folder);

            var missing = Registries.Where(r => !IsFresh(Path.Combine(folder, r.File))).ToList();
            if (missing.Count == 0 || RecentlyFailed()) return Task.CompletedTask;
            _download = Task.Run(() => DownloadAsync(folder, missing));
            return _download;
        }
    }

    private static bool IsFresh(string path) => File.Exists(path) && DateTime.Now - File.GetLastWriteTime(path) < MaxAge;

    private static bool RecentlyFailed() => File.Exists(FailureMark) && DateTime.Now - File.GetLastWriteTime(FailureMark) < RetryAfter;

    /// <summary>Los tres registros a la vez (son del mismo servidor: si no responde, se sabe una vez y no tres).</summary>
    private static async Task DownloadAsync(string folder, IReadOnlyList<(string File, string Url)> registries)
    {
        var errors = await Task.WhenAll(registries.Select(r => DownloadOneAsync(r.Url, Path.Combine(folder, r.File))));
        var failed = errors.Where(e => e is not null).ToList();
        try
        {
            if (failed.Count == 0) File.Delete(FailureMark);
            else File.WriteAllText(FailureMark, $"{DateTime.Now:O}\n{string.Join("\n", failed)}\n");
        }
        catch (Exception)
        {
            // Sin la marca, como mucho se vuelve a probar en el siguiente escaneo.
        }

        if (failed.Count > 0)
        {
            var copy = registries.All(r => File.Exists(Path.Combine(folder, r.File))) ? " Se sigue usando la copia que ya había."
                : " Mientras tanto se usa la lista que lleva Overhaul.";
            Log.Warning($"No se ha podido descargar la lista de fabricantes del IEEE ({failed[0]}). Se volverá a probar mañana.{copy}");
        }
        if (failed.Count < registries.Count && LoadAll(folder) is { } prefixes)
        {
            _prefixes = prefixes;
            Log.Info($"Lista de fabricantes descargada ({prefixes.Count:N0} prefijos).");
        }
    }

    /// <summary>
    /// Se descarga a un archivo aparte y se cambia al final: un corte de internet no deja una lista a medias. Devuelve el
    /// error, o null si ha ido bien.
    /// </summary>
    private static async Task<string?> DownloadOneAsync(string url, string path)
    {
        var partial = path + ".part";
        try
        {
            using var timeout = new CancellationTokenSource(DownloadTimeout);
            await Web.DownloadAsync(url, partial, null, timeout.Token);
            File.Move(partial, path, overwrite: true);
            return null;
        }
        catch (Exception ex)
        {
            return $"{Path.GetFileName(path)}: {(ex is OperationCanceledException ? "tarda demasiado" : ex.Message)}";
        }
        finally
        {
            try { File.Delete(partial); } catch (Exception) { /* No había. */ }
        }
    }

    /// <summary>La copia que lleva Overhaul y, encima, los registros que haya descargados (más nuevos).</summary>
    private static Dictionary<string, string>? LoadAll(string folder)
    {
        var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        LoadBundled(prefixes);
        foreach (var (file, _) in Registries)
        {
            var path = Path.Combine(folder, file);
            try
            {
                if (File.Exists(path)) Load(path, prefixes);
            }
            catch (IOException ex)
            {
                Log.Warning($"No se ha podido leer la lista de fabricantes ({file}): {ex.Message}");
            }
        }
        return prefixes.Count > 0 ? prefixes : null;
    }

    /// <summary>La copia de dentro del .exe: una línea por prefijo, «PREFIJO&lt;tab&gt;nombre oficial».</summary>
    private static void LoadBundled(Dictionary<string, string> prefixes)
    {
        try
        {
            using var resource = typeof(Vendors).Assembly.GetManifestResourceStream("fabricantes.gz");
            if (resource is null) return;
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
