using System.Management;
using Info = Overhaul.Services.MachineInfo;

namespace Overhaul.Services.Sheet;

/// <summary>
/// Pantallas conectadas, con los datos que cada una da de sí misma (EDID): marca, modelo, tamaño,
/// resolución nativa, frecuencia máxima, conexión y año de fabricación.
/// </summary>
internal static class MonitorSheet
{
    private const string Scope = @"root\wmi";
    private const ulong Unknown = ulong.MaxValue;

    private sealed record NativeMode(int Width, int Height, int MaxHz);

    public static SheetSection? Collect()
    {
        var monitors = Wmi.Query("SELECT InstanceName, ManufacturerName, UserFriendlyName, SerialNumberID, YearOfManufacture " +
                                 "FROM WmiMonitorID WHERE Active = TRUE", Scope)
            .OrderBy(m => m.Text("InstanceName"), StringComparer.OrdinalIgnoreCase) // Siempre en el mismo orden.
            .ToList();
        if (monitors.Count == 0) return null;

        var sizes = ByInstance(Wmi.Query("SELECT InstanceName, MaxHorizontalImageSize, MaxVerticalImageSize FROM WmiMonitorBasicDisplayParams", Scope));
        var connections = ByInstance(Wmi.Query("SELECT InstanceName, VideoOutputTechnology FROM WmiMonitorConnectionParams", Scope));
        var modes = Wmi.Select("SELECT InstanceName, PreferredMonitorSourceModeIndex, MonitorSourceModes FROM WmiMonitorListedSupportedSourceModes",
                Scope, obj => (Instance: obj["InstanceName"]?.ToString() ?? "", Mode: ReadNativeMode(obj)))
            .Where(m => m.Mode is not null)
            .GroupBy(m => m.Instance, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Mode!, StringComparer.OrdinalIgnoreCase);

        var groups = new List<SheetGroup>();
        foreach (var monitor in monitors)
        {
            var instance = monitor.Text("InstanceName");
            var brand = Brand(Decode(monitor.Value("ManufacturerName")));
            var model = Decode(monitor.Value("UserFriendlyName"));
            var connection = connections.TryGetValue(instance, out var c) ? c.Number("VideoOutputTechnology") : Unknown;
            var isInternal = connection is 6 or 11 or 13 or 0x80000000;
            var title = model.Length > 0 ? Info.JoinBrand(brand, model)
                : isInternal ? "Pantalla integrada"
                : brand.Length > 0 ? $"Monitor {brand}" : "Monitor";

            var inches = sizes.TryGetValue(instance, out var s)
                ? Diagonal(s.Number("MaxHorizontalImageSize"), s.Number("MaxVerticalImageSize"))
                : 0;
            modes.TryGetValue(instance, out var mode);
            var subtitle = Info.JoinParts(
                inches > 0 ? $"{inches.ToString("0.#", Info.Spanish)}″" : "",
                mode is null ? "" : $"{mode.Width} × {mode.Height}{ResolutionName(mode.Width, mode.Height)}",
                mode is { MaxHz: > 0 } ? $"hasta {mode.MaxHz} Hz" : "");

            var serial = Decode(monitor.Value("SerialNumberID"));
            var year = monitor.Number("YearOfManufacture");
            var fields = new FieldList
            {
                { "Conexión", ConnectionText(connection) },
                { "Fabricante", brand },
                { "Fabricada en", year is > 1990 and < 2100 ? year.ToString(Info.Spanish) : "" },
                { "Nº de serie", FieldList.Private(serial.Trim('0').Length > 0 ? serial : "") },
            };
            groups.Add(new SheetGroup(title, subtitle, fields));
        }
        return new SheetSection("pantallas", groups.Count == 1 ? "Pantalla" : "Pantallas", "", groups,
            Note: "El tamaño en pulgadas es aproximado: la pantalla lo informa en centímetros enteros.");
    }

    private static Dictionary<string, WmiRow> ByInstance(List<WmiRow> rows) => rows
        .GroupBy(r => r.Text("InstanceName"), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolución nativa (el modo preferido del monitor) y la frecuencia más alta que admite con ella.</summary>
    private static NativeMode? ReadNativeMode(ManagementBaseObject monitor)
    {
        if (monitor["MonitorSourceModes"] is not ManagementBaseObject[] { Length: > 0 } sourceModes) return null;

        var modes = sourceModes
            .Select(m => (Width: ToInt(m["HorizontalActivePixels"]), Height: ToInt(m["VerticalActivePixels"]), Hz: Refresh(m)))
            .ToList();
        var index = ToInt(monitor["PreferredMonitorSourceModeIndex"]);
        var preferred = index >= 0 && index < modes.Count ? modes[index] : modes.MaxBy(m => (long)m.Width * m.Height);
        if (preferred.Width <= 0 || preferred.Height <= 0) return null;

        var maxHz = modes.Where(m => m.Width == preferred.Width && m.Height == preferred.Height).Max(m => m.Hz);
        return new NativeMode(preferred.Width, preferred.Height, maxHz);
    }

    private static int Refresh(ManagementBaseObject mode)
    {
        var numerator = ToDouble(mode["VerticalRefreshRateNumerator"]);
        var denominator = ToDouble(mode["VerticalRefreshRateDenominator"]);
        return denominator > 0 ? (int)Math.Round(numerator / denominator) : 0;
    }

    private static int ToInt(object? value) => (int)ToDouble(value);

    private static double ToDouble(object? value)
    {
        try
        {
            return value is null ? 0 : Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Los textos del EDID llegan como números UInt16 terminados en cero.</summary>
    private static string Decode(object? value) => value is ushort[] chars
        ? new string(chars.TakeWhile(c => c != 0).Select(c => (char)c).ToArray()).Trim()
        : "";

    /// <summary>Diagonal en pulgadas a partir del ancho y el alto en centímetros.</summary>
    private static double Diagonal(ulong widthCm, ulong heightCm) =>
        widthCm == 0 || heightCm == 0 ? 0 : Math.Round(Math.Sqrt(widthCm * widthCm + heightCm * heightCm) / 2.54, 1);

    private static string ResolutionName(int width, int height) => (width, height) switch
    {
        (1280, 720) or (1366, 768) => " (HD)",
        (1600, 900) => " (HD+)",
        (1920, 1080) => " (Full HD)",
        (1920, 1200) => " (WUXGA)",
        (2560, 1080) => " (UW Full HD)",
        (2560, 1440) => " (QHD)",
        (2560, 1600) => " (WQXGA)",
        (3440, 1440) => " (UWQHD)",
        (3840, 2160) => " (4K)",
        (5120, 2880) => " (5K)",
        (7680, 4320) => " (8K)",
        _ => "",
    };

    private static string ConnectionText(ulong technology) => technology switch
    {
        0 => "VGA",
        4 => "DVI",
        5 => "HDMI",
        10 => "DisplayPort (o USB-C)",
        6 or 11 or 13 or 0x80000000 => "Integrada en el equipo",
        15 => "Inalámbrica (Miracast)",
        16 => "Adaptador USB o base de conexión",
        _ => "",
    };

    /// <summary>El EDID da el fabricante como un código de tres letras (PNP ID). Se traducen los habituales.</summary>
    private static string Brand(string code) => code.ToUpperInvariant() switch
    {
        "" => "",
        "ACI" or "AUS" => "ASUS",
        "ACR" => "Acer",
        "AOC" => "AOC",
        "APP" => "Apple",
        "AUO" => "AU Optronics",
        "BNQ" => "BenQ",
        "BOE" => "BOE",
        "CMN" => "Innolux",
        "DEL" => "Dell",
        "EIZ" => "EIZO",
        "GBT" => "Gigabyte",
        "GSM" => "LG",
        "HPN" or "HWP" => "HP",
        "IVM" => "iiyama",
        "IVO" => "InfoVision",
        "LEN" => "Lenovo",
        "LGD" => "LG Display",
        "MSI" => "MSI",
        "NEC" => "NEC",
        "PHL" => "Philips",
        "SAM" or "SEC" => "Samsung",
        "SDC" => "Samsung Display",
        "SHP" => "Sharp",
        "SNY" => "Sony",
        "VSC" => "ViewSonic",
        "XMI" => "Xiaomi",
        _ => code,
    };
}
