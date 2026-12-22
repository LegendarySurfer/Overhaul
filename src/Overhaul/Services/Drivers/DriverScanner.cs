using System.Text.RegularExpressions;

namespace Overhaul.Services.Drivers;

/// <summary>A qué componente pertenece un driver, en el orden en que se muestran.</summary>
public enum DriverCategory { Missing, Graphics, Chipset, Network, Bluetooth, Audio, Storage, Firmware, Other }

/// <summary>Un dispositivo físico del equipo con su driver (o sin él).</summary>
/// <param name="HardwareIds">Sus identificadores de hardware y compatibles, del más concreto al más general.</param>
/// <param name="ErrorCode">El código de error de Windows: 0 si funciona, 28 si no tiene driver.</param>
/// <param name="IsGeneric">Si usa un driver de Microsoft en lugar del de su fabricante.</param>
public sealed record DeviceDriver(
    string DeviceId,
    string Name,
    DriverCategory Category,
    string Provider,
    string Version,
    DateTime? Date,
    string InfName,
    IReadOnlyList<string> HardwareIds,
    int ErrorCode,
    bool IsGeneric)
{
    /// <summary>El bus por el que está conectado: PCI, USB, HDAUDIO, ACPI…</summary>
    public string Bus => DeviceId.Split('\\')[0];
}

/// <summary>El equipo: su nombre para mostrar, la marca, si es portátil y la BIOS.</summary>
/// <param name="Brand">Fabricante del equipo, normalizado (Dell, HP, Lenovo…); vacío si no se sabe.</param>
/// <param name="IsCustomBuilt">Montado por piezas: sin modelo de equipo, solo con el de la placa base.</param>
public sealed record DriverMachine(string Name, string Brand, bool IsLaptop, string BiosVersion, DateTime? BiosDate, bool IsCustomBuilt);

public sealed record DriverInventory(DriverMachine Machine, IReadOnlyList<DeviceDriver> Devices);

/// <summary>
/// Lee los drivers del equipo: los dispositivos físicos (no los virtuales ni las partes lógicas de otros), agrupados
/// por componente, con la versión y la fecha de su driver y quién lo publica. También los que no tienen driver.
/// </summary>
internal static partial class DriverScanner
{
    // Clases que no interesan: partes lógicas de otros dispositivos o piezas que siempre usan el driver de Windows.
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SoftwareComponent", "SoftwareDevice", "Extension", "PrintQueue", "Printer", "Volume", "VolumeSnapshot",
        "AudioEndpoint", "AudioProcessingObject", "Processor", "Computer", "DiskDrive", "CDROM", "Monitor", "Keyboard",
        "Mouse", "UCMClient", "LegacyDriver", "WPD", "Battery", "SecurityDevices",
    };

    // Buses de dispositivos que no son piezas del equipo: virtuales, creados por software o partes de otro dispositivo.
    private static readonly HashSet<string> VirtualBuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ROOT", "SWD", "SW", "BTHENUM", "BTHLE", "BTHLEDEVICE", "BTH", "STORAGE", "SCSI", "UMB", "WPDBUSENUMROOT",
        "TS_USB_HUB", "TERMINPUT_BUS", "MMDEVAPI", "VMBUS", "HTREE", "DISPLAY", "COMPOSITEBATTERY", "LPTENUM",
        "RDCAMERA_BUS", "SWC",
    };

    public static DriverInventory Scan()
    {
        var drivers = new Dictionary<string, WmiRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Wmi.Query("SELECT DeviceID, DeviceName, DeviceClass, DriverProviderName, DriverVersion, DriverDate, InfName FROM Win32_PnPSignedDriver"))
        {
            if (row.Text("DeviceID") is { Length: > 0 } id) drivers.TryAdd(id, row);
        }

        var devices = new List<DeviceDriver>();
        foreach (var entity in Wmi.Query("SELECT PNPDeviceID, Name, PNPClass, ConfigManagerErrorCode, HardwareID, CompatibleID FROM Win32_PnPEntity"))
        {
            var id = entity.Text("PNPDeviceID");
            if (id.Length == 0 || IsVirtual(id)) continue;

            // 22 = desactivado a mano; 45 = no conectado ahora mismo.
            var code = (int)entity.Number("ConfigManagerErrorCode");
            if (code is 22 or 45) continue;

            var ids = Strings(entity.Value("HardwareID")).Concat(Strings(entity.Value("CompatibleID"))).ToList();
            var name = MachineInfo.CleanDeviceName(entity.Text("Name"));
            if (code == 28)
            {
                devices.Add(new DeviceDriver(id, name.Length > 0 ? name : "Dispositivo desconocido", DriverCategory.Missing,
                    "", "", null, "", ids, code, false));
                continue;
            }

            if (!drivers.TryGetValue(id, out var driver)) continue;
            var provider = driver.Text("DriverProviderName");
            var isMicrosoft = provider.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase);
            var deviceClass = driver.Text("DeviceClass") is { Length: > 0 } c ? c : entity.Text("PNPClass");
            if (Categorize(deviceClass, isMicrosoft) is not { } category) continue;

            if (name.Length == 0) name = MachineInfo.CleanDeviceName(driver.Text("DeviceName"));
            devices.Add(new DeviceDriver(id, name, category, ShortVendor(provider), driver.Text("DriverVersion"),
                Wmi.Date(driver.Text("DriverDate")), driver.Text("InfName"), ids, code, isMicrosoft));
        }

        Log.Debug($"Drivers: {devices.Count} dispositivos físicos, {devices.Count(d => d.Category == DriverCategory.Missing)} sin driver.");
        return new DriverInventory(Machine.Value, devices);
    }

    /// <summary>
    /// El componente de un driver según su clase, o null si no se muestra. Los drivers de Microsoft solo se muestran en
    /// las piezas que deberían llevar el de su fabricante (gráfica, red, bluetooth, sonido) y en los discos.
    /// </summary>
    private static DriverCategory? Categorize(string deviceClass, bool isMicrosoft) => deviceClass.ToUpperInvariant() switch
    {
        "DISPLAY" => DriverCategory.Graphics,
        "NET" => DriverCategory.Network,
        "BLUETOOTH" => DriverCategory.Bluetooth,
        "MEDIA" => DriverCategory.Audio,
        "SCSIADAPTER" or "HDC" => DriverCategory.Storage,
        "FIRMWARE" => isMicrosoft ? null : DriverCategory.Firmware,
        "SYSTEM" => isMicrosoft ? null : DriverCategory.Chipset,
        _ => isMicrosoft || IgnoredClasses.Contains(deviceClass) ? null : DriverCategory.Other,
    };

    /// <summary>El componente que corresponde a la clase de un driver de Windows Update (Display, Net, Firmware…).</summary>
    public static DriverCategory CategoryOf(string driverClass) => Categorize(driverClass, isMicrosoft: false) ?? DriverCategory.Other;

    private static bool IsVirtual(string deviceId)
    {
        var bus = deviceId.Split('\\')[0];
        return bus.StartsWith('{') || VirtualBuses.Contains(bus);
    }

    private static IEnumerable<string> Strings(object? value) => value is string[] items ? items.Where(i => i.Length > 0) : [];

    /// <summary>
    /// El equipo (marca, modelo, BIOS) no cambia mientras Overhaul está abierto: se lee una vez. Si falla, no se guarda el
    /// error: se vuelve a intentar la vez siguiente.
    /// </summary>
    private static readonly Lazy<DriverMachine> Machine = new(ReadMachine, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>El equipo, sin leer sus drivers (la primera vez consulta WMI: llámalo fuera del hilo de la ventana).</summary>
    public static DriverMachine ReadMachineInfo() => Machine.Value;

    private static DriverMachine ReadMachine()
    {
        var system = Wmi.First("SELECT Manufacturer, Model, PCSystemType FROM Win32_ComputerSystem");
        var bios = Wmi.First("SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS");
        var isLaptop = MachineInfo.DetectIsLaptop(system);

        // En un equipo montado por piezas no hay modelo («System Product Name»): se muestra la placa base.
        var name = MachineInfo.Clean(system.Text("Model")).Length > 0 ? MachineInfo.DetectManufacturerModel(system) : "";
        var customBuilt = name.Length == 0 || name == MachineInfo.NotAvailable;
        if (customBuilt)
        {
            var board = Wmi.First("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            var boardName = string.Join(" ", new[] { ShortVendor(MachineInfo.Clean(board.Text("Manufacturer"))), MachineInfo.Clean(board.Text("Product")) }
                .Where(p => p.Length > 0));
            name = boardName.Length > 0 ? $"Equipo con placa {boardName}" : "Equipo sin marca ni modelo";
        }

        // «Dell Inc. Precision 3640 Tower» → «Dell Precision 3640 Tower».
        var manufacturer = MachineInfo.Clean(system.Text("Manufacturer"));
        var brand = Brand(manufacturer);
        if (manufacturer.Length > 0 && brand.Length > 0 && name.StartsWith(manufacturer + " ", StringComparison.OrdinalIgnoreCase))
        {
            name = brand + name[manufacturer.Length..];
        }

        return new DriverMachine(name, brand, isLaptop,
            MachineInfo.Clean(bios.Text("SMBIOSBIOSVersion")), Wmi.Date(bios.Text("ReleaseDate")), customBuilt);
    }

    /// <summary>La marca del equipo, normalizada: «Dell Inc.» → Dell, «Hewlett-Packard» → HP, «LENOVO» → Lenovo.</summary>
    internal static string Brand(string manufacturer)
    {
        var clean = MachineInfo.Clean(manufacturer);
        return clean.ToLowerInvariant() switch
        {
            var m when m.StartsWith("dell") => "Dell",
            var m when m.StartsWith("hp") || m.StartsWith("hewlett") => "HP",
            var m when m.StartsWith("lenovo") => "Lenovo",
            _ => ShortVendor(clean),
        };
    }

    /// <summary>
    /// Nombre corto de un fabricante: «Intel(R) Corporation» → Intel, «Realtek Semiconductor Corp.» → Realtek,
    /// «Advanced Micro Devices, Inc.» → AMD, «DELL INC» → Dell.
    /// </summary>
    private static string ShortVendor(string vendor)
    {
        var text = MachineInfo.CleanDeviceName(vendor);
        foreach (var (key, name) in KnownVendors)
        {
            if (text.Contains(key, StringComparison.OrdinalIgnoreCase)) return name;
        }
        text = CompanySuffix().Replace(text, "").Trim().TrimEnd(',', '.').Trim();
        // Los que vienen en mayúsculas («REALTEK») se pasan a «Realtek», salvo las siglas cortas (HP, ASUS…).
        return text.Length > 4 && text == text.ToUpperInvariant()
            ? string.Join(" ", text.Split(' ').Select(w => w.Length > 4 ? w[0] + w[1..].ToLowerInvariant() : w))
            : text;
    }

    private static readonly (string Key, string Name)[] KnownVendors =
    [
        ("Advanced Micro Devices", "AMD"), ("AMD", "AMD"), ("NVIDIA", "NVIDIA"), ("Intel", "Intel"), ("Realtek", "Realtek"),
        ("Microsoft", "Microsoft"), ("Qualcomm", "Qualcomm"), ("Broadcom", "Broadcom"), ("MediaTek", "MediaTek"),
        ("Dell", "Dell"), ("Hewlett", "HP"), ("Lenovo", "Lenovo"), ("ASUSTeK", "ASUS"), ("Micro-Star", "MSI"),
        ("Gigabyte", "Gigabyte"), ("ASRock", "ASRock"), ("Synaptics", "Synaptics"), ("ELAN", "ELAN"),
        ("Marvell", "Marvell"), ("ASMedia", "ASMedia"), ("Renesas", "Renesas"), ("Samsung", "Samsung"),
        ("Conexant", "Conexant"), ("Waves", "Waves"), ("Killer", "Killer"), ("Logitech", "Logitech"),
    ];

    [GeneratedRegex(@"\b(?:Corporation|Corp\.?|Inc\.?|Incorporated|Co\.?,? ?Ltd\.?|Ltd\.?|Limited|GmbH|S\.?A\.?|Semiconductor|Technology|Technologies|International)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex CompanySuffix();
}
