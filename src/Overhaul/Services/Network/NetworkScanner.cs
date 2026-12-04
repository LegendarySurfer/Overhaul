using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Overhaul.Services.Network;

/// <summary>Una red a la que está conectado este equipo y el rango de direcciones que se escanea.</summary>
public sealed record LocalNetwork(
    string AdapterName,
    string Kind,
    IPAddress Address,
    int PrefixLength,
    IPAddress? Gateway,
    string Mac,
    uint First,
    uint Last,
    bool IsLimited)
{
    public int HostCount => (int)(Last - First + 1);

    /// <summary>Para el selector: «Wi-Fi · 192.168.1.47 · 254 direcciones».</summary>
    public string Description => string.Join(" · ", new[] { Kind.Length > 0 ? Kind : AdapterName, Address.ToString(), $"{HostCount} direcciones" });

    public string RangeText => $"{NetworkScanner.ToIp(First)} – {NetworkScanner.ToIp(Last)}";

    private uint Mask => uint.MaxValue << (32 - PrefixLength);

    /// <summary>La red completa, como «192.168.1.0/24».</summary>
    public string NetworkText => $"{NetworkScanner.ToIp(NetworkScanner.ToUInt(Address) & Mask)}/{PrefixLength}";

    /// <summary>La dirección de difusión de la red completa (192.168.1.255 en una /24).</summary>
    public IPAddress Broadcast => NetworkScanner.ToIp(NetworkScanner.ToUInt(Address) | ~Mask);
}

/// <summary>Un aparato encontrado en la red.</summary>
public sealed record NetworkDevice(IPAddress Address, string Mac, long? PingMs, bool IsThisComputer, bool IsGateway, DeviceName? Name = null)
{
    public bool RespondsToPing => PingMs is not null;

    /// <summary>El fabricante según la MAC, o vacío si no está en la lista (o la MAC es privada).</summary>
    public string Vendor { get; init; } = "";

    /// <summary>MAC inventada por el aparato (móviles con MAC aleatoria, máquinas virtuales): no dice la marca.</summary>
    public bool IsPrivateMac { get; init; }

    /// <summary>Lo que ofrece: su web, MQTT, escritorio remoto… (puertos abiertos y lo que anuncia por mDNS).</summary>
    public IReadOnlyList<DeviceService> Services { get; init; } = [];
}

/// <summary>El resultado de un escaneo: los aparatos y la MAC del router, que sirve para reconocer la red otro día.</summary>
public sealed record NetworkScan(IReadOnlyList<NetworkDevice> Devices, string RouterMac);

/// <summary>
/// Escáner de la red local, sin instalar nada:
/// 1. Ping a todas las direcciones a la vez (unos segundos).
/// 2. La tabla ARP de Windows: al intentar el ping, Windows pregunta en la red quién tiene cada dirección, así que ahí
///    aparecen también los aparatos que no contestan al ping (por ejemplo, los PC con el cortafuegos de Windows).
/// 3. Los que solo están en la tabla ARP se confirman con una pregunta ARP directa, porque la tabla puede guardar
///    aparatos que ya se han desconectado.
/// </summary>
internal static class NetworkScanner
{
    /// <summary>Como mucho se escanean 1022 direcciones (una red /22); en redes más grandes, solo la /24 de este equipo.</summary>
    private const int MaxHosts = 1022;

    private static readonly TimeSpan PingTimeout = TimeSpan.FromMilliseconds(1200);

    // ---- Redes de este equipo ----

    public static IReadOnlyList<LocalNetwork> DetectNetworks()
    {
        var networks = new List<LocalNetwork>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            IPInterfaceProperties properties;
            try
            {
                properties = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            var gateway = properties.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            var kind = nic.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => "Wi-Fi",
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => "Cable",
                _ => "",
            };
            var mac = FormatMac(nic.GetPhysicalAddress().GetAddressBytes());

            foreach (var unicast in properties.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var address = unicast.Address;
                var prefix = unicast.PrefixLength;
                if (IPAddress.IsLoopback(address) || address.ToString().StartsWith("169.254.", StringComparison.Ordinal)) continue;
                if (prefix is < 8 or > 30) continue;

                var ip = ToUInt(address);
                var mask = uint.MaxValue << (32 - prefix);
                var first = (ip & mask) + 1;
                var last = (ip | ~mask) - 1;
                var limited = last - first + 1 > MaxHosts;
                if (limited)
                {
                    first = (ip & 0xFFFFFF00) + 1;
                    last = (ip & 0xFFFFFF00) + 254;
                }
                networks.Add(new LocalNetwork(nic.Name, kind, address, prefix, gateway, mac, first, last, limited));
            }
        }

        // Primero las que tienen router (la red de verdad; las de máquinas virtuales no suelen tenerlo) y el cable antes que el Wi-Fi.
        return networks
            .OrderByDescending(n => n.Gateway is not null)
            .ThenBy(n => n.Kind switch { "Cable" => 0, "Wi-Fi" => 1, _ => 2 })
            .ToList();
    }

    // ---- Escanear ----

    public static async Task<NetworkScan> ScanAsync(LocalNetwork network, TaskContext context)
    {
        var token = context.Token;
        var total = network.HostCount;
        var self = ToUInt(network.Address);
        var gateway = network.Gateway is { } g ? ToUInt(g) : 0;

        // La lista de fabricantes se carga (o se descarga la primera vez) mientras tanto.
        var vendors = Vendors.EnsureLoadedAsync(context);

        // 1. Ping a todas a la vez (como mucho 128 a la vez).
        var replies = new ConcurrentDictionary<uint, long>();
        var done = 0;
        using (var gate = new SemaphoreSlim(128))
        {
            var pings = Enumerable.Range(0, total).Select(async offset =>
            {
                var target = network.First + (uint)offset;
                await gate.WaitAsync(token);
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync(ToIp(target), PingTimeout, cancellationToken: token);
                    if (reply.Status == IPStatus.Success) replies[target] = reply.RoundtripTime;
                }
                catch (PingException)
                {
                    // Dirección inalcanzable: no hay nadie.
                }
                finally
                {
                    gate.Release();
                    var count = Interlocked.Increment(ref done);
                    if (count % 16 == 0 || count == total)
                    {
                        context.Report($"Preguntando a {count} de {total} direcciones… ({replies.Count} responden)", count * 70.0 / total);
                    }
                }
            });
            await Task.WhenAll(pings);
        }

        // 2. La tabla ARP: quién ha contestado a «¿quién tiene esta dirección?», aunque no conteste al ping.
        context.Report("Comprobando los que no responden al ping…", 75);
        var arp = ReadArpTable(network);

        // 3. Los que solo están en la tabla ARP se confirman (la tabla puede tener aparatos que ya se han ido).
        var onlyArp = arp.Keys.Where(ip => !replies.ContainsKey(ip) && ip != self).ToList();
        var confirmed = new ConcurrentDictionary<uint, string>();
        await Parallel.ForEachAsync(onlyArp, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = token }, (ip, _) =>
        {
            if (AskArp(ip) is { } mac) confirmed[ip] = mac;
            return ValueTask.CompletedTask;
        });

        // Los que contestan al ping pero no están en la tabla (raro): se pregunta su MAC directamente.
        foreach (var ip in replies.Keys.Where(ip => !arp.ContainsKey(ip) && ip != self))
        {
            if (AskArp(ip) is { } mac) arp[ip] = mac;
        }

        var found = replies.Keys.Union(confirmed.Keys).Append(self).Distinct().OrderBy(ip => ip).ToList();
        var addresses = found.Select(ToIp).ToList();
        var others = found.Where(ip => ip != self).Select(ToIp).ToList();

        // 4. A la vez: el nombre de cada uno (este equipo ya se sabe cómo se llama), lo que cuenta de sí mismo por mDNS
        //    (nombre .local y servicios) y qué puertos conocidos tiene abiertos.
        context.Report($"Buscando el nombre y los servicios de {found.Count} aparatos…", 80);
        var namesTask = NameResolver.ResolveAsync(others, token);
        var mdnsTask = Mdns.DiscoverAsync(network.Address, others, token);
        var portsTask = ServiceScanner.ScanPortsAsync(addresses, token);
        var names = await namesTask;
        var mdns = await mdnsTask;
        var ports = await portsTask;

        // 5. Los servicios de cada uno y, de los que tienen web, su título.
        var services = addresses.ToDictionary(
            address => address,
            address => ServiceScanner.Build(address, ports.GetValueOrDefault(address) ?? [], mdns.GetValueOrDefault(address)));
        if (services.Values.Any(list => list.Any(s => s.IsWeb)))
        {
            context.Report("Leyendo las páginas web de los aparatos…", 92);
            services = await ServiceScanner.AddTitlesAsync(services, token);
        }

        try
        {
            await vendors;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning($"No se ha podido cargar la lista de fabricantes: {ex.Message}");
        }

        var devices = new List<NetworkDevice>();
        foreach (var ip in found)
        {
            var address = ToIp(ip);
            var mac = ip == self ? network.Mac : confirmed.TryGetValue(ip, out var m) ? m : arp.GetValueOrDefault(ip, "");
            long? pingMs = replies.TryGetValue(ip, out var ms) ? ms : null;
            var name = ip == self ? new DeviceName(Environment.MachineName, "") : names.GetValueOrDefault(address) ?? new DeviceName("", "");
            if (ip != self && mdns.TryGetValue(address, out var announced))
            {
                name = name with { Mdns = announced.HostName, Announced = announced.FriendlyName };
            }
            var isPrivate = Vendors.IsPrivate(mac);
            devices.Add(new NetworkDevice(address, mac, pingMs, ip == self, ip == gateway, name)
            {
                Vendor = isPrivate ? "" : Vendors.Lookup(mac) ?? "",
                IsPrivateMac = isPrivate,
                Services = services[address],
            });
        }

        // La MAC del router identifica la red (la IP 192.168.1.1 la tienen casi todas). Si está fuera del rango escaneado, se le pregunta.
        var routerMac = gateway == 0 ? ""
            : gateway == self ? network.Mac
            : devices.FirstOrDefault(d => d.IsGateway)?.Mac is { Length: > 0 } inRange ? inRange
            : AskArp(gateway) ?? "";

        context.Report("Terminado", 100);
        return new NetworkScan(devices, routerMac);
    }

    // ---- ARP ----

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpNetTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order);

    [DllImport("iphlpapi.dll")]
    private static extern int SendARP(uint destination, uint source, byte[] macAddress, ref int length);

    private const int RowSize = 24; // MIB_IPNETROW: índice, longitud de la MAC, MAC (8 bytes), dirección y tipo.
    private const int TypeDynamic = 3;
    private const int TypeStatic = 4;

    /// <summary>Las entradas válidas de la tabla ARP que caen dentro del rango de la red: dirección → MAC.</summary>
    private static Dictionary<uint, string> ReadArpTable(LocalNetwork network)
    {
        var result = new Dictionary<uint, string>();
        var size = 0;
        GetIpNetTable(IntPtr.Zero, ref size, false);
        if (size <= 0) return result;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpNetTable(buffer, ref size, false) != 0) return result;
            var count = Marshal.ReadInt32(buffer);
            for (var i = 0; i < count; i++)
            {
                var row = buffer + 4 + i * RowSize;
                var macLength = Marshal.ReadInt32(row, 4);
                var mac = new byte[8];
                Marshal.Copy(row + 8, mac, 0, 8);
                var address = new byte[4];
                Marshal.Copy(row + 16, address, 0, 4);
                var type = Marshal.ReadInt32(row, 20);

                var ip = ToUInt(new IPAddress(address));
                if (ip < network.First || ip > network.Last) continue;
                if (type is not (TypeDynamic or TypeStatic) || macLength != 6) continue;
                var text = FormatMac(mac[..6]);
                if (text.Length > 0) result[ip] = text;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    /// <summary>Pregunta en la red quién tiene esa dirección. Devuelve su MAC, o null si nadie contesta (tarda unos segundos).</summary>
    private static string? AskArp(uint ip)
    {
        try
        {
            var mac = new byte[6];
            var length = mac.Length;
            var destination = BitConverter.ToUInt32(ToIp(ip).GetAddressBytes(), 0); // En el orden de la red, como lo pide la API.
            return SendARP(destination, 0, mac, ref length) == 0 && length == 6 ? FormatMac(mac) is { Length: > 0 } text ? text : null : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- Utilidades ----

    /// <summary>MAC como la muestra Windows (00-11-22-AA-BB-CC); vacía si es todo ceros o todo FF.</summary>
    private static string FormatMac(byte[] bytes)
    {
        if (bytes.Length != 6 || bytes.All(b => b == 0) || bytes.All(b => b == 0xFF)) return "";
        return string.Join("-", bytes.Select(b => b.ToString("X2")));
    }

    public static uint ToUInt(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
    }

    public static IPAddress ToIp(uint value) =>
        new(new byte[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });
}
