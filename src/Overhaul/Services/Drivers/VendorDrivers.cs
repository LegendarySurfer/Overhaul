using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using Overhaul.Services.Apps;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>Qué se instala: el driver de NVIDIA, el instalador de AMD, el asistente de Intel o el chipset de AMD.</summary>
public enum VendorDriverKind { Nvidia, AmdGraphics, IntelAssistant, AmdChipset }

/// <summary>Una gráfica de NVIDIA, AMD o Intel, con el nombre y la versión del driver que da Windows.</summary>
public sealed record VendorGpu(string Vendor, string Name, string DriverVersion);

/// <summary>Lo que importa del equipo para buscar en las webs de NVIDIA, AMD e Intel.</summary>
/// <param name="CpuVendor">AMD o Intel; vacío si es otro (ARM) o no se sabe.</param>
/// <param name="CpuName">El nombre del procesador («AMD Ryzen 7 7800X3D»…), para saber qué chipset lleva su placa.</param>
public sealed record VendorHardware(IReadOnlyList<VendorGpu> Gpus, string CpuVendor, bool IsLaptop, bool IsCustomBuilt, string CpuName = "")
{
    /// <summary>
    /// El chipset solo se busca en los equipos montados por piezas: en los de marca, el bueno es el del fabricante del equipo
    /// (su herramienta sale en la tarjeta de su marca o en Apps), y en los portátiles, también.
    /// </summary>
    public bool NeedsChipset => IsCustomBuilt && !IsLaptop && CpuVendor.Length > 0;

    public bool IsEmpty => Gpus.Count == 0 && !NeedsChipset;
}

/// <summary>Lo nuevo que tiene un fabricante para una pieza (o su herramienta, si no deja descargar sus drivers sueltos).</summary>
/// <param name="Component">La pieza: «NVIDIA GeForce RTX 4070», «chipset de la placa»…</param>
/// <param name="Installed">La versión instalada, si se sabe.</param>
/// <param name="Recommended">Si sale marcada: en los portátiles, la gráfica no (mejor la del fabricante del equipo).</param>
public sealed record VendorDriver(VendorDriverKind Kind, string Name, string Component, string Installed, string Latest,
    DateTime? Date, string Size, string Url, string Note, bool Recommended);

/// <summary>Lo encontrado: lo que se puede instalar, lo que ya está al día y los avisos.</summary>
/// <param name="Complete">Si se ha podido mirar todo: si no (una web no responde, una gráfica sin driver…), no está «al día».</param>
public sealed record VendorSearch(IReadOnlyList<VendorDriver> Offers, IReadOnlyList<string> UpToDate, IReadOnlyList<string> Notes, bool Complete);

/// <summary>
/// El último driver de la gráfica de NVIDIA, AMD o Intel y, en los equipos montados por piezas, el del chipset, sacados de
/// la web de cada fabricante:
/// - NVIDIA: su buscador de drivers (el mismo que usa nvidia.com) da el último WHQL para el modelo exacto; se descarga de
///   nvidia.com, se comprueba su firma y se instala sin ventanas.
/// - AMD: el driver de la gráfica solo se instala bien con su instalador, que detecta la gráfica (se abre su ventana, como
///   en Apps); el software del chipset de los Ryzen se descarga de amd.com y se instala sin ventanas.
/// - Intel: su web no deja descargar a los programas, así que se ofrece su asistente (Intel DSA, con winget).
/// </summary>
internal static partial class VendorDrivers
{
    private const string NvidiaSigner = "NVIDIA Corporation";
    private const string AmdSigner = "Advanced Micro Devices";
    private const string AmdReferer = "https://www.amd.com/";

    // La lista de modelos (TypeID=3) y la de series (TypeID=2, para saber cuáles son de portátil) del buscador de NVIDIA.
    private const string NvidiaProducts = "https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=3";
    private const string NvidiaSeries = "https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=2";

    // osID 57 = Windows 10 y 11 de 64 bits (el paquete es el mismo para los dos); dch=1, el tipo de driver actual.
    private const string NvidiaLookup = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php" +
                                        "?func=DriverManualLookup&pfid={0}&osID=57&languageCode=1033&isWHQL=1&dch=1&sort1=0&numberOfResults=1";

    // El software del chipset es el mismo para todas las placas de Ryzen de sobremesa (AM4 y AM5): sale en la página de cada una.
    private const string AmdChipsetPage = "https://www.amd.com/en/support/downloads/drivers.html/chipsets/am5/x870e.html";

    private const string LaptopNote = "en un portátil suele ir mejor el del fabricante del equipo; este también vale";

    // ---- El equipo ----

    /// <summary>Las gráficas de NVIDIA, AMD e Intel, el procesador y si es portátil o está montado por piezas. Solo lee WMI.</summary>
    public static VendorHardware Detect()
    {
        var gpus = ReadGpus();
        var cpu = Wmi.First("SELECT Manufacturer, Name FROM Win32_Processor");
        var cpuVendor = cpu.Text("Manufacturer").Contains("AMD", StringComparison.OrdinalIgnoreCase) ? "AMD"
            : cpu.Text("Manufacturer").Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel"
            : "";
        var machine = DriverScanner.ReadMachineInfo();
        var hardware = new VendorHardware(gpus, cpuVendor, machine.IsLaptop, machine.IsCustomBuilt, MachineInfo.CleanDeviceName(cpu.Text("Name")));
        Log.Debug($"Drivers de NVIDIA, AMD e Intel para: {string.Join(", ", gpus.Select(g => $"{g.Name} ({g.DriverVersion})"))}; " +
                  $"procesador {(cpuVendor.Length > 0 ? cpuVendor : "?")}{(machine.IsLaptop ? ", portátil" : "")}{(machine.IsCustomBuilt ? ", montado por piezas" : "")}.");
        return hardware;
    }

    /// <summary>Las gráficas de NVIDIA, AMD e Intel, con el nombre y la versión de su driver.</summary>
    private static List<VendorGpu> ReadGpus()
    {
        var gpus = new List<VendorGpu>();
        foreach (var row in Wmi.Query("SELECT Name, DriverVersion, PNPDeviceID FROM Win32_VideoController"))
        {
            var id = row.Text("PNPDeviceID");
            var vendor = id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ? "NVIDIA"
                : id.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) ? "AMD"
                : id.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ? "Intel"
                : "";
            if (vendor.Length > 0) gpus.Add(new VendorGpu(vendor, MachineInfo.CleanDeviceName(row.Text("Name")), row.Text("DriverVersion")));
        }
        return gpus;
    }

    // ---- Buscar ----

    /// <summary>Pregunta a cada fabricante. Si la web de uno falla, lo dice en un aviso y sigue con los demás.</summary>
    public static async Task<VendorSearch> SearchAsync(VendorHardware hardware, TaskContext context)
    {
        var token = context.Token;
        var offers = new List<VendorDriver>();
        var upToDate = new List<string>();
        var notes = new List<string>();
        var programs = InstalledPrograms.ReadWithVersions();
        var complete = true;

        async Task Ask(string vendor, Func<Task<bool>> search)
        {
            context.Report($"Buscando en la web de {vendor}…");
            try
            {
                if (!await search()) complete = false;
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException || (ex is OperationCanceledException && !token.IsCancellationRequested))
            {
                complete = false;
                Log.Warning($"No se ha podido consultar la web de {vendor}: {ex.Message}");
                notes.Add($"No se ha podido consultar la web de {vendor}: prueba otra vez dentro de un rato.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException or XmlException or FormatException or ArgumentException)
            {
                // Responde, pero con algo que no se esperaba: ha cambiado su web, y esperar no lo arregla.
                complete = false;
                Log.Warning($"La web de {vendor} ha dado algo que Overhaul no entiende: {ex.Message}");
                notes.Add($"La web de {vendor} ha cambiado y Overhaul no la entiende: de momento, usa la herramienta de {vendor} " +
                          "desde Apps › Drivers y hardware.");
            }
        }

        if (hardware.Gpus.Any(g => g.Vendor == "NVIDIA")) await Ask("NVIDIA", () => SearchNvidiaAsync(hardware, offers, upToDate, notes, token));
        if (hardware.Gpus.Any(g => g.Vendor == "AMD")) await Ask("AMD", () => SearchAmdGraphicsAsync(hardware, programs, offers, upToDate, token));
        if (hardware.NeedsChipset && hardware.CpuVendor == "AMD") await Ask("AMD", () => SearchAmdChipsetAsync(hardware, programs, offers, upToDate, notes, token));
        SearchIntel(hardware, programs, offers, notes);
        return new VendorSearch(offers, upToDate, notes, complete);
    }

    /// <summary>Devuelve false si alguna gráfica se ha quedado sin mirar (sin driver o fuera del buscador de NVIDIA).</summary>
    private static async Task<bool> SearchNvidiaAsync(VendorHardware hardware, List<VendorDriver> offers, List<string> upToDate,
        List<string> notes, CancellationToken token)
    {
        IReadOnlyList<NvidiaProduct>? products = null;
        var complete = true;
        foreach (var gpu in hardware.Gpus.Where(g => g.Vendor == "NVIDIA").DistinctBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Con el driver básico de Windows, ni el nombre ni la versión son de NVIDIA: no se sabe qué modelo es.
            var installed = NvidiaVersion(gpu.DriverVersion);
            if (installed.Length == 0 || !gpu.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                notes.Add("La gráfica de NVIDIA aún no tiene su driver y sin él Windows no dice qué modelo es: busca su driver en " +
                          "Windows Update (botón «Buscar actualizaciones») o instala NVIDIA App desde Apps.");
                complete = false;
                continue;
            }

            products ??= await NvidiaProductsAsync(token);
            var laptop = hardware.IsLaptop || gpu.Name.Contains("Laptop", StringComparison.OrdinalIgnoreCase);
            var name = NvidiaName(gpu.Name);
            var candidates = products.Where(p => p.Name == name).ToList();
            if ((candidates.FirstOrDefault(p => p.IsNotebook == laptop) ?? candidates.FirstOrDefault()) is not { } product)
            {
                notes.Add($"La {gpu.Name} no sale en el buscador de drivers de NVIDIA: búscala en nvidia.com o usa NVIDIA App.");
                complete = false;
                continue;
            }

            var json = await Web.GetPageAsync(string.Format(CultureInfo.InvariantCulture, NvidiaLookup, product.Id), token);
            var info = JsonNode.Parse(json)?["IDS"] is JsonArray { Count: > 0 } ids ? ids[0]?["downloadInfo"] : null;
            if (info?["Success"]?.ToString() != "1")
            {
                notes.Add($"NVIDIA no tiene ahora ningún driver para la {gpu.Name} en Windows 10 y 11 de 64 bits.");
                complete = false;
                continue;
            }
            var version = info["Version"]?.ToString() ?? "";
            var url = info["DownloadURL"]?.ToString() ?? "";
            if (!Version.TryParse(version, out _) || !IsFrom(url, "nvidia.com"))
            {
                throw new InvalidOperationException($"el buscador de NVIDIA ha dado una versión o un enlace que no se esperaba ({version}, {url})");
            }
            if (!IsNewer(version, installed))
            {
                upToDate.Add($"{gpu.Name}: driver {installed}, el último de NVIDIA.");
                continue;
            }
            if (offers.Any(o => o.Url == url)) continue; // Dos gráficas iguales: el mismo driver.
            offers.Add(new VendorDriver(VendorDriverKind.Nvidia, $"Driver {version} de NVIDIA", gpu.Name, installed, version,
                NvidiaDate(info["ReleaseDateTime"]?.ToString()), info["DownloadURLFileSize"]?.ToString() ?? "", url,
                laptop ? LaptopNote : "", Recommended: !laptop));
        }
        return complete;
    }

    private static async Task<bool> SearchAmdGraphicsAsync(VendorHardware hardware, List<InstalledProgram> programs, List<VendorDriver> offers,
        List<string> upToDate, CancellationToken token)
    {
        var app = AppCatalog.HardwareApp(AppCatalog.AmdSoftware);
        var latest = await AppInstaller.LatestOfficialVersionAsync(app, token);
        var installed = AdrenalinVersion(programs, app);
        var names = string.Join(" y ", hardware.Gpus.Where(g => g.Vendor == "AMD").Select(g => g.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        if (installed.Length > 0 && !IsNewer(latest, installed))
        {
            upToDate.Add($"{names}: AMD Software {installed}, la última de AMD.");
            return true;
        }
        offers.Add(new VendorDriver(VendorDriverKind.AmdGraphics, $"AMD Software: Adrenalin Edition {latest}", names, installed, latest,
            null, "", "", "se abre el instalador de AMD, que detecta la gráfica: sigue sus pasos en su ventana" +
                          (hardware.IsLaptop ? $"; {LaptopNote}" : ""), Recommended: !hardware.IsLaptop));
        return true;
    }

    private static async Task<bool> SearchAmdChipsetAsync(VendorHardware hardware, List<InstalledProgram> programs, List<VendorDriver> offers,
        List<string> upToDate, List<string> notes, CancellationToken token)
    {
        // El paquete de la web es el de las placas AM4 y AM5 (Ryzen de sobremesa). Los Threadripper (TRX40, TRX50, WRX80/90) y
        // los procesadores de antes de Ryzen llevan otro.
        if (!hardware.CpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase) ||
            hardware.CpuName.Contains("Threadripper", StringComparison.OrdinalIgnoreCase))
        {
            notes.Add($"El chipset del {(hardware.CpuName.Length > 0 ? hardware.CpuName : "procesador de AMD")} no es el de las placas AM4 y AM5: " +
                      "búscalo en la web de AMD, en la página de su placa.");
            return false;
        }
        var page = await Web.GetPageAsync(AmdChipsetPage, token);
        var match = AmdChipsetInstaller().Matches(page)
                        .OrderByDescending(m => Version.TryParse(m.Groups["version"].Value, out var v) ? v : new Version())
                        .FirstOrDefault()
                    ?? throw new InvalidOperationException("no se encuentra el enlace del software del chipset en la web de AMD");
        var latest = match.Groups["version"].Value;
        var installed = AmdChipsetVersion(programs);
        if (installed.Length > 0 && !IsNewer(latest, installed))
        {
            upToDate.Add($"Chipset de AMD: versión {installed}, la última de AMD.");
            return true;
        }
        offers.Add(new VendorDriver(VendorDriverKind.AmdChipset, $"AMD Chipset Software {latest}", "Chipset de la placa (Ryzen)",
            installed, latest, null, "", match.Value, "", Recommended: true));
        return true;
    }

    /// <summary>Intel no deja descargar sus drivers sueltos: si hay algo de Intel, su asistente.</summary>
    private static void SearchIntel(VendorHardware hardware, List<InstalledProgram> programs, List<VendorDriver> offers, List<string> notes)
    {
        var parts = new List<string>();
        if (hardware.Gpus.Any(g => g.Vendor == "Intel")) parts.Add("la gráfica");
        if (hardware.NeedsChipset && hardware.CpuVendor == "Intel") parts.Add("el chipset");
        if (parts.Count == 0) return;
        var what = string.Join(" y ", parts);

        var app = AppCatalog.HardwareApp(AppCatalog.IntelAssistant);
        if (InstalledPrograms.IsInstalled(app, programs.Select(p => p.Name).ToList()))
        {
            notes.Add($"Para el driver más reciente de Intel ({what}), abre Intel Driver & Support Assistant desde el menú Inicio: ya está instalado.");
            return;
        }
        offers.Add(new VendorDriver(VendorDriverKind.IntelAssistant, "Intel Driver & Support Assistant",
            char.ToUpper(what[0]) + what[1..] + " de Intel", "", "", null, "", "",
            "Intel solo da sus drivers desde su web y su asistente: se instala con winget y después lo abres desde el menú Inicio " +
            "para buscar los de este equipo", Recommended: false));
    }

    // ---- Instalar ----

    /// <summary>Instala una de las ofertas y comprueba que ha quedado puesta (no basta con lo que diga su instalador).</summary>
    public static async Task<(UpdateItemState State, string Message)> InstallAsync(VendorDriver driver, TaskContext context, double start, double share)
    {
        switch (driver.Kind)
        {
            case VendorDriverKind.Nvidia:
            {
                // -s: sin ventanas; -noreboot: sin reiniciar solo; -noeula: sin pedir aceptar la licencia.
                var code = await AppInstaller.RunSignedInstallerAsync(driver.Url, NvidiaSigner, null, ["-s", "-noreboot", "-noeula"],
                    driver.Name, context, start, share);
                var now = await UntilAsync(() => ReadGpus()
                    .Where(g => g.Vendor == "NVIDIA").Select(g => NvidiaVersion(g.DriverVersion))
                    .FirstOrDefault(v => v.Length > 0 && !IsNewer(driver.Latest, v)), context.Token);
                return Verified(driver, code, now, "la gráfica sigue con el driver " + driver.Installed);
            }
            case VendorDriverKind.AmdChipset:
            {
                var code = await AppInstaller.RunSignedInstallerAsync(driver.Url, AmdSigner, AmdReferer, ["/S"], driver.Name, context, start, share);
                var now = await UntilAsync(() => AmdChipsetVersion(InstalledPrograms.ReadWithVersions()) is var v && v.Length > 0 && !IsNewer(driver.Latest, v)
                    ? v : null, context.Token);
                return Verified(driver, code, now, driver.Installed.Length > 0 ? $"sigue la versión {driver.Installed}" : "no aparece instalado");
            }
            case VendorDriverKind.AmdGraphics:
            {
                // Instala encima aunque ya esté (para actualizarlo). Su instalador sigue trabajando después de cerrarse y el
                // usuario puede salir sin instalar: la versión nueva solo se sabe con «Buscar otra vez».
                var app = AppCatalog.HardwareApp(AppCatalog.AmdSoftware);
                var result = await AppInstaller.UpdateAsync(app, context, start, share);
                return result.Outcome == InstallOutcome.Failed
                    ? (UpdateItemState.Failed, Sentence(result.Detail, "No se ha podido instalar."))
                    : (UpdateItemState.Manual, "Termina en la ventana del instalador de AMD; después, pulsa «Buscar otra vez» para comprobarlo.");
            }
            default:
            {
                var app = AppCatalog.HardwareApp(AppCatalog.IntelAssistant);
                var result = await AppInstaller.UpdateAsync(app, context, start, share);
                return result.Outcome switch
                {
                    InstallOutcome.Installed or InstallOutcome.AlreadyInstalled =>
                        (UpdateItemState.Installed, "Instalado: ábrelo desde el menú Inicio para buscar los drivers de Intel."),
                    _ => (UpdateItemState.Failed, Sentence(result.Detail, "No se ha podido instalar.")),
                };
            }
        }
    }

    /// <summary>El resultado según lo que hay instalado después: el código del instalador solo dice si pide reiniciar.</summary>
    private static (UpdateItemState, string) Verified(VendorDriver driver, int code, string? now, string stillOld)
    {
        // Si pide reiniciar, lo nuevo puede no verse hasta después del reinicio.
        if (now is null && code is 3010 or 1641)
        {
            Log.Info($"{driver.Name}: el instalador pide reiniciar el equipo para terminar.");
            return (UpdateItemState.NeedsReboot, "Falta reiniciar el equipo para terminar.");
        }
        if (now is null)
        {
            Log.Error($"{driver.Name}: el instalador ha terminado con el código {code}, pero {stillOld}.");
            return (UpdateItemState.Failed, $"No se ha instalado (código {code}): {stillOld}.");
        }
        if (code is 3010 or 1641)
        {
            Log.Success($"{driver.Name} instalado; falta reiniciar el equipo.");
            return (UpdateItemState.NeedsReboot, "Instalado: falta reiniciar el equipo.");
        }
        Log.Success($"{driver.Name} instalado.");
        return (UpdateItemState.Installed, "Instalado.");
    }

    /// <summary>
    /// Mira cada 5 s, durante un minuto, si ya está la versión nueva: Windows tarda unos segundos en cambiar el driver de la
    /// gráfica, y la lista de programas, en apuntar el nuevo. Devuelve lo que encuentre, o null si no cambia.
    /// </summary>
    private static async Task<string?> UntilAsync(Func<string?> read, CancellationToken token)
    {
        for (var check = 0; ; check++)
        {
            if (read() is { } found) return found;
            if (check == 12) return null;
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        }
    }

    private static string Sentence(string text, string fallback) =>
        text.Trim().Length == 0 ? fallback : char.ToUpper(text.Trim()[0]) + text.Trim()[1..].TrimEnd('.') + ".";

    // ---- Versiones ----

    /// <summary>
    /// La versión de NVIDIA (582.67) a partir de la que da Windows (32.0.15.8267): la última cifra del tercer número y el
    /// cuarto entero. Vacío si no es de NVIDIA (el driver básico de Windows es 10.0…).
    /// </summary>
    internal static string NvidiaVersion(string windowsVersion)
    {
        var parts = windowsVersion.Split('.');
        if (parts.Length != 4 || !parts.All(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _))) return "";
        var numbers = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] < 20 || numbers[3] > 9999) return "";
        var digits = $"{numbers[2] % 10}{numbers[3]:0000}";
        return $"{digits[..3]}.{digits[3..]}";
    }

    /// <summary>
    /// La versión de AMD Software (26.12.1) que tiene puesta la gráfica: Windows la apunta en la clave del driver de pantalla
    /// (RadeonSoftwareVersion) y, si no, se mira la lista de programas.
    /// </summary>
    private static string AdrenalinVersion(List<InstalledProgram> programs, CatalogApp app)
    {
        try
        {
            using var display = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var name in display?.GetSubKeyNames().Where(n => n.All(char.IsDigit)) ?? [])
            {
                using var adapter = display!.OpenSubKey(name);
                if (adapter?.GetValue("RadeonSoftwareVersion") is string version && IsShortVersion(version)) return version.Trim();
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            Log.Debug($"No se ha podido leer la versión de AMD Software del registro: {ex.Message}");
        }
        return programs.FirstOrDefault(p => app.Detect.IsMatch(p.Name) && IsShortVersion(p.Version))?.Version ?? "";
    }

    /// <summary>Las versiones de AMD Software son del tipo 26.12.1 (año, mes y número); los números internos no sirven.</summary>
    private static bool IsShortVersion(string version) =>
        Version.TryParse(version.Trim(), out var parsed) && parsed.Major is >= 18 and < 100;

    private static string AmdChipsetVersion(List<InstalledProgram> programs) =>
        programs.FirstOrDefault(p => p.Name.StartsWith("AMD Chipset Software", StringComparison.OrdinalIgnoreCase) &&
                                     Version.TryParse(p.Version, out _))?.Version ?? "";

    /// <summary>Si latest es más nueva que installed (sin versión instalada, sí).</summary>
    private static bool IsNewer(string latest, string installed) =>
        installed.Length == 0 || !Version.TryParse(installed, out var old) || (Version.TryParse(latest, out var @new) && @new > old);

    private static bool IsFrom(string url, string domain) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    /// <summary>«Tue Dec 01, 2026», como la da el buscador de NVIDIA.</summary>
    private static DateTime? NvidiaDate(string? text) =>
        DateTime.TryParseExact(text?.Trim(), "ddd MMM dd, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    // ---- El buscador de NVIDIA ----

    private sealed record NvidiaProduct(string Name, string Id, bool IsNotebook);

    /// <summary>Los modelos del buscador de NVIDIA, con el nombre igualado al de Windows y si son de portátil.</summary>
    private static async Task<IReadOnlyList<NvidiaProduct>> NvidiaProductsAsync(CancellationToken token)
    {
        var series = XDocument.Parse(await Web.GetPageAsync(NvidiaSeries, token)).Descendants("LookupValue")
            .Where(v => ((string?)v.Element("Name") ?? "").Contains("Notebook", StringComparison.OrdinalIgnoreCase))
            .Select(v => (string?)v.Element("Value") ?? "")
            .ToHashSet();
        var products = XDocument.Parse(await Web.GetPageAsync(NvidiaProducts, token)).Descendants("LookupValue")
            .Select(v => new NvidiaProduct(NvidiaName((string?)v.Element("Name") ?? ""), (string?)v.Element("Value") ?? "",
                series.Contains((string?)v.Attribute("ParentID") ?? "")))
            .Where(p => p.Name.Length > 0 && p.Id.All(char.IsDigit) && p.Id.Length > 0)
            .ToList();
        if (products.Count < 100) throw new InvalidOperationException("la lista de modelos de NVIDIA ha llegado vacía o incompleta");
        return products;
    }

    /// <summary>«NVIDIA GeForce RTX 4070» y «GeForce RTX 4070» son el mismo: sin «NVIDIA» delante, en mayúsculas.</summary>
    private static string NvidiaName(string name) =>
        NvidiaPrefix().Replace(MachineInfo.CleanDeviceName(name), "").Trim().ToUpperInvariant();

    [GeneratedRegex(@"^NVIDIA\s+", RegexOptions.IgnoreCase)]
    private static partial Regex NvidiaPrefix();

    // https://drivers.amd.com/drivers/amd_chipset_software_8.11.26.148.exe
    [GeneratedRegex(@"https://drivers\.amd\.com/drivers/amd_chipset_software_(?<version>\d+(?:\.\d+)+)\.exe", RegexOptions.IgnoreCase)]
    private static partial Regex AmdChipsetInstaller();
}
