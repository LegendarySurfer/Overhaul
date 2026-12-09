using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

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
}

/// <summary>Una red recordada: se reconoce por la MAC de su router.</summary>
public sealed class SavedNetwork
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime LastScan { get; set; }
    public List<SavedDevice> Devices { get; set; } = [];
}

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
/// Los aparatos de cada red, en datos\ajustes\red.json: el nombre que les pone el usuario y cuándo se vio cada uno por primera
/// y por última vez, para avisar de los nuevos. Cada red se reconoce por la MAC de su router, así que el USB recuerda
/// varias (la de casa, la del trabajo…) sin mezclarlas.
/// </summary>
internal static class KnownDevices
{
    /// <summary>Los aparatos sin nombre que no se ven en este tiempo se olvidan (los móviles cambian de MAC).</summary>
    private static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(180);

    /// <summary>Con las tildes tal cual («Salón» y no «Salón»), por si alguien abre el archivo.</summary>
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    private static readonly object Sync = new();

    private static string FilePath => Path.Combine(AppPaths.Config, "red.json");

    /// <summary>Anota los aparatos de un escaneo y devuelve cuáles son nuevos y cuáles con nombre faltan.</summary>
    public static NetworkMemory Remember(string networkId, string description, IReadOnlyList<NetworkDevice> devices)
    {
        lock (Sync)
        {
            var saved = Load();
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

            var known = network.Devices
                .Where(d => d.Mac.Length > 0)
                .GroupBy(d => d.Mac, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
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
                entry.LastSeen = now;
                entry.LastIp = device.Address.ToString();
                if (device.Name?.Display is { Length: > 0 } name) entry.DetectedName = name;
                if (device.Vendor.Length > 0) entry.Vendor = device.Vendor;
            }

            foreach (var forgotten in network.Devices.Where(d => d.Name.Length == 0 && now - d.LastSeen > ForgetAfter).ToList())
            {
                network.Devices.Remove(forgotten);
                known.Remove(forgotten.Mac);
            }
            Save(saved);

            var offline = network.Devices
                .Where(d => d.Name.Length > 0 && !online.Contains(d.Mac))
                .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            return new NetworkMemory(isFirstScan, newMacs, known, offline);
        }
    }

    /// <summary>Pone (o quita, con un nombre vacío) el nombre de un aparato. Devuelve si se ha podido guardar.</summary>
    public static bool SetName(string networkId, string mac, string name)
    {
        lock (Sync)
        {
            var saved = Load();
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
            return Save(saved);
        }
    }

    private sealed class SavedNetworks
    {
        public List<SavedNetwork> Networks { get; set; } = [];
    }

    private static SavedNetworks Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new SavedNetworks();
            return JsonSerializer.Deserialize<SavedNetworks>(File.ReadAllText(FilePath), Json) ?? new SavedNetworks();
        }
        catch (Exception ex)
        {
            // Un archivo dañado no se pisa: se aparta para poder recuperarlo a mano.
            Log.Warning($"No se ha podido leer la lista de aparatos de la red ({ex.Message}). Se aparta como red.json.dañado y se empieza de cero.");
            try
            {
                File.Move(FilePath, FilePath + ".dañado", overwrite: true);
            }
            catch (Exception)
            {
                // Si tampoco se puede mover, se sobrescribirá.
            }
            return new SavedNetworks();
        }
    }

    private static bool Save(SavedNetworks saved)
    {
        try
        {
            AppPaths.Ensure(AppPaths.Config);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(saved, Json), new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido guardar la lista de aparatos de la red: {ex.Message}");
            return false;
        }
    }
}
