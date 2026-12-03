using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Info = Overhaul.Services.MachineInfo;

namespace Overhaul.Services.Sheet;

/// <summary>
/// Reúne la ficha completa del equipo. Todo es de solo lectura y nada lanza excepciones:
/// si una tarjeta no se puede leer, no aparece y queda anotado en el registro.
/// </summary>
internal static partial class SheetCollector
{
    private const ulong Ethernet = 14; // NdisPhysicalMedium 802.3
    private const ulong Wifi = 9;      // NdisPhysicalMedium 802.11

    private static Task<MachineSheet>? _current;

    /// <summary>La ficha de esta sesión. Se lee una vez (tarda unos segundos) salvo que se pida releerla.</summary>
    public static Task<MachineSheet> GetAsync(bool reload = false)
    {
        if (reload || _current is null || _current.IsFaulted) _current = Task.Run(Collect);
        return _current;
    }

    private static MachineSheet Collect()
    {
        var system = Wmi.First("SELECT Manufacturer, Model, PCSystemType, HypervisorPresent FROM Win32_ComputerSystem");
        var bios = Wmi.First("SELECT Manufacturer, SerialNumber, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS");
        var hasBattery = Wmi.Query("SELECT DeviceID FROM Win32_Battery").Count > 0;
        var machineId = Info.GetMachineIdAsync().GetAwaiter().GetResult().Id;

        var sections = new[]
        {
            Read("Windows", WindowsSection),
            Read("Equipo y placa base", () => MachineSection(system, bios)),
            Read("Procesador", () => ProcessorSection(system)),
            Read("Memoria", MemorySection),
            Read("Gráfica", GraphicsSection),
            Read("Pantallas", MonitorSheet.Collect),
            Read("Discos", DiskSection),
            Read("Red", NetworkSection),
            Read("Sonido", SoundSection),
            hasBattery ? Read("Batería", BatterySection) : null,
        };
        var license = Read("Licencia de Windows", LicenseSheet.Collect) ?? LicenseSheet.Unreadable();

        return new MachineSheet(
            DateTime.Now,
            machineId,
            Environment.MachineName,
            Info.DetectManufacturerModel(system),
            Info.OrNotAvailable(Info.Clean(bios.Text("SerialNumber"))),
            system.Number("PCSystemType") == 2,
            license,
            sections.OfType<SheetSection>().ToList());
    }

    private static SheetSection? Read(string name, Func<SheetSection?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            Log.Warning($"Ficha del equipo: no se ha podido leer «{name}»: {ex.Message}");
            return null;
        }
    }

    private static SheetSection OneGroup(string id, string title, string glyph, FieldList fields, string note = "") =>
        new(id, title, glyph, [new SheetGroup("", "", fields)], Note: note);

    // ---- Windows ----

    private static SheetSection WindowsSection()
    {
        var os = Wmi.First("SELECT Caption, InstallDate FROM Win32_OperatingSystem");
        var caption = os.Text("Caption");
        if (caption.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase)) caption = caption["Microsoft ".Length..];

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var build = key?.GetValue("CurrentBuild") as string ?? "";
        if (key?.GetValue("UBR") is int ubr) build += "." + ubr.ToString(CultureInfo.InvariantCulture);

        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "64 bits",
            Architecture.X86 => "32 bits",
            Architecture.Arm64 => "ARM64",
            var other => other.ToString(),
        };
        var installed = Wmi.Date(os.Text("InstallDate"));

        return OneGroup("windows", "Windows", "", new FieldList
        {
            { "Edición", caption },
            { "Versión", key?.GetValue("DisplayVersion") as string },
            { "Compilación", build },
            { "Arquitectura", architecture },
            { "Idioma", Capitalize(CultureInfo.InstalledUICulture.NativeName) },
            { "Instalado o actualizado", installed?.ToString("d 'de' MMMM 'de' yyyy", Info.Spanish) },
            { "Nombre del equipo", FieldList.Private(Environment.MachineName) },
        });
    }

    // ---- Equipo, placa base y firmware ----

    private static SheetSection MachineSection(WmiRow system, WmiRow bios)
    {
        var board = Wmi.First("SELECT Manufacturer, Product FROM Win32_BaseBoard");
        var biosDate = Wmi.Date(bios.Text("ReleaseDate"));
        var biosVersion = Info.Clean(bios.Text("SMBIOSBIOSVersion"));
        if (biosVersion.Length > 0 && biosDate is { } date) biosVersion += $" ({date:dd/MM/yyyy})";

        var fields = new FieldList
        {
            { "Fabricante y modelo", Info.DetectManufacturerModel(system) },
            { "Tipo", system.Number("PCSystemType") switch { 1 => "Sobremesa", 2 => "Portátil", 3 => "Estación de trabajo", _ => "" } },
            { "Nº de serie", FieldList.Private(Info.Clean(bios.Text("SerialNumber"))) },
            { "Placa base", Info.JoinBrand(Info.Clean(board.Text("Manufacturer")), Info.Clean(board.Text("Product"))) },
            { "BIOS", Info.JoinParts(Info.Clean(bios.Text("Manufacturer")), biosVersion) },
        };

        // Lo que pide Windows 11: arranque UEFI, Secure Boot y TPM 2.0.
        var missing = false;
        var uefi = FirmwareIsUefi();
        if (uefi is { } isUefi)
        {
            fields.Add("Arranque", isUefi ? "UEFI" : "BIOS antigua (Legacy)", isUefi ? SheetTone.Normal : SheetTone.Warning);
            missing |= !isUefi;
        }

        if (uefi == false)
        {
            fields.Add("Secure Boot", "No disponible en modo Legacy", SheetTone.Warning);
        }
        else if (SecureBootEnabled() is { } secureBoot)
        {
            fields.Add("Secure Boot", secureBoot ? "Activado" : "Desactivado", secureBoot ? SheetTone.Good : SheetTone.Warning);
            missing |= !secureBoot;
        }

        var (tpmText, tpmTone) = Tpm();
        fields.Add("Chip de seguridad TPM", tpmText, tpmTone);
        missing |= tpmTone == SheetTone.Warning;

        return OneGroup("equipo", "Equipo y placa base", "", fields,
            missing ? "Windows 11 necesita arranque UEFI, Secure Boot y TPM 2.0. Se activan en la BIOS del equipo." : "");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFirmwareType(out int firmwareType);

    /// <summary>true si arranca en UEFI, false si en BIOS antigua (Legacy), null si no se sabe.</summary>
    private static bool? FirmwareIsUefi()
    {
        try
        {
            if (!GetFirmwareType(out var type)) return null;
            return type switch { 2 => true, 1 => false, _ => null }; // FirmwareTypeUefi / FirmwareTypeBios
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool? SecureBootEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            return key?.GetValue("UEFISecureBootEnabled") is int value ? value == 1 : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static (string Text, SheetTone Tone) Tpm()
    {
        var tpm = Wmi.First("SELECT IsEnabled_InitialValue, SpecVersion, ManufacturerIdTxt FROM Win32_Tpm",
            @"root\cimv2\Security\MicrosoftTpm");
        if (tpm.Text("SpecVersion").Length == 0)
        {
            return Elevation.IsAdministrator()
                ? ("No encontrado o desactivado en la BIOS", SheetTone.Warning)
                : ("Hace falta abrir Overhaul como administrador", SheetTone.Normal);
        }

        var version = tpm.Text("SpecVersion").Split(',')[0].Trim();     // "2.0, 0, 1.59" → "2.0"
        var enabled = tpm.Value("IsEnabled_InitialValue") is true;
        var maker = tpm.Text("ManufacturerIdTxt").Trim() switch
        {
            "INTC" => "Intel PTT, integrado en el procesador",
            "AMD" => "AMD fTPM, integrado en el procesador",
            "IFX" => "Infineon",
            "NTC" => "Nuvoton",
            "STM" => "STMicroelectronics",
            "MSFT" => "Microsoft",
            "QCOM" => "Qualcomm",
            var other => other,
        };
        var text = Info.JoinParts($"Versión {version}", enabled ? "activado" : "desactivado", maker);
        return (text, enabled && version.StartsWith('2') ? SheetTone.Good : SheetTone.Warning);
    }

    // ---- Procesador ----

    private static SheetSection? ProcessorSection(WmiRow system)
    {
        var cpus = Wmi.Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, L2CacheSize, L3CacheSize, " +
                             "SocketDesignation, VirtualizationFirmwareEnabled FROM Win32_Processor");
        if (cpus.Count == 0) return null;

        var cpu = cpus[0];
        var name = Info.CleanProcessorName(cpu.Text("Name"));
        if (cpus.Count > 1) name = $"{cpus.Count} × {name}";
        var cores = cpus.Sum(c => (long)c.Number("NumberOfCores"));
        var threads = cpus.Sum(c => (long)c.Number("NumberOfLogicalProcessors"));
        var mhz = cpu.Number("MaxClockSpeed");
        // Solo si es un zócalo reconocible (LGA1700, AM5…): muchas marcas ponen ahí códigos internos como «U3E1» o «CPU 1».
        var socket = Info.Clean(cpu.Text("SocketDesignation"));
        if (!KnownSocket().IsMatch(socket)) socket = "";

        var fields = new FieldList
        {
            { "Modelo", name },
            { "Núcleos e hilos", cores > 0 ? $"{cores} núcleos · {threads} hilos" : "" },
            { "Frecuencia base", mhz > 0 ? $"{(mhz / 1000.0).ToString("0.0#", Info.Spanish)} GHz" : "" },
            { "Caché", Info.JoinParts(Cache("L2", cpu.Number("L2CacheSize")), Cache("L3", cpu.Number("L3CacheSize"))) },
            { "Zócalo", socket },
        };
        if (system.Value("HypervisorPresent") is true)
        {
            fields.Add("Virtualización", "Activada (la está usando Windows)", SheetTone.Good);
        }
        else if (cpu.Value("VirtualizationFirmwareEnabled") is bool virtualization)
        {
            fields.Add("Virtualización", virtualization ? "Activada" : "Desactivada en la BIOS",
                virtualization ? SheetTone.Good : SheetTone.Normal);
        }
        return OneGroup("procesador", "Procesador", "", fields);
    }

    private static string Cache(string level, ulong kilobytes) => kilobytes switch
    {
        0 => "",
        >= 1024 => $"{level} {(kilobytes / 1024.0).ToString("0.#", Info.Spanish)} MB",
        _ => $"{level} {kilobytes} KB",
    };

    // ---- Memoria ----

    private static SheetSection? MemorySection()
    {
        var modules = Wmi.Query("SELECT BankLabel, DeviceLocator, Capacity, Manufacturer, PartNumber, Speed, ConfiguredClockSpeed, " +
                                "SMBIOSMemoryType, FormFactor, ConfiguredVoltage FROM Win32_PhysicalMemory");
        if (modules.Count == 0)
        {
            // Algunas máquinas virtuales no informan de los módulos.
            var total = Wmi.First("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem").Number("TotalPhysicalMemory");
            return total > 0 ? OneGroup("memoria", "Memoria", "", new FieldList { { "Total", Info.FormatBinarySize(total) } }) : null;
        }

        // Use = 3: memoria del sistema (las placas también describen otras, como la de la BIOS).
        var arrays = Wmi.Query("SELECT MemoryDevices, MaxCapacity, MaxCapacityEx, Use FROM Win32_PhysicalMemoryArray")
            .Where(a => a.Number("Use") == 3)
            .ToList();
        var slots = (int)arrays.Sum(a => (long)a.Number("MemoryDevices"));
        var maxKilobytes = arrays.Aggregate(0UL, (sum, a) => sum + (a.Number("MaxCapacityEx") is > 0 and var ex ? ex : a.Number("MaxCapacity")));

        var totalBytes = modules.Aggregate(0UL, (sum, m) => sum + m.Number("Capacity"));
        var type = modules.Select(m => Info.MemoryType(m.Number("SMBIOSMemoryType"))).FirstOrDefault(t => t.Length > 0) ?? "";
        var speed = modules.Max(Speed);
        var free = slots - modules.Count;

        var summary = new FieldList
        {
            { "Total", Info.FormatBinarySize(totalBytes) },
            { "Tipo y velocidad", Info.JoinParts(type, speed > 0 ? $"{speed} MT/s" : "") },
            { "Ranuras", slots >= modules.Count ? $"{modules.Count} de {slots} ocupadas" : $"{modules.Count} ocupadas" },
            { "Máximo según la placa", maxKilobytes > 0 ? Info.FormatBinarySize(maxKilobytes * 1024) : "" },
        };
        var groups = new List<SheetGroup> { new("", "", summary) };

        // Un bloque por módulo, pero los módulos idénticos se juntan: «DIMM1 y DIMM2 · 2 × 16 GB · DDR4…».
        var described = modules
            .OrderBy(m => m.Text("DeviceLocator"), StringComparer.OrdinalIgnoreCase)
            .Select((module, index) => (Slot: SlotName(module, index + 1), Subtitle: ModuleSubtitle(module), Fields: ModuleFields(module)));
        foreach (var same in described.GroupBy(m => m.Subtitle + "|" + string.Join("|", m.Fields.Select(f => f.Name + "=" + f.Value))))
        {
            var count = same.Count();
            var first = same.First();
            groups.Add(new SheetGroup(JoinWithAnd(same.Select(m => m.Slot).ToList()),
                count > 1 ? $"{count} × {first.Subtitle}" : first.Subtitle, first.Fields));
        }

        var note = free > 0
            ? $"{(free == 1 ? "Queda 1 ranura libre" : $"Quedan {free} ranuras libres")} para ampliar. Lo ideal es añadir módulos iguales a los que ya tienes (misma referencia)."
            : slots > 0 && free == 0
                ? "Todas las ranuras están ocupadas: para ampliar hay que cambiar módulos por otros de más capacidad."
                : "";
        if (maxKilobytes > 0) note += (note.Length > 0 ? " " : "") + "El máximo lo declara la placa y a veces se queda corto: confírmalo en la web del fabricante.";
        return new SheetSection("memoria", "Memoria", "", groups, Note: note);
    }

    private static string SlotName(WmiRow module, int number) =>
        Info.Clean(module.Text("DeviceLocator")) is { Length: > 0 } locator ? locator
        : Info.Clean(module.Text("BankLabel")) is { Length: > 0 } bank ? bank
        : $"Módulo {number}";

    private static string ModuleSubtitle(WmiRow module)
    {
        var speed = Speed(module);
        return Info.JoinParts(Info.FormatBinarySize(module.Number("Capacity")),
            Info.MemoryType(module.Number("SMBIOSMemoryType")), speed > 0 ? $"{speed} MT/s" : "");
    }

    private static FieldList ModuleFields(WmiRow module)
    {
        var speed = Speed(module);
        var rated = module.Number("Speed");
        var millivolts = module.Number("ConfiguredVoltage");
        return new FieldList
        {
            { "Marca", MemoryBrand(module.Text("Manufacturer")) },
            { "Referencia", Info.Clean(module.Text("PartNumber")) },
            { "Velocidad", rated > speed && speed > 0 ? $"Funciona a {speed} MT/s; el módulo admite {rated} MT/s" : "" },
            { "Formato", module.Number("FormFactor") switch { 8 => "DIMM (sobremesa)", 12 => "SO-DIMM (portátil)", _ => "" } },
            { "Voltaje", millivolts > 0 ? $"{(millivolts / 1000.0).ToString("0.0##", Info.Spanish)} V" : "" },
        };
    }

    /// <summary>«A», «A y B», «A, B y C».</summary>
    private static string JoinWithAnd(IReadOnlyList<string> items) =>
        items.Count <= 1 ? string.Join("", items) : $"{string.Join(", ", items.Take(items.Count - 1))} y {items[^1]}";

    /// <summary>Velocidad a la que funciona el módulo (la configurada) o, si no se sabe, la suya.</summary>
    private static ulong Speed(WmiRow module) =>
        module.Number("ConfiguredClockSpeed") is > 0 and var configured ? configured : module.Number("Speed");

    /// <summary>
    /// Muchas placas dan el fabricante de la RAM como código JEDEC (80CE…) en vez del nombre.
    /// Se traducen los más habituales; el resto se deja tal cual.
    /// </summary>
    private static string MemoryBrand(string raw)
    {
        var value = Info.Clean(raw);
        if (value.Length == 0 || value.Trim('0').Length == 0) return "";
        if (!value.All(Uri.IsHexDigit)) return value;

        var code = value.ToUpperInvariant();
        foreach (var (prefix, brand) in JedecBrands)
        {
            if (code.Contains(prefix, StringComparison.Ordinal)) return brand;
        }
        return value;
    }

    private static readonly (string Code, string Brand)[] JedecBrands =
    [
        ("80CE", "Samsung"), ("80AD", "SK hynix"), ("802C", "Micron"), ("859B", "Crucial"), ("059B", "Crucial"),
        ("0198", "Kingston"), ("029E", "Corsair"), ("04CD", "G.Skill"), ("04CB", "ADATA"), ("04EF", "Team Group"),
        ("CE00", "Samsung"), ("AD00", "SK hynix"), ("2C00", "Micron"), ("9801", "Kingston"), ("9E02", "Corsair"),
        ("CD04", "G.Skill"), ("CB04", "ADATA"), ("EF04", "Team Group"),
    ];

    // ---- Gráfica ----

    private static SheetSection? GraphicsSection()
    {
        var videoMemory = Info.VideoMemoryByAdapter();
        var adapters = Wmi.Query("SELECT Name, DriverVersion, DriverDate FROM Win32_VideoController")
            .Where(g => g.Text("Name").Length > 0 && !g.Text("Name").Contains("Remote Display", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(g => g.Text("Name"), StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (adapters.Count == 0) return null;

        var groups = adapters.Select(adapter =>
        {
            var memory = videoMemory.TryGetValue(adapter.Text("Name"), out var bytes) ? $"{Info.FormatBinarySize(bytes)} de memoria" : "";
            var date = Wmi.Date(adapter.Text("DriverDate"));
            var fields = new FieldList
            {
                { "Driver", Info.JoinParts(adapter.Text("DriverVersion"), date is { } d ? $"del {d:dd/MM/yyyy}" : "") },
            };
            return new SheetGroup(Info.CleanDeviceName(adapter.Text("Name")), memory, fields);
        }).ToList();
        return new SheetSection("grafica", groups.Count == 1 ? "Gráfica" : "Gráficas", "", groups);
    }

    // ---- Discos ----

    private static SheetSection? DiskSection()
    {
        const string storage = @"root\Microsoft\Windows\Storage";
        // Como en Inicio: se omiten USB, tarjetas SD/MMC y discos virtuales (entre ellos, el propio USB de Overhaul).
        var disks = Wmi.Query("SELECT DeviceId, FriendlyName, Size, MediaType, BusType, SerialNumber, FirmwareVersion FROM MSFT_PhysicalDisk", storage)
            .Where(d => d.Number("BusType") is not (7 or 12 or 13 or 15))
            .OrderBy(d => d.Number("DeviceId"))
            .ToList();
        if (disks.Count == 0) return null;

        var styles = Wmi.Query("SELECT Number, PartitionStyle FROM MSFT_Disk", storage)
            .GroupBy(d => d.Number("Number"))
            .ToDictionary(g => g.Key, g => g.First().Number("PartitionStyle"));
        var partitions = Wmi.Query("SELECT DiskNumber, DriveLetter FROM MSFT_Partition", storage);
        var volumes = Wmi.Query("SELECT DeviceID, VolumeName, FileSystem, Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3")
            .GroupBy(v => v.Text("DeviceID").ToUpperInvariant())
            .ToDictionary(g => g.Key, g => g.First());

        var groups = new List<SheetGroup>();
        foreach (var disk in disks)
        {
            var number = disk.Number("DeviceId");
            var fields = new FieldList
            {
                { "Nº de serie", FieldList.Private(disk.Text("SerialNumber").Trim().TrimEnd('.')) },
                { "Firmware", disk.Text("FirmwareVersion") },
                { "Tabla de particiones", styles.GetValueOrDefault(number) switch { 1 => "MBR", 2 => "GPT", _ => "" } },
            };

            var withoutLetter = 0;
            foreach (var partition in partitions.Where(p => p.Number("DiskNumber") == number))
            {
                var letter = partition.Text("DriveLetter");
                var drive = letter.Length > 0 && char.IsLetter(letter[0]) ? $"{char.ToUpperInvariant(letter[0])}:" : "";
                if (drive.Length == 0 || !volumes.TryGetValue(drive, out var volume))
                {
                    withoutLetter++;
                    continue;
                }
                var size = volume.Number("Size");
                var freeSpace = volume.Number("FreeSpace");
                // El nombre de la unidad («Datos de Pablo»…) puede ser personal: el informe lo lleva sin él.
                var details = Info.JoinParts(volume.Text("FileSystem"), $"{Info.FormatBinarySize(size)}, {Info.FormatBinarySize(freeSpace)} libres");
                fields.Add($"Unidad {drive}", Info.JoinParts(volume.Text("VolumeName"), details),
                    size > 0 && freeSpace < size / 10 ? SheetTone.Warning : SheetTone.Normal, publicValue: details);
            }
            if (withoutLetter > 0)
            {
                fields.Add("Otras particiones", withoutLetter == 1 ? "1 sin letra (arranque o recuperación)" : $"{withoutLetter} sin letra (arranque, recuperación…)");
            }

            var kind = $"{Info.DiskMediaType(disk.Number("MediaType"))} {Info.DiskBusType(disk.Number("BusType"))}".Trim();
            groups.Add(new SheetGroup(Info.OrNotAvailable(disk.Text("FriendlyName")),
                Info.JoinParts(Info.FormatDecimalSize(disk.Number("Size")), kind), fields));
        }
        return new SheetSection("discos", "Discos", "", groups,
            Note: "La salud de cada disco (horas de uso, desgaste y errores) está en la pestaña Estado del equipo.");
    }

    // ---- Red ----

    private static SheetSection? NetworkSection()
    {
        var adapters = Wmi.Query("SELECT DeviceID, InterfaceDescription, PermanentAddress, MediaConnectState, Speed, NdisPhysicalMedium, " +
                                 "DriverVersionString, DriverDate FROM MSFT_NetAdapter WHERE HardwareInterface = TRUE", @"root\StandardCimv2")
            .Where(a => a.Number("NdisPhysicalMedium") is Ethernet or Wifi)
            .OrderBy(a => a.Number("NdisPhysicalMedium") == Wifi)
            .ToList();
        if (adapters.Count == 0) return null;

        var interfaces = NetworkInterfaces();
        var groups = adapters.Select(adapter =>
        {
            var isWifi = adapter.Number("NdisPhysicalMedium") == Wifi;
            var connected = adapter.Number("MediaConnectState") == 1;
            var subtitle = $"{(isWifi ? "Wi-Fi" : "Cable")} · {(connected ? $"conectada a {LinkSpeed(adapter.Number("Speed"))}" : "sin conectar")}";
            var driverDate = DateTime.TryParse(adapter.Text("DriverDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? $"del {d:dd/MM/yyyy}" : "";
            var (mac, ips) = interfaces.GetValueOrDefault(adapter.Text("DeviceID"));
            // La MAC en uso (el Wi-Fi puede usar una aleatoria) y, si no se sabe, la de fábrica.
            var fields = new FieldList
            {
                { "Dirección MAC", FieldList.Private(FormatMac(mac is { Length: > 0 } ? mac : adapter.Text("PermanentAddress"))) },
                { "Dirección IP", FieldList.Private(connected ? ips : "") },
                { "Driver", Info.JoinParts(adapter.Text("DriverVersionString"), driverDate) },
            };
            return new SheetGroup(Info.CleanDeviceName(adapter.Text("InterfaceDescription")), subtitle, fields);
        }).ToList();
        return new SheetSection("red", "Red", "", groups);
    }

    private static string LinkSpeed(ulong bitsPerSecond)
    {
        var mbps = bitsPerSecond / 1e6;
        return mbps >= 1000 ? $"{(mbps / 1000).ToString("0.#", Info.Spanish)} Gb/s" : $"{mbps.ToString("0", Info.Spanish)} Mb/s";
    }

    /// <summary>MAC en uso y direcciones IPv4 de cada tarjeta, por su identificador ({GUID}, el DeviceID de MSFT_NetAdapter).</summary>
    private static Dictionary<string, (string Mac, string Ips)> NetworkInterfaces()
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var ips = nic.GetIPProperties().UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString());
                result[nic.Id] = (nic.GetPhysicalAddress().ToString(), string.Join(", ", ips));
            }
        }
        catch (Exception)
        {
            // Sin información de red: la MAC y la IP son opcionales.
        }
        return result;
    }

    /// <summary>001122AABBCC → 00-11-22-AA-BB-CC, como la muestra Windows.</summary>
    private static string FormatMac(string? mac) =>
        mac is { Length: 12 } && mac.All(Uri.IsHexDigit)
            ? string.Join("-", Enumerable.Range(0, 6).Select(i => mac.Substring(i * 2, 2))).ToUpperInvariant()
            : mac ?? "";

    // ---- Sonido ----

    private static SheetSection? SoundSection()
    {
        // Se omiten los dispositivos de software (ROOT\, SWD\): altavoces virtuales, streaming…
        var devices = Wmi.Query("SELECT Name, PNPDeviceID FROM Win32_SoundDevice")
            .Where(d => d.Text("Name").Length > 0
                        && !d.Text("PNPDeviceID").StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase)
                        && !d.Text("PNPDeviceID").StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase))
            .Select(d => Info.CleanDeviceName(d.Text("Name")))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (devices.Count == 0) return null;
        return OneGroup("sonido", "Sonido", "", new FieldList
        {
            { devices.Count == 1 ? "Dispositivo" : "Dispositivos", string.Join("\n", devices) },
        });
    }

    // ---- Batería ----

    private static SheetSection? BatterySection()
    {
        const string scope = @"root\wmi";
        var info = Wmi.First("SELECT DeviceName, ManufactureName FROM BatteryStaticData", scope);
        var design = Wmi.Query("SELECT DesignedCapacity FROM BatteryStaticData", scope).Sum(r => (double)r.Number("DesignedCapacity"));
        var full = Wmi.Query("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", scope).Sum(r => (double)r.Number("FullChargedCapacity"));
        var cycles = Wmi.Query("SELECT CycleCount FROM BatteryCycleCount", scope).Sum(r => (double)r.Number("CycleCount"));
        var chemistry = Wmi.First("SELECT Chemistry FROM Win32_Battery").Number("Chemistry") switch
        {
            5 => "Níquel-metal hidruro",
            6 => "Ion de litio",
            8 => "Polímero de litio",
            _ => "",
        };

        var health = design > 0 && full > 0 ? Math.Min(100, full / design * 100) : 0;
        var healthTone = health switch { <= 0 => SheetTone.Normal, < 60 => SheetTone.Bad, < 80 => SheetTone.Warning, _ => SheetTone.Good };
        return OneGroup("bateria", "Batería", "", new FieldList
        {
            { "Modelo", Info.JoinBrand(Info.Clean(info.Text("ManufactureName")), Info.Clean(info.Text("DeviceName"))) },
            { "Tipo", chemistry },
            { "Capacidad de fábrica", design > 0 ? $"{(design / 1000).ToString("0.0", Info.Spanish)} Wh" : "" },
            { "Capacidad actual", full > 0 ? $"{(full / 1000).ToString("0.0", Info.Spanish)} Wh" + (health > 0 ? $" ({health:0} % de la original)" : "") : "", healthTone },
            { "Ciclos de carga", cycles > 0 ? cycles.ToString("0", Info.Spanish) : "" },
        }, "Su evolución entre chequeos está en la pestaña Estado del equipo.");
    }

    // ---- Utilidades ----

    private static string Capitalize(string text) =>
        text.Length == 0 ? text : char.ToUpper(text[0], Info.Spanish) + text[1..];

    [GeneratedRegex(@"^(?:socket\s+)?(?:FC)?(?:LGA|BGA|AM|FM|sTR|sWRX|TR|SP|FP|FT)\s*\d", RegexOptions.IgnoreCase)]
    private static partial Regex KnownSocket();
}
