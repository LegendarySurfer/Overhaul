using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Overhaul.Services.Network;

/// <summary>Un aparato recordado de una red.</summary>
public sealed class SavedDevice
{
    public string Mac { get; set; } = "";

    /// <summary>El nombre que le ha puesto el usuario (vacío si no le ha puesto ninguno).</summary>
    public string Name { get; set; } = "";

    /// <summary>El último nombre que dio el propio aparato (NetBIOS, DNS o mDNS).</summary>
    public string DetectedName { get; set; } = "";

    public string Vendor { get; set; } = "";
    public string LastIp { get; set; } = "";
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }

    /// <summary>Las IP que ha tenido (el router puede darle otra cada vez), la más reciente primero.</summary>
    public List<SavedIp> Ips { get; set; } = [];
}

/// <summary>Una IP que ha tenido un aparato y cuándo se le vio con ella por primera y por última vez.</summary>
public sealed class SavedIp
{
    public string Ip { get; set; } = "";
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
}

/// <summary>Una red recordada: se reconoce por la MAC de su router.</summary>
public sealed class SavedNetwork
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime LastScan { get; set; }
    public List<SavedDevice> Devices { get; set; } = [];

    /// <summary>Lo que salió en el último escaneo, para enseñarlo al volver a abrir Overhaul.</summary>
    public LastScanResult? LastResult { get; set; }
}

/// <summary>El resultado del último escaneo de una red, tal cual se vio.</summary>
public sealed class LastScanResult
{
    public int Seconds { get; set; }
    public bool IsFirstScan { get; set; }
    public List<string> NewMacs { get; set; } = [];
    public List<ScannedDevice> Devices { get; set; } = [];
}

/// <summary>Un aparato del último escaneo (los aparatos del escaneo no se pueden guardar tal cual: la IP no se guarda bien).</summary>
public sealed class ScannedDevice
{
    public string Ip { get; set; } = "";
    public string Mac { get; set; } = "";
    public long? PingMs { get; set; }
    public bool IsThisComputer { get; set; }
    public bool IsGateway { get; set; }
    public DeviceName? Name { get; set; }
    public string Vendor { get; set; } = "";
    public bool IsPrivateMac { get; set; }
    public List<DeviceService> Services { get; set; } = [];
    public UpnpInfo? Upnp { get; set; }

    public static ScannedDevice From(NetworkDevice device) => new()
    {
        Ip = device.Address.ToString(),
        Mac = device.Mac,
        PingMs = device.PingMs,
        IsThisComputer = device.IsThisComputer,
        IsGateway = device.IsGateway,
        Name = device.Name,
        Vendor = device.Vendor,
        IsPrivateMac = device.IsPrivateMac,
        Services = device.Services.ToList(),
        Upnp = device.Upnp,
    };

    public NetworkDevice ToDevice() =>
        new(IPAddress.TryParse(Ip, out var ip) ? ip : IPAddress.None, Mac, PingMs, IsThisComputer, IsGateway, Name)
        {
            Vendor = Vendor,
            IsPrivateMac = IsPrivateMac,
            Services = Services,
            Upnp = Upnp,
        };
}

/// <summary>Un escaneo guardado: sus aparatos, lo que se sabe de la red, cuándo se hizo y cuánto tardó.</summary>
public sealed record SavedScan(IReadOnlyList<NetworkDevice> Devices, NetworkMemory Memory, DateTime ScannedAt, TimeSpan Duration);

/// <summary>Lo que se sabe de la red después de un escaneo.</summary>
/// <param name="IsFirstScan">Es la primera vez que se escanea: no se puede saber qué aparatos son nuevos.</param>
/// <param name="NewMacs">Los aparatos que no se habían visto nunca en esta red.</param>
/// <param name="Devices">Todos los aparatos recordados, por MAC.</param>
/// <param name="Offline">Los aparatos con nombre que no están ahora en la red (apagados o fuera de casa).</param>
public sealed record NetworkMemory(
    bool IsFirstScan,
    IReadOnlySet<string> NewMacs,
    IReadOnlyDictionary<string, SavedDevice> Devices,
    IReadOnlyList<SavedDevice> Offline);

/// <summary>
/// Los aparatos de cada red, en datos\ajustes.json: el nombre que les pone el usuario y cuándo se vio cada uno por primera
/// y por última vez, para avisar de los nuevos. Cada red se reconoce por la MAC de su router, así que el USB recuerda
/// varias (la de casa, la del trabajo…) sin mezclarlas.
/// </summary>
internal static class KnownDevices
{
    /// <summary>Los aparatos sin nombre que no se ven en este tiempo se olvidan (los móviles cambian de MAC).</summary>
    private static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(180);

    /// <summary>Las IP que se recuerdan de cada aparato.</summary>
    private const int MaxIps = 20;

    private static readonly object Sync = new();


    /// <summary>Anota los aparatos de un escaneo (y el escaneo entero) y devuelve cuáles son nuevos y cuáles con nombre faltan.</summary>
    public static NetworkMemory Remember(string networkId, string description, IReadOnlyList<NetworkDevice> devices, TimeSpan duration)
    {
        lock (Sync)
        {
            var saved = Load(out var readable);
            var network = saved.Networks.FirstOrDefault(n => n.Id == networkId);
            var isFirstScan = network is null;
            if (network is null)
            {
                network = new SavedNetwork { Id = networkId };
                saved.Networks.Add(network);
            }
            var now = DateTime.Now;
            network.Description = description;
            network.LastScan = now;

            var known = ByMac(network);
            var newMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var online = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var device in devices.Where(d => d.Mac.Length > 0))
            {
                online.Add(device.Mac);
                if (!known.TryGetValue(device.Mac, out var entry))
                {
                    entry = new SavedDevice { Mac = device.Mac, FirstSeen = now };
                    known[device.Mac] = entry;
                    network.Devices.Add(entry);
                    if (!isFirstScan) newMacs.Add(device.Mac);
                }
                // Los guardados antes de que hubiera historial de IP: la última que se le conocía, con sus fechas.
                if (entry.Ips.Count == 0 && entry.LastIp.Length > 0)
                {
                    entry.Ips.Add(new SavedIp { Ip = entry.LastIp, FirstSeen = entry.FirstSeen, LastSeen = entry.LastSeen });
                }
                entry.LastSeen = now;
                entry.LastIp = device.Address.ToString();
                RememberIp(entry, entry.LastIp, now);
                if (device.DetectedName is { Length: > 0 } name) entry.DetectedName = name;
                if (device.Vendor.Length > 0) entry.Vendor = device.Vendor;
            }

            network.Devices.RemoveAll(d => d.Name.Length == 0 && now - d.LastSeen > ForgetAfter);
            network.LastResult = new LastScanResult
            {
                Seconds = (int)Math.Round(duration.TotalSeconds),
                IsFirstScan = isFirstScan,
                NewMacs = newMacs.ToList(),
                Devices = devices.Select(ScannedDevice.From).ToList(),
            };
            // Si la lista no se ha podido leer, no se guarda: se quedaría solo con este escaneo.
            if (readable) Save(saved);
            return MemoryOf(network, isFirstScan, newMacs, online);
        }
    }

    /// <summary>El último escaneo de una red (sin volver a escanear), o null si no se ha escaneado nunca.</summary>
    public static SavedScan? LastScan(string networkId)
    {
        lock (Sync)
        {
            var network = Load(out _).Networks.FirstOrDefault(n => n.Id == networkId);
            if (network?.LastResult is not { Devices.Count: > 0 } last) return null;
            var devices = last.Devices.Select(d => d.ToDevice()).ToList();
            var online = devices.Where(d => d.Mac.Length > 0).Select(d => d.Mac).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newMacs = last.NewMacs.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new SavedScan(devices, MemoryOf(network, last.IsFirstScan, newMacs, online), network.LastScan, TimeSpan.FromSeconds(last.Seconds));
        }
    }

    private static void RememberIp(SavedDevice device, string ip, DateTime now)
    {
        var entry = device.Ips.FirstOrDefault(i => i.Ip == ip);
        if (entry is null)
        {
            entry = new SavedIp { Ip = ip, FirstSeen = now };
            device.Ips.Add(entry);
        }
        entry.LastSeen = now;
        device.Ips.Sort((a, b) => b.LastSeen.CompareTo(a.LastSeen));
        if (device.Ips.Count > MaxIps) device.Ips.RemoveRange(MaxIps, device.Ips.Count - MaxIps);
    }

    private static Dictionary<string, SavedDevice> ByMac(SavedNetwork network) => network.Devices
        .Where(d => d.Mac.Length > 0)
        .GroupBy(d => d.Mac, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Lo que se sabe de la red: los aparatos recordados y los que tienen nombre pero no están (online = sus MAC).</summary>
    private static NetworkMemory MemoryOf(SavedNetwork network, bool isFirstScan, IReadOnlySet<string> newMacs, IReadOnlySet<string> online)
    {
        var offline = network.Devices
            .Where(d => d.Name.Length > 0 && !online.Contains(d.Mac))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return new NetworkMemory(isFirstScan, newMacs, ByMac(network), offline);
    }

    /// <summary>Pone (o quita, con un nombre vacío) el nombre de un aparato. Devuelve si se ha podido guardar.</summary>
    public static bool SetName(string networkId, string mac, string name)
    {
        lock (Sync)
        {
            var saved = Load(out var readable);
            var network = saved.Networks.FirstOrDefault(n => n.Id == networkId);
            if (network is null)
            {
                network = new SavedNetwork { Id = networkId, LastScan = DateTime.Now };
                saved.Networks.Add(network);
            }
            var device = network.Devices.FirstOrDefault(d => d.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase));
            if (device is null)
            {
                device = new SavedDevice { Mac = mac, FirstSeen = DateTime.Now, LastSeen = DateTime.Now };
                network.Devices.Add(device);
            }
            device.Name = name;
            return readable && Save(saved);
        }
    }

    private sealed class SavedNetworks
    {
        public List<SavedNetwork> Networks { get; set; } = [];
    }

    private const string DamagedSection = Settings.Network + "-dañado";

    /// <summary>La lista de aparatos; <paramref name="readable"/> es false si no se ha podido leer (y entonces no se guarda).</summary>
    private static SavedNetworks Load(out bool readable)
    {
        readable = true;
        try
        {
            return Settings.Read<SavedNetworks>(Settings.Network) ?? new SavedNetworks();
        }
        catch (JsonException ex)
        {
            // Lo dañado no se pisa: se aparta (en la sección red-dañado) para poder recuperar a mano los nombres puestos.
            Log.Warning($"No se ha podido leer la lista de aparatos de la red ({ex.Message}). Se aparta como «{DamagedSection}» en " +
                        $"{Settings.FilePath} y se empieza de cero.");
            try
            {
                if (Settings.Read<JsonNode>(Settings.Network) is { } damaged) Settings.Write(DamagedSection, damaged);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Debug($"No se ha podido apartar la lista dañada: {moveEx.Message}");
            }
            return new SavedNetworks();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"No se ha podido leer la lista de aparatos de la red: {ex.Message}");
            readable = false;
            return new SavedNetworks();
        }
    }

    private static bool Save(SavedNetworks saved)
    {
        try
        {
            Settings.Write(Settings.Network, saved);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido guardar la lista de aparatos de la red: {ex.Message}");
            return false;
        }
    }
}
