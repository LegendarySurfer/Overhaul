using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Iot;

public enum EspFirmwareKind { Tasmota, EspHome, MicroPython, Custom }

/// <summary>Un archivo de un firmware: de dónde se descarga, dónde va en la memoria y su huella, si la publican.</summary>
public sealed record FirmwarePart(string Url, long Offset, string? Sha256);

/// <summary>Un firmware listo para descargar y grabar en un chip concreto.</summary>
public sealed record EspFirmwareBuild(string Name, string Version, IReadOnlyList<FirmwarePart> Parts, string NextSteps)
{
    public string Text => Version.Length > 0 ? $"{Name} {Version}" : Name;
}

/// <summary>
/// Los firmwares que se graban con un clic, siempre de su web oficial y en su versión estable: Tasmota (de
/// ota.tasmota.com; en español donde lo hay), ESPHome (el firmware inicial de ESPHome Web, de sus versiones de GitHub, con
/// huella) y MicroPython (de micropython.org). Los tres publican imágenes completas, con el arranque incluido. WLED no
/// está: solo publica la aplicación, y su instalador web monta el arranque según la memoria de cada placa.
/// </summary>
internal static partial class EspFirmwares
{
    private const string TasmotaEsp32 = "https://ota.tasmota.com/tasmota32/release/";
    private const string TasmotaEsp8266 = "https://ota.tasmota.com/tasmota/release/";
    private const string EspHomeManifest = "https://github.com/esphome/firmware/releases/latest/download/esphome-web.manifest.json";
    private const string MicroPythonSite = "https://micropython.org";

    /// <summary>Los archivos de Tasmota de cada chip. Solo el ESP32 clásico y el ESP8266 tienen versión en español.</summary>
    private static readonly Dictionary<string, string> TasmotaFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ESP32"] = "tasmota32-ES.factory.bin",
        ["ESP32-S2"] = "tasmota32s2.factory.bin",
        ["ESP32-S3"] = "tasmota32s3.factory.bin",
        ["ESP32-C2"] = "tasmota32c2.factory.bin",
        ["ESP32-C3"] = "tasmota32c3.factory.bin",
        ["ESP32-C5"] = "tasmota32c5.factory.bin",
        ["ESP32-C6"] = "tasmota32c6.factory.bin",
        ["ESP8266"] = "tasmota-ES.bin",
    };

    /// <summary>La placa genérica de MicroPython de cada chip y dónde va su imagen (lo dice su página de descarga).</summary>
    private static readonly Dictionary<string, (string Board, long Offset)> MicroPythonBoards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ESP32"] = ("ESP32_GENERIC", 0x1000),
        ["ESP32-S2"] = ("ESP32_GENERIC_S2", 0x1000),
        ["ESP32-S3"] = ("ESP32_GENERIC_S3", 0),
        ["ESP32-C2"] = ("ESP32_GENERIC_C2", 0),
        ["ESP32-C3"] = ("ESP32_GENERIC_C3", 0),
        ["ESP32-C5"] = ("ESP32_GENERIC_C5", 0x2000),
        ["ESP32-C6"] = ("ESP32_GENERIC_C6", 0),
        ["ESP32-P4"] = ("ESP32_GENERIC_P4", 0x2000),
        ["ESP8266"] = ("ESP8266_GENERIC", 0),
    };

    /// <summary>Los chips de ESPHome Web (los de su manifiesto que son de Espressif).</summary>
    private static readonly HashSet<string> EspHomeChips = new(StringComparer.OrdinalIgnoreCase)
    {
        "ESP32", "ESP32-S2", "ESP32-S3", "ESP32-S31", "ESP32-C2", "ESP32-C3", "ESP32-C5", "ESP32-C6", "ESP32-C61", "ESP8266",
    };

    /// <summary>Si hay versión de ese firmware para el chip (sin mirar en internet).</summary>
    public static bool Supports(EspFirmwareKind kind, string family) => kind switch
    {
        EspFirmwareKind.Tasmota => TasmotaFiles.ContainsKey(family),
        EspFirmwareKind.EspHome => EspHomeChips.Contains(family),
        EspFirmwareKind.MicroPython => MicroPythonBoards.ContainsKey(family),
        _ => true,
    };

    /// <summary>Si Tasmota estará en español en ese chip.</summary>
    public static bool TasmotaInSpanish(string family) => TasmotaFiles.TryGetValue(family, out var file) && file.Contains("-ES.");

    /// <summary>Busca la última versión estable del firmware para el chip.</summary>
    public static async Task<EspFirmwareBuild> ResolveAsync(EspFirmwareKind kind, string family, CancellationToken token)
    {
        if (!Supports(kind, family)) throw new InvalidOperationException($"No hay {Name(kind)} para {family}.");
        return kind switch
        {
            EspFirmwareKind.Tasmota => await TasmotaAsync(family, token),
            EspFirmwareKind.EspHome => await EspHomeAsync(family, token),
            EspFirmwareKind.MicroPython => await MicroPythonAsync(family, token),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    public static string Name(EspFirmwareKind kind) => kind switch
    {
        EspFirmwareKind.Tasmota => "Tasmota",
        EspFirmwareKind.EspHome => "ESPHome",
        EspFirmwareKind.MicroPython => "MicroPython",
        _ => "tu archivo",
    };

    private static async Task<EspFirmwareBuild> TasmotaAsync(string family, CancellationToken token)
    {
        var folder = family == "ESP8266" ? TasmotaEsp8266 : TasmotaEsp32;
        var page = await Web.GetStringAsync(folder, token);
        var version = TasmotaVersion().Match(page) is { Success: true } match ? match.Groups["version"].Value : "";
        var file = TasmotaFiles[family];
        if (!page.Contains(file, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"La web de Tasmota ya no tiene {file}: puede que haya cambiado.");
        }
        return new EspFirmwareBuild("Tasmota", version, [new FirmwarePart(folder + file, 0, null)],
            "Al arrancar, Tasmota crea su propia red Wi-Fi («tasmota-…»): conéctate a ella con el móvil y abre 192.168.4.1 para darle tu Wi-Fi. Después aparecerá en el escáner de red.");
    }

    private static async Task<EspFirmwareBuild> EspHomeAsync(string family, CancellationToken token)
    {
        using var json = JsonDocument.Parse(await Web.GetStringAsync(EspHomeManifest, token));
        var root = json.RootElement;
        var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
        foreach (var build in root.GetProperty("builds").EnumerateArray())
        {
            if (!string.Equals(build.GetProperty("chipFamily").GetString(), family, StringComparison.OrdinalIgnoreCase)) continue;
            if (!build.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) break;
            var list = parts.EnumerateArray().Select(p => new FirmwarePart(
                new Uri(new Uri(EspHomeManifest), p.GetProperty("path").GetString()).ToString(),
                p.GetProperty("offset").GetInt64(),
                p.TryGetProperty("sha256", out var sha) ? sha.GetString()?.ToLowerInvariant() : null)).ToList();
            if (list.Count == 0) break;
            return new EspFirmwareBuild("ESPHome", version, list,
                "Al arrancar, ESPHome crea su red Wi-Fi («esphome-web-…»): conéctate a ella con el móvil para darle tu Wi-Fi. Después Home Assistant la encontrará sola y podrás adoptarla desde el panel de ESPHome.");
        }
        throw new InvalidDataException($"El manifiesto de ESPHome no trae firmware para {family}.");
    }

    private static async Task<EspFirmwareBuild> MicroPythonAsync(string family, CancellationToken token)
    {
        var (board, offset) = MicroPythonBoards[family];
        var (url, version) = await MicroPythonFileAsync(board, ".bin", token);
        return new EspFirmwareBuild("MicroPython", version, [new FirmwarePart(url, offset, null)],
            "En la pestaña «Placas USB», abre el monitor serie a 115200 baudios y pulsa Intro: aparecerá >>> para escribir Python en la placa.");
    }

    /// <summary>
    /// La última versión estable de MicroPython para una placa (la primera de su página de descarga que no es «preview»):
    /// su dirección y su versión. Lo usan también las Raspberry Pi Pico (.uf2).
    /// </summary>
    public static async Task<(string Url, string Version)> MicroPythonFileAsync(string board, string extension, CancellationToken token)
    {
        var page = await Web.GetStringAsync($"{MicroPythonSite}/download/{board}/", token);
        foreach (Match match in MicroPythonLink().Matches(page))
        {
            var path = match.Groups["path"].Value;
            var name = Path.GetFileName(path);
            if (!name.StartsWith(board + "-", StringComparison.Ordinal) || !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Contains("preview", StringComparison.OrdinalIgnoreCase)) continue;
            var version = MicroPythonVersion().Match(name) is { Success: true } v ? v.Groups["version"].Value : "";
            return (MicroPythonSite + path, version);
        }
        throw new InvalidDataException($"La web de MicroPython no tiene ninguna versión estable para {board}: puede que haya cambiado.");
    }

    [GeneratedRegex(@"firmware\s+(?<version>\d+\.\d+\.\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex TasmotaVersion();

    [GeneratedRegex(@"href=""(?<path>/resources/firmware/[^""]+)""")]
    private static partial Regex MicroPythonLink();

    [GeneratedRegex(@"-v(?<version>\d+\.\d+(\.\d+)?)\.\w+$")]
    private static partial Regex MicroPythonVersion();
}
