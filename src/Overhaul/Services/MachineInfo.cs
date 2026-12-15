using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Overhaul.Services;

/// <summary>Un dato para mostrar: valor principal y detalle secundario (opcional).</summary>
public sealed record SpecItem(string Title, string Detail = "");

/// <summary>Identificador del equipo para logs e informes, apto para nombres de archivo.</summary>
public sealed record MachineId(string Id, bool FromBios);

/// <summary>
/// Windows tal y como se enseña: edición sin «Microsoft» (Windows 11 Pro), versión (24H2), compilación con su
/// revisión (26100.2605), arquitectura y fecha de instalación (o de la última actualización grande).
/// </summary>
internal sealed record WindowsVersion(string Edition, string Release, string Build, string Architecture, DateTime? Installed);

/// <summary>Resumen del equipo en el que se está ejecutando Overhaul, ya preparado para mostrar.</summary>
public sealed partial record MachineInfo(
    string ComputerName,
    string ManufacturerModel,
    string SerialNumber,
    bool IsAdministrator,
    bool IsLaptop,
    SpecItem Windows,
    SpecItem Processor,
    SpecItem Memory,
    IReadOnlyList<SpecItem> Graphics,
    IReadOnlyList<SpecItem> Storage,
    SpecItem Motherboard)
{
    public const string NotAvailable = "No disponible";

    public string Permissions => IsAdministrator ? "Administrador" : "Sin permisos de administrador";

    private static Task<MachineInfo>? _current;

    /// <summary>Detecta la información una sola vez por sesión, en segundo plano, y la reutiliza.</summary>
    public static Task<MachineInfo> GetAsync() => _current ??= Task.Run(Collect);

    public static MachineInfo Collect()
    {
        var system = Wmi.First("SELECT Manufacturer, Model, PCSystemType FROM Win32_ComputerSystem");
        var bios = Wmi.First("SELECT SerialNumber, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS");

        return new MachineInfo(
            ComputerName: Environment.MachineName,
            ManufacturerModel: DetectManufacturerModel(system),
            SerialNumber: OrNotAvailable(Clean(bios.Text("SerialNumber"))),
            IsAdministrator: Elevation.IsAdministrator(),
            IsLaptop: DetectIsLaptop(system),
            Windows: DetectWindows(),
            Processor: DetectProcessor(),
            Memory: DetectMemory(),
            Graphics: DetectGraphics(),
            Storage: DetectStorage(),
            Motherboard: DetectMotherboard(bios));
    }

    // Tipos de caja de un portátil (Win32_SystemEnclosure.ChassisTypes): portátil, notebook, de mano, subnotebook,
    // tableta, convertible y desmontable.
    private static readonly HashSet<ushort> LaptopChassis = [8, 9, 10, 11, 14, 30, 31, 32];

    /// <summary>
    /// Si es un portátil (o una tableta o un 2 en 1): PCSystemType 2 (móvil) u 8 (pizarra), o una caja de portátil. Muchas
    /// tabletas y convertibles solo lo dicen en la caja.
    /// </summary>
    internal static bool DetectIsLaptop(WmiRow system)
    {
        if (system.Number("PCSystemType") is 2 or 8) return true;
        var chassis = Wmi.First("SELECT ChassisTypes FROM Win32_SystemEnclosure").Value("ChassisTypes") as ushort[] ?? [];
        return chassis.Any(LaptopChassis.Contains);
    }

    internal static string DetectManufacturerModel(WmiRow system)
    {
        var manufacturer = Clean(system.Text("Manufacturer"));
        var model = Clean(system.Text("Model"));

        // Lenovo guarda en Model un código (20XW00ABSP) y el nombre comercial en Win32_ComputerSystemProduct.Version.
        if (manufacturer.Equals("LENOVO", StringComparison.OrdinalIgnoreCase))
        {
            manufacturer = "Lenovo";
            var commercialName = Clean(Wmi.First("SELECT Version FROM Win32_ComputerSystemProduct").Text("Version"));
            if (commercialName.Length > 0 && !commercialName.Equals(model, StringComparison.OrdinalIgnoreCase))
            {
                model = model.Length > 0 ? $"{commercialName} ({model})" : commercialName;
            }
        }
        return OrNotAvailable(JoinBrand(manufacturer, model));
    }

    private static SpecItem DetectWindows()
    {
        var windows = ReadWindowsVersion();
        return new SpecItem(windows.Edition, JoinParts(windows.Release, $"compilación {windows.Build}", windows.Architecture));
    }

    /// <summary>La versión de Windows. La usan Inicio, la ficha del equipo y la licencia.</summary>
    internal static WindowsVersion ReadWindowsVersion()
    {
        var os = Wmi.First("SELECT Caption, InstallDate FROM Win32_OperatingSystem");
        var caption = os.Text("Caption").Trim();
        if (caption.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase)) caption = caption["Microsoft ".Length..];

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (caption.Length == 0) caption = key?.GetValue("ProductName") as string ?? "Windows";
        var release = key?.GetValue("DisplayVersion") as string ?? key?.GetValue("ReleaseId") as string ?? "";
        var build = key?.GetValue("CurrentBuild") as string ?? Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture);
        if (key?.GetValue("UBR") is int ubr) build += "." + ubr.ToString(CultureInfo.InvariantCulture);

        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "64 bits",
            Architecture.X86 => "32 bits",
            Architecture.Arm64 => "ARM64",
            var other => other.ToString(),
        };
        return new WindowsVersion(caption, release, build, architecture, Wmi.Date(os.Text("InstallDate")));
    }

    private static Task<MachineId>? _machineId;

    /// <summary>El ID del equipo, detectado una sola vez por sesión.</summary>
    public static Task<MachineId> GetMachineIdAsync() => _machineId ??= Task.Run(DetectMachineId);

    /// <summary>Número de serie de la BIOS o, si la placa no trae uno válido, el nombre del equipo.</summary>
    public static MachineId DetectMachineId()
    {
        var serial = Clean(Wmi.First("SELECT SerialNumber FROM Win32_BIOS").Text("SerialNumber"));
        var id = UnsafeFileNameChars().Replace(serial.Length > 0 ? serial : Environment.MachineName, "_");
        return new MachineId(id, FromBios: serial.Length > 0);
    }

    private static SpecItem DetectProcessor()
    {
        var cpus = Wmi.Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
        if (cpus.Count == 0) return new SpecItem(NotAvailable);

        var name = CleanProcessorName(cpus[0].Text("Name"));
        if (cpus.Count > 1) name = $"{cpus.Count} × {name}";

        var cores = cpus.Sum(c => (long)c.Number("NumberOfCores"));
        var threads = cpus.Sum(c => (long)c.Number("NumberOfLogicalProcessors"));
        return new SpecItem(name, cores > 0 ? $"{cores} núcleos · {threads} hilos" : "");
    }

    private static SpecItem DetectMemory()
    {
        var modules = Wmi.Query("SELECT Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory");
        var total = modules.Aggregate(0UL, (sum, m) => sum + m.Number("Capacity"));
        if (total == 0)
        {
            // Algunas máquinas virtuales no informan de los módulos.
            total = Wmi.First("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem").Number("TotalPhysicalMemory");
            return new SpecItem(total > 0 ? FormatBinarySize(total) : NotAvailable);
        }

        var type = modules.Select(m => MemoryType(m.Number("SMBIOSMemoryType"))).FirstOrDefault(t => t.Length > 0) ?? "";
        var speed = modules.Max(m =>
        {
            var configured = m.Number("ConfiguredClockSpeed");
            return configured > 0 ? configured : m.Number("Speed");
        });
        return new SpecItem(
            FormatBinarySize(total),
            JoinParts(type, speed > 0 ? $"{speed} MT/s" : "", modules.Count == 1 ? "1 módulo" : $"{modules.Count} módulos"));
    }

    private static IReadOnlyList<SpecItem> DetectGraphics()
    {
        var videoMemory = VideoMemoryByAdapter();
        var adapters = Wmi.Query("SELECT Name, DriverVersion FROM Win32_VideoController")
            .Where(g => g.Text("Name").Length > 0 && !g.Text("Name").Contains("Remote Display", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(g => g.Text("Name"), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var name = CleanDeviceName(g.Text("Name"));
                var memory = videoMemory.TryGetValue(g.Text("Name"), out var bytes) ? FormatBinarySize(bytes) : "";
                var driver = g.Text("DriverVersion");
                return new SpecItem(name, JoinParts(memory, driver.Length > 0 ? $"driver {driver}" : ""));
            })
            .ToList();
        return adapters.Count > 0 ? adapters : [new SpecItem(NotAvailable)];
    }

    /// <summary>
    /// Memoria dedicada de cada adaptador, leída del registro del driver.
    /// (Win32_VideoController.AdapterRAM no sirve: se queda en 4 GB como máximo.)
    /// </summary>
    internal static Dictionary<string, ulong> VideoMemoryByAdapter()
    {
        var result = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var displayClass = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (displayClass is null) return result;

            foreach (var subKeyName in displayClass.GetSubKeyNames().Where(n => n.All(char.IsDigit)))
            {
                try
                {
                    using var adapter = displayClass.OpenSubKey(subKeyName);
                    if (adapter?.GetValue("DriverDesc") is not string description) continue;

                    ulong bytes = adapter.GetValue("HardwareInformation.qwMemorySize") switch
                    {
                        long qword => (ulong)qword,
                        byte[] raw when raw.Length >= 8 => BitConverter.ToUInt64(raw),
                        _ => adapter.GetValue("HardwareInformation.MemorySize") switch
                        {
                            int dword => (uint)dword,
                            byte[] raw when raw.Length >= 4 => BitConverter.ToUInt32(raw),
                            _ => 0u,
                        },
                    };
                    if (bytes > 0) result[description] = bytes;
                }
                catch (Exception)
                {
                    // Subclave sin permisos de lectura: se ignora.
                }
            }
        }
        catch (Exception)
        {
            // Sin acceso al registro: la memoria de vídeo es opcional.
        }
        return result;
    }

    private static IReadOnlyList<SpecItem> DetectStorage()
    {
        // MSFT_PhysicalDisk distingue SSD/HDD y el bus (NVMe, SATA…).
        var items = InternalDisks("FriendlyName, Size, MediaType")
            .Select(d => new SpecItem(
                JoinParts(FormatDecimalSize(d.Number("Size")),
                    $"{DiskMediaType(d.Number("MediaType"))} {DiskBusType(d.Number("BusType"))}".Trim()),
                d.Text("FriendlyName")))
            .ToList();

        if (items.Count == 0)
        {
            items = Wmi.Query("SELECT Model, Size, InterfaceType FROM Win32_DiskDrive")
                .Where(d => !d.Text("InterfaceType").Equals("USB", StringComparison.OrdinalIgnoreCase))
                .Select(d => new SpecItem(JoinParts(FormatDecimalSize(d.Number("Size")), d.Text("InterfaceType")), d.Text("Model")))
                .ToList();
        }
        return items.Count > 0 ? items : [new SpecItem(NotAvailable)];
    }

    /// <summary>
    /// Los discos del equipo según MSFT_PhysicalDisk, por número de disco. Se omiten USB, tarjetas SD/MMC y discos
    /// virtuales montados (VHD/ISO), que no forman parte del equipo (entre ellos, el propio USB de Overhaul).
    /// Lo usan Inicio, la ficha y el chequeo, para que cuenten los mismos discos. columns: lo que haga falta
    /// además de DeviceId y BusType.
    /// </summary>
    internal static List<WmiRow> InternalDisks(string columns) =>
        Wmi.Query($"SELECT DeviceId, BusType, {columns} FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage")
            .Where(d => d.Number("BusType") is not (7 or 12 or 13 or 15)) // USB, SD, MMC y disco virtual
            .OrderBy(d => d.Number("DeviceId"))
            .ToList();

    // Tipos de tarjeta de red (NdisPhysicalMedium de MSFT_NetAdapter).
    internal const ulong EthernetMedium = 14; // 802.3
    internal const ulong WifiMedium = 9;      // 802.11

    /// <summary>Velocidad de enlace de una tarjeta de red: 1 Gb/s, 100 Mb/s…</summary>
    internal static string LinkSpeed(ulong bitsPerSecond)
    {
        var mbps = bitsPerSecond / 1e6;
        return mbps >= 1000 ? $"{(mbps / 1000).ToString("0.#", Spanish)} Gb/s" : $"{mbps.ToString("0", Spanish)} Mb/s";
    }

    /// <summary>Un número con la palabra en singular o plural: «1 driver», «3 drivers».</summary>
    internal static string Plural(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";

    /// <summary>La primera letra en mayúscula: «lunes, 3 de…» → «Lunes, 3 de…».</summary>
    internal static string Capitalize(string text) =>
        text.Length == 0 ? text : char.ToUpper(text[0], Spanish) + text[1..];

    private static SpecItem DetectMotherboard(WmiRow bios)
    {
        var board = Wmi.First("SELECT Manufacturer, Product FROM Win32_BaseBoard");
        var name = OrNotAvailable(JoinBrand(Clean(board.Text("Manufacturer")), Clean(board.Text("Product"))));

        // ReleaseDate llega en formato CIM: 20240312000000.000000+000
        var date = bios.Text("ReleaseDate");
        var biosDate = date.Length >= 8 && DateTime.TryParseExact(date[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed) ? parsed.ToString("dd/MM/yyyy", Spanish) : "";
        var biosVersion = Clean(bios.Text("SMBIOSBIOSVersion"));
        return new SpecItem(name, biosVersion.Length > 0 ? JoinParts($"BIOS {biosVersion}", biosDate) : "");
    }

    // ---- Utilidades de formato ----

    /// <summary>Nombre del procesador sin (R), (TM) ni la palabra CPU delante de la frecuencia.</summary>
    internal static string CleanProcessorName(string name) =>
        Spaces().Replace(CpuWordBeforeFrequency().Replace(TrademarkNoise().Replace(name, ""), " @"), " ").Trim();

    /// <summary>Nombre de un dispositivo sin (R), (TM) ni espacios de más.</summary>
    internal static string CleanDeviceName(string name) => Spaces().Replace(TrademarkNoise().Replace(name, ""), " ").Trim();

    internal static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");

    /// <summary>
    /// La marca, tal cual la da Windows, y el modelo del equipo. En los Lenovo el modelo es un código (20XW…) y el nombre
    /// comercial (ThinkPad X1…) va en la versión, así que el modelo lleva las dos cosas.
    /// </summary>
    internal static (string Manufacturer, string Model) ComputerModel()
    {
        var system = Wmi.First("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
        var product = Wmi.First("SELECT Version FROM Win32_ComputerSystemProduct");
        return (system.Text("Manufacturer"), $"{Clean(system.Text("Model"))} {Clean(product.Text("Version"))}".Trim());
    }

    /// <summary>Tamaño en GB/TB decimales, como lo anuncian los fabricantes de discos.</summary>
    internal static string FormatDecimalSize(ulong bytes)
    {
        if (bytes == 0) return "";
        var gb = bytes / 1e9;
        return gb >= 1000
            ? (gb / 1000).ToString("0.#", Spanish) + " TB"
            : gb.ToString("0", Spanish) + " GB";
    }

    /// <summary>Tamaño en GB (o MB) binarios, como se anuncia la memoria RAM y la de vídeo.</summary>
    internal static string FormatBinarySize(ulong bytes)
    {
        var gb = bytes / (double)(1UL << 30);
        if (gb < 1) return (bytes >> 20).ToString(Spanish) + " MB";
        return Math.Abs(gb - Math.Round(gb)) < 0.05
            ? Math.Round(gb).ToString("0", Spanish) + " GB"
            : gb.ToString("0.#", Spanish) + " GB";
    }

    internal static string MemoryType(ulong smbiosType) => smbiosType switch
    {
        20 => "DDR",
        21 => "DDR2",
        24 => "DDR3",
        26 => "DDR4",
        28 => "LPDDR2",
        29 => "LPDDR3",
        30 => "LPDDR4",
        34 => "DDR5",
        35 => "LPDDR5",
        _ => "",
    };

    internal static string DiskMediaType(ulong mediaType) => mediaType switch
    {
        3 => "HDD",
        4 => "SSD",
        5 => "SCM",
        _ => "",
    };

    internal static string DiskBusType(ulong busType) => busType switch
    {
        3 => "ATA",
        8 => "RAID",
        10 => "SAS",
        11 => "SATA",
        14 => "virtual",
        17 => "NVMe",
        _ => "",
    };

    /// <summary>Une marca y modelo sin repetir la marca si el modelo ya la incluye.</summary>
    internal static string JoinBrand(string brand, string model)
    {
        if (brand.Length == 0) return model;
        if (model.Length == 0) return brand;
        return model.StartsWith(brand, StringComparison.OrdinalIgnoreCase) ? model : $"{brand} {model}";
    }

    internal static string JoinParts(params string[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    internal static string OrNotAvailable(string value) => value.Length > 0 ? value : NotAvailable;

    /// <summary>Descarta los valores de relleno que traen muchas placas ("To be filled by O.E.M.", "Default string"…).</summary>
    internal static string Clean(string value)
    {
        value = value.Trim();
        return value.Length == 0 || Placeholder().IsMatch(value) ? "" : value;
    }

    [GeneratedRegex(@"^(?:(.)\1*|none|null|n/?a|unknown|invalid|empty|default string|" +
                    @"system (?:serial number|manufacturer|product name|version)|chassis serial number|" +
                    @"base board serial number|serial ?number|to be filled by o\.?e\.?m\.?|o\.?e\.?m\.?|" +
                    @"not (?:specified|applicable|available|defined)|x\.x|123456789|0123456789|1234567890)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\((?:R|TM|C)\)|[®™]", RegexOptions.IgnoreCase)]
    private static partial Regex TrademarkNoise();

    [GeneratedRegex(@"\s+CPU\s+@")]
    private static partial Regex CpuWordBeforeFrequency();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeFileNameChars();
}
