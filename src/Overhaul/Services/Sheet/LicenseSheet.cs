using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Overhaul.Services.Sheet;

/// <summary>
/// Licencia de Windows: si está activado, de qué tipo es la licencia y la clave que el fabricante grabó
/// en la placa (OEM), que es la que hace que Windows se active solo al reinstalarlo.
/// </summary>
internal static partial class LicenseSheet
{
    private const string WindowsApplicationId = "55c92734-d682-4d71-983e-d6ec3f16059f";
    private const string Title = "Licencia de Windows";
    private const string Glyph = "";

    /// <summary>
    /// Final de las claves genéricas que instala Windows cuando se activa con una licencia digital.
    /// Son públicas e iguales en todos los equipos: no identifican ninguna licencia.
    /// </summary>
    private static readonly Dictionary<string, string> GenericKeyEditions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["3V66T"] = "Pro",
        ["8HVX7"] = "Home",
    };

    public static SheetSection Unreadable() =>
        new("licencia", Title, Glyph, [], "No se ha podido leer la licencia de Windows", SheetTone.Normal);

    /// <summary>edition: la edición instalada («Windows 11 Pro»), si ya se ha leído; si no, se lee aquí.</summary>
    public static SheetSection Collect(string? edition = null)
    {
        var product = Wmi.Query("SELECT Description, LicenseStatus, PartialProductKey, GracePeriodRemaining FROM SoftwareLicensingProduct " +
                                $"WHERE ApplicationID = '{WindowsApplicationId}' AND PartialProductKey IS NOT NULL")
            .OrderByDescending(p => p.Number("LicenseStatus") == 1)
            .FirstOrDefault();
        var service = Wmi.First("SELECT OA3xOriginalProductKey, OA3xOriginalProductKeyDescription FROM SoftwareLicensingService");

        using var registry = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var installedEdition = registry?.GetValue("EditionID") as string ?? "";
        var caption = edition ?? MachineInfo.ReadWindowsVersion().Edition;

        var firmwareKey = service.Text("OA3xOriginalProductKey");
        var firmwareEdition = EditionInDescription().Match(service.Text("OA3xOriginalProductKeyDescription")) is { Success: true } m
            ? m.Groups[1].Value
            : "";

        if (product is null)
        {
            var fallback = new FieldList { { "Edición instalada", caption } };
            AddFirmwareKey(fallback, firmwareKey, firmwareEdition);
            return new SheetSection("licencia", Title, Glyph, [new SheetGroup("", "", fallback)],
                "No se ha podido leer el estado de la activación", SheetTone.Normal);
        }

        var status = product.Number("LicenseStatus");
        var partialKey = product.Text("PartialProductKey");
        var channel = ChannelInDescription().Match(product.Text("Description")) is { Success: true } c
            ? c.Groups[1].Value.ToUpperInvariant()
            : "";
        var genericEdition = GenericKeyEditions.GetValueOrDefault(partialKey);
        var isDigital = channel == "RETAIL" && genericEdition is not null;

        // La clave instalada se descifra del registro y solo se da por buena si acaba como dice Windows.
        var installedKey = registry?.GetValue("DigitalProductId") is byte[] data ? DecodeProductKey(data) : null;
        if (installedKey is not null && !installedKey.EndsWith(partialKey, StringComparison.OrdinalIgnoreCase)) installedKey = null;

        var activated = status == 1;
        var days = (int)Math.Ceiling(product.Number("GracePeriodRemaining") / 1440.0);
        var (headline, tone) = status switch
        {
            1 => ("Windows está activado", SheetTone.Good),
            2 or 3 or 4 or 6 => ("Windows está en periodo de prueba" + (days == 1 ? ": queda 1 día" : days > 1 ? $": quedan {days} días" : ""), SheetTone.Warning),
            _ => ("Windows no está activado", SheetTone.Bad),
        };

        var fields = new FieldList
        {
            { "Edición instalada", caption },
            { "Tipo de licencia", ChannelText(channel, isDigital) },
        };
        if (isDigital) fields.Add("Clave instalada", $"Genérica de Windows {genericEdition}: la licencia digital no necesita clave");
        else if (installedKey is not null && installedKey.Equals(firmwareKey, StringComparison.OrdinalIgnoreCase)) fields.Add("Clave instalada", "La de la placa");
        else if (installedKey is not null) fields.Add("Clave instalada", installedKey, secret: true);
        else if (partialKey.Length > 0) fields.Add("Clave instalada", $"•••••-•••••-•••••-•••••-{partialKey}", isPrivate: true);
        AddFirmwareKey(fields, firmwareKey, firmwareEdition);

        var note = Advice(activated, channel, isDigital, genericEdition, firmwareKey, firmwareEdition, installedEdition, installedKey is not null);
        return new SheetSection("licencia", Title, Glyph, [new SheetGroup("", "", fields)], headline, tone, note);
    }

    private static void AddFirmwareKey(FieldList fields, string firmwareKey, string firmwareEdition)
    {
        if (firmwareKey.Length == 0)
        {
            fields.Add("Clave de la placa", "Este equipo no trae clave grabada en la placa");
            return;
        }
        fields.Add("Clave de la placa", firmwareKey, secret: true);
        fields.Add("Edición de esa clave", firmwareEdition.Length > 0 ? $"Windows {EditionName(firmwareEdition)}" : "");
    }

    private static string Advice(bool activated, string channel, bool isDigital, string? genericEdition,
        string firmwareKey, string firmwareEdition, string installedEdition, bool hasFullKey)
    {
        var edition = EditionName(firmwareEdition);
        if (firmwareKey.Length > 0)
        {
            if (!activated)
            {
                return $"Con internet, Windows debería activarse solo con la clave de la placa si la edición instalada es {edition}. " +
                       "Si no, en Configuración › Sistema › Activación verás el motivo.";
            }
            var advice = $"Al formatear, instala la edición {edition} de Windows 10 u 11: se activará sola con la clave de la placa, sin escribirla.";
            if (firmwareEdition.Length > 0 && installedEdition.Length > 0 &&
                !firmwareEdition.Equals(installedEdition, StringComparison.OrdinalIgnoreCase))
            {
                advice += $" Ahora tienes instalada otra edición ({EditionName(installedEdition)}): su activación viene de otra licencia.";
            }
            return advice;
        }

        if (!activated) return "En Configuración › Sistema › Activación verás el motivo y podrás escribir una clave.";
        if (isDigital)
        {
            return $"Al reinstalar Windows {genericEdition} en este equipo, se activará solo al conectarse a internet. " +
                   "Si la licencia está vinculada a tu cuenta de Microsoft, también la recuperas iniciando sesión con ella.";
        }
        if (channel.StartsWith("VOLUME", StringComparison.Ordinal)) return "Licencia de empresa: la activación depende de tu organización.";
        if (hasFullKey) return "Apunta la clave instalada (en Overhaul, con el botón «Mostrar»): te hará falta para activar Windows si lo reinstalas.";
        return "";
    }

    private static string ChannelText(string channel, bool isDigital) => channel switch
    {
        "RETAIL" when isDigital => "Licencia digital, vinculada a este equipo",
        "RETAIL" => "Comercial: clave comprada aparte",
        "OEM_DM" => "De fábrica: clave grabada en la placa",
        _ when channel.StartsWith("OEM", StringComparison.Ordinal) => "De fábrica (OEM)",
        "VOLUME_KMSCLIENT" => "Por volumen (KMS de empresa)",
        "VOLUME_MAK" => "Por volumen (MAK de empresa)",
        _ when channel.StartsWith("VOLUME", StringComparison.Ordinal) => "Por volumen (de empresa)",
        _ => channel,
    };

    /// <summary>Nombre comercial de una edición a partir de su identificador interno (Core, Professional…).</summary>
    private static string EditionName(string id) => id switch
    {
        "Core" => "Home",
        "CoreN" => "Home N",
        "CoreSingleLanguage" => "Home Single Language",
        "CoreCountrySpecific" => "Home China",
        "Professional" => "Pro",
        "ProfessionalN" => "Pro N",
        "ProfessionalEducation" => "Pro Education",
        "ProfessionalWorkstation" => "Pro for Workstations",
        _ => id,
    };

    /// <summary>
    /// Descifra la clave de producto instalada a partir del valor DigitalProductId del registro
    /// (formato de Windows 8 en adelante). Devuelve null si los datos no tienen el tamaño esperado.
    /// </summary>
    private static string? DecodeProductKey(byte[] digitalProductId)
    {
        const int keyOffset = 52;
        const string digits = "BCDFGHJKMPQRTVWXY2346789";
        if (digitalProductId.Length < keyOffset + 15) return null;

        var data = (byte[])digitalProductId.Clone();
        var isWindows8OrLater = (data[66] / 6) & 1;
        data[66] = (byte)(data[66] & 0xF7);

        var key = new StringBuilder();
        var last = 0;
        for (var position = 24; position >= 0; position--)
        {
            var current = 0;
            for (var index = 14; index >= 0; index--)
            {
                current = current * 256 + data[index + keyOffset];
                data[index + keyOffset] = (byte)(current / 24);
                current %= 24;
            }
            key.Insert(0, digits[current]);
            last = current;
        }

        var text = key.ToString();
        if (isWindows8OrLater == 1) text = text[1..].Insert(last, "N");
        return string.Join("-", Enumerable.Range(0, 5).Select(i => text.Substring(i * 5, 5)));
    }

    [GeneratedRegex(@"\]\s*([A-Za-z]+)")]
    private static partial Regex EditionInDescription();

    [GeneratedRegex(@"(\w+)\s+channel", RegexOptions.IgnoreCase)]
    private static partial Regex ChannelInDescription();
}
