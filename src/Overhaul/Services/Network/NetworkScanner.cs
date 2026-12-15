using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Overhaul.Services.Network;

/// <summary>
/// Una red a la que está conectado este equipo y el rango de direcciones que se escanea. InterfaceIndex es el número que
/// Windows le da al adaptador (para preguntar por ARP por él), DnsSuffix, el dominio de la red («home», «empresa.local»),
/// y AdapterDescription, la tarjeta de red («Intel(R) Wi-Fi 6 AX201 160MHz»).
/// </summary>
public sealed record LocalNetwork(
    string AdapterName,
    string Kind,
    IPAddress Address,
    int PrefixLength,
    IPAddress? Gateway,
    string Mac,
    uint First,
    uint Last,
    bool IsLimited,
    int InterfaceIndex,
    string DnsSuffix,
    string AdapterDescription)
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

    /// <summary>Si una dirección es de esta red (de la red completa, no solo de la parte que se escanea).</summary>
    public bool Contains(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        (NetworkScanner.ToUInt(address) & Mask) == (NetworkScanner.ToUInt(Address) & Mask);
}

/// <summary>Un aparato encontrado en la red.</summary>
public sealed record NetworkDevice(IPAddress Address, string Mac, long? PingMs, bool IsThisComputer, bool IsGateway, DeviceName? Name = null)
{
    public bool RespondsToPing => PingMs is not null;

    /// <summary>El fabricante según la MAC, o vacío si no está en la lista (o la MAC es privada).</summary>
    public string Vendor { get; init; } = "";

    /// <summary>MAC inventada por el aparato (móviles con MAC aleatoria, máquinas virtuales): no dice la marca.</summary>
    public bool IsPrivateMac { get; init; }

    /// <summary>Lo que ofrece: su web, MQTT, escritorio remoto… (puertos abiertos y lo que anuncia por mDNS y UPnP).</summary>
    public IReadOnlyList<DeviceService> Services { get; init; } = [];

    /// <summary>Lo que cuenta de sí mismo por UPnP (nombre, marca y modelo), si contesta.</summary>
    public UpnpInfo? Upnp { get; init; }

    /// <summary>
    /// El nombre que da el propio aparato: el de NetBIOS, mDNS o DNS; si no tiene, el que anuncia por UPnP; y si tampoco,
    /// el título de su página web (si dice algo: «Login» o «Index» no valen). Vacío si no da ninguno.
    /// </summary>
    public string DetectedName =>
        Name?.Display is { Length: > 0 } name ? name
        : Upnp?.FriendlyName is { Length: > 0 } upnp ? upnp
        : WebTitleName;

    /// <summary>El título de su web que sirve como nombre, o vacío.</summary>
    public string WebTitleName => Services.Select(s => s.Title).FirstOrDefault(ServiceScanner.IsNameLike) ?? "";

    /// <summary>De dónde sale DetectedName, para explicarlo.</summary>
    public string DetectedNameSource =>
        Name?.Display is { Length: > 0 } ? ""
        : Upnp?.FriendlyName is { Length: > 0 } ? "UPnP"
        : WebTitleName.Length > 0 ? "web" : "";

    /// <summary>Los servicios que conviene revisar (sin contraseña, sin cifrar…).</summary>
    public IEnumerable<DeviceService> RiskyServices => Services.Where(s => s.HasWarning);
}

/// <summary>El resultado de un escaneo: los aparatos y la MAC del router, que sirve para reconocer la red otro día.</summary>
public sealed record NetworkScan(IReadOnlyList<NetworkDevice> Devices, string RouterMac);

/// <summary>El resultado de hacer varios pings a un aparato.</summary>
public sealed record PingSummary(int Sent, int Received, long MinMs, long AvgMs, long MaxMs)
{
    public int LostPercent => Sent == 0 ? 0 : (Sent - Received) * 100 / Sent;
}

/// <summary>
/// Escáner de la red local, sin instalar nada:
/// 1. Ping a todas las direcciones a la vez (unos segundos).
/// 2. La tabla ARP de Windows: al intentar el ping, Windows pregunta en la red quién tiene cada dirección, así que ahí
///    aparecen también los aparatos que no contestan al ping (por ejemplo, los PC con el cortafuegos de Windows).
/// 3. Los que solo están en la tabla ARP se confirman con una pregunta ARP nueva (ResolveIpNetEntry2 borra la entrada
///    guardada y vuelve a preguntar), porque la tabla puede guardar aparatos que ya se han desconectado.
/// </summary>
internal static class NetworkScanner
{
    /// <summary>Como mucho se escanean 1022 direcciones (una red /22); en redes más grandes, solo la /24 de este equipo.</summary>
    private const int MaxHosts = 1022;

    private static readonly TimeSpan PingTimeout = TimeSpan.FromMilliseconds(1200);

    /// <summary>Lo que se espera al final a la lista de fabricantes, si aún se está descargando.</summary>
    private static readonly TimeSpan VendorsWait = TimeSpan.FromSeconds(10);

    // ---- Redes de este equipo ----

    /// <summary>Las redes que se pueden escanear. Si no hay ninguna, whyNone dice por qué, para explicárselo al usuario.</summary>
    public static IReadOnlyList<LocalNetwork> DetectNetworks(out string whyNone)
    {
        var networks = new List<LocalNetwork>();
        var selfAssigned = false;
        var notScannable = false;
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
            int index;
            try
            {
                index = properties.GetIPv4Properties()?.Index ?? 0;
            }
            catch (NetworkInformationException)
            {
                index = 0;
            }

            foreach (var unicast in properties.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var address = unicast.Address;
                var prefix = unicast.PrefixLength;
                if (IPAddress.IsLoopback(address)) continue;
                // 169.254.x.x: Windows se la pone a sí mismo cuando nadie le da dirección (falla el DHCP del router).
                if (address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                {
                    selfAssigned = true;
                    continue;
                }
                // Una VPN o una conexión directa entre dos equipos (/31, /32): no hay red que recorrer.
                if (prefix is < 8 or > 30)
                {
                    notScannable = true;
                    continue;
                }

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
                networks.Add(new LocalNetwork(nic.Name, kind, address, prefix, gateway, mac, first, last, limited, index,
                    properties.DnsSuffix?.Trim().TrimEnd('.') ?? "", nic.Description?.Trim() ?? ""));
            }
        }

        whyNone = networks.Count > 0 ? ""
            : selfAssigned ? "Este equipo está conectado, pero el router no le ha dado dirección (tiene una 169.254.x.x, la que se " +
                             "pone Windows cuando nadie le contesta). Prueba a desconectar y volver a conectar el Wi-Fi o el cable, o a reiniciar el router."
            : notScannable ? "Este equipo solo está conectado a redes que no se pueden recorrer (una VPN o una conexión directa entre dos equipos)."
            : "Este equipo no está conectado a ninguna red.";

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

        // La lista de fabricantes se carga mientras tanto; si falta, se descarga en segundo plano.
        // (StartNew y no Task.Run, que juntaría la carga y la descarga en una sola tarea: aquí se esperan por separado.)
        var vendors = Task.Factory.StartNew(Vendors.StartLoading, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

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
            if (AskArp(ip, network.InterfaceIndex) is { } mac) confirmed[ip] = mac;
            return ValueTask.CompletedTask;
        });

        // Los que contestan al ping pero no están en la tabla (raro): se pregunta su MAC directamente.
        var missingMac = replies.Keys.Where(ip => !arp.ContainsKey(ip) && ip != self).ToList();
        var asked = new ConcurrentDictionary<uint, string>();
        await Parallel.ForEachAsync(missingMac, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = token }, (ip, _) =>
        {
            if (AskArp(ip, network.InterfaceIndex) is { } mac) asked[ip] = mac;
            return ValueTask.CompletedTask;
        });
        foreach (var (ip, mac) in asked) arp[ip] = mac;

        var found = replies.Keys.Union(confirmed.Keys).Append(self).Distinct().OrderBy(ip => ip).ToList();
        var addresses = found.Select(ToIp).ToList();
        var others = found.Where(ip => ip != self).Select(ToIp).ToList();

        // 4. A la vez: el nombre de cada uno (este equipo ya se sabe cómo se llama), lo que cuenta de sí mismo por mDNS
        //    (nombre .local y servicios) y por UPnP (nombre, marca y modelo), y qué puertos conocidos tiene abiertos.
        context.Report($"Buscando el nombre y los servicios de {found.Count} aparatos…", 80);
        var namesTask = NameResolver.ResolveAsync(others, network.DnsSuffix, token);
        var mdnsTask = Mdns.DiscoverAsync(network.Address, others, token);
        var upnpTask = Upnp.DiscoverAsync(network.Address, others, token);
        var portsTask = ServiceScanner.ScanPortsAsync(addresses, token);
        var names = await namesTask;
        var mdns = await mdnsTask;
        var upnp = await upnpTask;
        var ports = await portsTask;

        // 5. Los servicios de cada uno; de los que tienen web, su título; y si alguno deja entrar sin contraseña.
        var services = addresses.ToDictionary(
            address => address,
            address => ServiceScanner.Build(address, ports.GetValueOrDefault(address) ?? [], mdns.GetValueOrDefault(address),
                upnp.GetValueOrDefault(address)));
        if (services.Values.Any(list => list.Any(s => s.IsWeb)))
        {
            context.Report("Leyendo las páginas web de los aparatos…", 90);
            services = await ServiceScanner.AddTitlesAsync(services, token);
        }
        context.Report("Comprobando si algún servicio deja entrar sin contraseña…", 94);
        services = await ServiceScanner.AddWarningsAsync(services, ports, token);

        // Sin lista (solo si no se ha podido leer la que lleva Overhaul) y con la descarga en marcha, se espera un poco; si
        // tarda más, se sigue sin ella y estará para el próximo escaneo.
        try
        {
            var download = await vendors;
            if (!Vendors.IsLoaded && !download.IsCompleted)
            {
                context.Report("Descargando la lista de fabricantes…", 96);
                await Task.WhenAny(download, Task.Delay(VendorsWait, token));
                token.ThrowIfCancellationRequested();
            }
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
            // De este equipo se sabe qué tarjeta de red es, que dice más que la marca (y sirve aunque use una MAC privada).
            var vendor = ip == self && network.AdapterDescription.Length > 0 ? network.AdapterDescription
                : isPrivate ? "" : Vendors.Lookup(mac) ?? "";
            devices.Add(new NetworkDevice(address, mac, pingMs, ip == self, ip == gateway, name)
            {
                Vendor = vendor,
                IsPrivateMac = isPrivate,
                Services = services[address],
                Upnp = ip == self ? null : upnp.GetValueOrDefault(address),
            });
        }

        // La MAC del router identifica la red (NetworkId). Si está fuera del rango escaneado, se le pregunta.
        var routerMac = gateway == 0 ? ""
            : gateway == self ? network.Mac
            : devices.FirstOrDefault(d => d.IsGateway)?.Mac is { Length: > 0 } inRange ? inRange
            : AskArp(gateway, network.InterfaceIndex) ?? "";

        context.Report("Terminado", 100);
        return new NetworkScan(devices, routerMac);
    }

    /// <summary>
    /// La MAC del router sin escanear: se le pregunta solo a él (tarda unas décimas). Vacía si la red no tiene router o
    /// no contesta.
    /// </summary>
    public static string AskRouterMac(LocalNetwork network) =>
        network.Gateway is not { } gateway ? ""
        : gateway.Equals(network.Address) ? network.Mac
        : AskArp(ToUInt(gateway), network.InterfaceIndex) ?? "";

    /// <summary>Cómo se reconoce la red otro día: por la MAC de su router (la IP 192.168.1.1 la tienen casi todas); sin router, por su rango.</summary>
    public static string NetworkId(LocalNetwork network, string routerMac) =>
        routerMac.Length > 0 ? $"router {routerMac}" : $"red {network.NetworkText}";

    /// <summary>Un ping: lo que tarda en responder, o null si no responde (o la dirección no se alcanza).</summary>
    public static async Task<long?> PingOnceAsync(IPAddress ip, CancellationToken token)
    {
        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(ip, PingTimeout, cancellationToken: token);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (PingException)
        {
            return null;
        }
    }

    /// <summary>Hace varios pings seguidos a una dirección (uno cada 0,6 s) y resume cuántos responden y cuánto tardan.</summary>
    public static async Task<PingSummary> PingManyAsync(IPAddress ip, int count)
    {
        long min = long.MaxValue, max = 0, total = 0;
        var received = 0;
        using var ping = new Ping();
        for (var i = 0; i < count; i++)
        {
            try
            {
                var reply = await ping.SendPingAsync(ip, PingTimeout);
                if (reply.Status == IPStatus.Success)
                {
                    var ms = reply.RoundtripTime;
                    received++;
                    total += ms;
                    if (ms < min) min = ms;
                    if (ms > max) max = ms;
                }
            }
            catch (PingException)
            {
                // Dirección inalcanzable: cuenta como perdido.
            }
            if (i < count - 1) await Task.Delay(600);
        }
        return new PingSummary(count, received, received > 0 ? min : 0, received > 0 ? total / received : 0, max);
    }

    // ---- ARP ----

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpNetTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order);

    [DllImport("iphlpapi.dll")]
    private static extern int SendARP(uint destination, uint source, byte[] macAddress, ref int length);

    [DllImport("iphlpapi.dll")]
    private static extern int ResolveIpNetEntry2(byte[] row, IntPtr sourceAddress);

    private const int RowSize = 24; // MIB_IPNETROW: índice, longitud de la MAC, MAC (8 bytes), dirección y tipo.
    private const int TypeDynamic = 3;
    private const int TypeStatic = 4;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorBadNetName = 67; // ResolveIpNetEntry2: nadie ha contestado.

    // MIB_IPNET_ROW2 (88 bytes): la dirección (SOCKADDR_INET, la familia y la IPv4 en el byte 4), el índice del adaptador
    // en el 28, la MAC en el 40 y su longitud en el 72.
    private const int Row2Size = 88;
    private const int Row2Interface = 28;
    private const int Row2Mac = 40;
    private const int Row2MacLength = 72;
    private const ushort AfInet = 2;

    /// <summary>Las entradas válidas de la tabla ARP que caen dentro del rango de la red: dirección → MAC.</summary>
    private static Dictionary<uint, string> ReadArpTable(LocalNetwork network)
    {
        var result = new Dictionary<uint, string>();
        var size = 0;
        GetIpNetTable(IntPtr.Zero, ref size, false);
        if (size <= 0) return result;

        // Justo después del barrido de ping la tabla cambia mucho: si ha crecido entre las dos llamadas, se pide con el
        // tamaño nuevo (size ya lo trae).
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var status = GetIpNetTable(buffer, ref size, false);
            for (var attempt = 0; status == ErrorInsufficientBuffer && attempt < 5; attempt++)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = Marshal.AllocHGlobal(size);
                status = GetIpNetTable(buffer, ref size, false);
            }
            if (status != 0)
            {
                Log.Warning($"No se ha podido leer la tabla ARP de Windows (error {status}): solo saldrán los aparatos que responden al ping.");
                return result;
            }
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

    /// <summary>
    /// Pregunta en la red quién tiene esa dirección. Devuelve su MAC, o null si nadie contesta (tarda unos segundos).
    /// ResolveIpNetEntry2 borra lo que Windows tuviera guardado de esa dirección y vuelve a preguntar; SendARP, en cambio,
    /// devuelve lo guardado sin preguntar, así que solo se usa si la otra no está disponible.
    /// </summary>
    private static string? AskArp(uint ip, int interfaceIndex)
    {
        try
        {
            var row = new byte[Row2Size];
            BitConverter.GetBytes(AfInet).CopyTo(row, 0);
            ToIp(ip).GetAddressBytes().CopyTo(row, 4);
            BitConverter.GetBytes(interfaceIndex).CopyTo(row, Row2Interface);
            var status = ResolveIpNetEntry2(row, IntPtr.Zero);
            if (status == 0)
            {
                return BitConverter.ToInt32(row, Row2MacLength) == 6 && FormatMac(row[Row2Mac..(Row2Mac + 6)]) is { Length: > 0 } text ? text : null;
            }
            if (status == ErrorBadNetName) return null;

            var mac = new byte[6];
            var length = mac.Length;
            var destination = BitConverter.ToUInt32(ToIp(ip).GetAddressBytes(), 0); // En el orden de la red, como lo pide la API.
            return SendARP(destination, 0, mac, ref length) == 0 && length == 6 ? FormatMac(mac) is { Length: > 0 } macText ? macText : null : null;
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
