using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Ebook;

/// <summary>
/// Un modelo de Kindle y dónde publica Amazon su última actualización. UpdateUrl es el enlace de «Descargar actualización»
/// de la página oficial «Kindle E-Reader Software Updates»: redirige al archivo .bin de la última versión, que lleva la
/// versión en el nombre. Los más antiguos enlazan directamente a su última versión (FixedVersion si el nombre no la lleva).
/// </summary>
public sealed record KindleModel(string Key, string Name, string UpdateUrl, string? FixedVersion = null)
{
    public override string ToString() => Name;
}

/// <summary>
/// Qué Kindle está conectado, por su número de serie. En los de 2015 en adelante («G0…») el modelo son los caracteres
/// 4 a 6 (G09<b>0VB</b>…); en los anteriores («B0…» o «90…»), los caracteres 3 y 4 (B0<b>24</b>…). Los códigos son los de
/// la tabla de MobileRead (wiki.mobileread.com/wiki/Kindle_Serial_Numbers). Para los modelos más nuevos, que esa tabla
/// todavía no tiene, se pregunta el modelo una vez y se recuerda.
/// </summary>
public static partial class KindleModels
{
    private const string Amazon = "https://www.amazon.com/";

    /// <summary>Todos, de más nuevo a más antiguo (para elegirlo a mano).</summary>
    public static IReadOnlyList<KindleModel> All { get; } =
    [
        new("kindle-2026", "Kindle (2026)", Amazon + "update_kindle_2026"),
        new("kindle-aluminum-2026", "Kindle de aluminio (2026)", Amazon + "update_kindle_aluminum_2026"),
        new("paperwhite-2026", "Kindle Paperwhite (2026)", Amazon + "update_kindle_paperwhite_2026_release"),
        new("paperwhite-se-2026", "Kindle Paperwhite Signature Edition (2026)", Amazon + "update_kindle_paperwhite_signature_2026"),
        new("colorsoft-2026", "Kindle Colorsoft (2026)", Amazon + "update_kindle_colorsoft_2026_release"),
        new("colorsoft-se-2026", "Kindle Colorsoft Signature Edition (2026)", Amazon + "update_kindle_colorsoft_signature_2026"),
        new("scribe-3", "Kindle Scribe (3.ª generación, también sin luz frontal)", Amazon + "update_kindle_scribe_3rd_generation"),
        new("scribe-colorsoft-1", "Kindle Scribe Colorsoft", Amazon + "update_kindle_scribe_colorsoft_1st_generation"),
        new("scribe-2024", "Kindle Scribe (2024)", Amazon + "update_Kindle_Scribe_2024"),
        new("colorsoft-1", "Kindle Colorsoft (2024)", Amazon + "update_Kindle_Colorsoft_2024"),
        new("paperwhite-12", "Kindle Paperwhite (12.ª generación, 2024)", Amazon + "update_KindlePaperwhite_12th_Gen_2024"),
        new("kindle-11-2024", "Kindle (11.ª generación, 2024)", Amazon + "update_Kindle_11th_Gen_2024"),
        new("scribe-2022", "Kindle Scribe (2022)", Amazon + "update_Kindle_Scribe"),
        new("kindle-11-2022", "Kindle (11.ª generación, 2022)", Amazon + "update_Kindle_11th_Gen"),
        new("paperwhite-11", "Kindle Paperwhite (11.ª generación, 2021)", Amazon + "update_Kindle_Paperwhite_11th_Gen"),
        new("oasis-10", "Kindle Oasis (10.ª generación, 2019)", Amazon + "update_Kindle_Oasis_10th_Gen"),
        new("kindle-10", "Kindle (10.ª generación, 2019)", Amazon + "update_Kindle_10th_Gen"),
        new("paperwhite-10", "Kindle Paperwhite (10.ª generación, 2018)", Amazon + "update_Kindle_Paperwhite_10th_Gen"),
        new("oasis-9", "Kindle Oasis (9.ª generación, 2017)", Amazon + "update_Kindle_Oasis_9th_Gen"),
        new("kindle-8", "Kindle (8.ª generación, 2016)", Amazon + "update_Kindle_8th_Gen"),
        new("oasis-8", "Kindle Oasis (8.ª generación, 2016)", Amazon + "update_Kindle_Oasis_8th_Gen"),
        new("paperwhite-7", "Kindle Paperwhite (7.ª generación, 2015)", Amazon + "update_Kindle_Paperwhite_7th_Gen"),
        new("voyage-7", "Kindle Voyage (2014)", Amazon + "update_Kindle_Voyage_7th_Gen"),
        new("kindle-7", "Kindle (7.ª generación, 2014)", Amazon + "update_Kindle_7th_Gen"),
        new("paperwhite-6", "Kindle Paperwhite (6.ª generación, 2013)", Amazon + "update_Kindle_Paperwhite_6th_Gen"),
        new("paperwhite-5", "Kindle Paperwhite (5.ª generación, 2012)",
            "https://s3.amazonaws.com/G7G_FirmwareUpdates_WebDownloads/update_kindle_5.6.1.1.bin"),
        new("touch-4", "Kindle Touch (2011)", "https://s3.amazonaws.com/G7G_FirmwareUpdates_WebDownloads/update_kindle_5.3.7.3.bin"),
        new("kindle-4", "Kindle (4.ª y 5.ª generación, 2011–2012)",
            "https://firmwareupdates.s3.amazonaws.com/1435/Update_2692310002-3543630001.bin", "4.1.4"),
    ];

    // Serie «G…»: caracteres 4 a 6.
    private static readonly Dictionary<string, string> Codes = Table(
        ("paperwhite-7", "0G1 0G2 0G4 0G5 0G6 0G7 0KB 0KC 0KE 0KF 0LK 0LL"),
        ("oasis-8", "0GC 0GD 0GR 0GU 0GT"),
        ("kindle-8", "0K9 0KA"),
        ("oasis-9", "0P8 0S1 0SA 0S2 0P1"),
        ("paperwhite-10", "0PP 0T6 0T1 0T2 102 0T3 16T 16Q 16U 16V 103 16R 16S"),
        ("kindle-10", "10L 0WH 0VB 0WF"),
        ("oasis-10", "11L 0WQ 0WN 0WM 0WL 0WP"),
        ("paperwhite-11", "1LG 1PX 2BH 2DK 21A 219"),
        ("kindle-11-2022", "2AQ 2AP"),
        ("scribe-2022", "227 23M 23L"));

    // Series antiguas «B0…» o «90…»: caracteres 3 y 4.
    private static readonly Dictionary<string, string> OldCodes = Table(
        ("kindle-4", "0E 23"),
        ("touch-4", "0F 11 10 12"),
        ("paperwhite-5", "24 1B 20 1C 1D 1F"),
        ("paperwhite-6", "D4 5A D5 D6 D7 D8 F2 17 60 62 5F 61"),
        ("kindle-7", "C6 DD"),
        ("voyage-7", "13 54 53 2A 52 4F"));

    private static Dictionary<string, string> Table(params (string Key, string Codes)[] rows) =>
        rows.SelectMany(r => r.Codes.Split(' ').Select(c => (c, r.Key))).ToDictionary(x => x.c, x => x.Key);

    public static KindleModel? ByKey(string? key) => All.FirstOrDefault(m => m.Key == key);

    /// <summary>Busca un número de serie de Kindle (16 letras y números) en un texto, como el identificador de Windows.</summary>
    public static string? FindSerial(string? text) =>
        text is not null && SerialPattern().Match(text) is { Success: true } match ? match.Value.ToUpperInvariant() : null;

    /// <summary>El modelo por su número de serie; null si no se conoce (o no es de un Kindle).</summary>
    public static KindleModel? FromSerial(string serial)
    {
        serial = serial.Trim().ToUpperInvariant();
        if (serial.Length < 6) return null;
        if (serial[0] == 'G') return ByKey(Codes.GetValueOrDefault(serial[3..6]));
        if (serial.StartsWith("B0", StringComparison.Ordinal) || serial.StartsWith("90", StringComparison.Ordinal))
        {
            return ByKey(OldCodes.GetValueOrDefault(serial[2..4]));
        }
        return null;
    }

    // ---- El modelo elegido a mano, recordado por Kindle (en datos\ajustes\kindles.json, sin el número de serie: solo una huella SHA-256 que no se puede deshacer) ----

    private static string ChoicesPath => Path.Combine(AppPaths.Config, "kindles.json");

    public static KindleModel? Remembered(string serial)
    {
        if (serial.Length == 0) return null;
        try
        {
            if (!File.Exists(ChoicesPath)) return null;
            var choices = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ChoicesPath));
            return ByKey(choices?.GetValueOrDefault(Fingerprint(serial)));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido leer {ChoicesPath}: {ex.Message}");
            return null;
        }
    }

    public static void Remember(string serial, KindleModel model)
    {
        if (serial.Length == 0) return;
        try
        {
            var choices = File.Exists(ChoicesPath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ChoicesPath)) ?? []
                : [];
            choices[Fingerprint(serial)] = model.Key;
            AppPaths.Ensure(AppPaths.Config);
            File.WriteAllText(ChoicesPath, JsonSerializer.Serialize(choices, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warning($"No se ha podido guardar el modelo del Kindle: {ex.Message}");
        }
    }

    // El número de serie no se guarda tal cual: basta con reconocer el mismo Kindle la próxima vez.
    private static string Fingerprint(string serial) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("overhaul-kindle:" + serial.ToUpperInvariant())))[..16];

    [GeneratedRegex("(?<![0-9A-Z])(?:B0|B1|90|G[0-9A-Z])[0-9A-Z]{14}(?![0-9A-Z])", RegexOptions.IgnoreCase)]
    private static partial Regex SerialPattern();
}
