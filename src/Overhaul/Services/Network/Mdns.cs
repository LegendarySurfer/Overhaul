using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Network;

/// <summary>Un servicio que un aparato anuncia por mDNS: su tipo («_http._tcp»), su nombre, su puerto y sus datos (TXT).</summary>
public sealed record MdnsService(string Type, string Instance, int Port, IReadOnlyDictionary<string, string> Txt);

/// <summary>Lo que un aparato cuenta de sí mismo por mDNS: su nombre .local y los servicios que anuncia.</summary>
public sealed partial record MdnsInfo(string HostName, IReadOnlyList<MdnsService> Services)
{
    /// <summary>
    /// Servicios cuyo nombre suele ser el del aparato («Salón», «HP OfficeJet Pro 8020», «iPhone de Pablo»), por orden de
    /// preferencia. Los demás (Spotify, HomeKit…) a menudo llevan un código en lugar de un nombre.
    /// </summary>
    private static readonly string[] NamingServices =
    [
        "_googlecast._tcp", "_companion-link._tcp", "_airplay._tcp", "_raop._tcp", "_ipp._tcp", "_ipps._tcp", "_printer._tcp",
        "_pdl-datastream._tcp", "_uscan._tcp", "_esphomelib._tcp", "_workstation._tcp", "_smb._tcp", "_http._tcp",
    ];

    /// <summary>El nombre con el que se anuncia en la red, o vacío.</summary>
    public string FriendlyName
    {
        get
        {
            foreach (var type in NamingServices)
            {
                foreach (var service in Services.Where(s => s.Type == type))
                {
                    if (type == "_googlecast._tcp")
                    {
                        // El nombre de un Chromecast es un código; el que le puso su dueño va en «fn».
                        if (service.Txt.TryGetValue("fn", out var friendly) && friendly.Trim().Length > 0) return friendly.Trim();
                        continue;
                    }
                    var name = service.Instance;
                    if (type == "_raop._tcp" && name.IndexOf('@') is var at and >= 0) name = name[(at + 1)..]; // «AABBCCDDEEFF@Salón»
                    name = BracketSuffix().Replace(name, "").Trim(); // «raspberrypi [b8:27:eb:…]», «HP OfficeJet [1A2B3C]»
                    if (name.Length > 0) return name;
                }
            }
            return "";
        }
    }

    [GeneratedRegex(@"\s*\[[^\]]*\]\s*$")]
    private static partial Regex BracketSuffix();
}

/// <summary>
/// mDNS, los nombres «.local»: se pregunta a toda la red a la vez y cada aparato contesta por sí mismo. Lo usan los Mac
/// y los iPhone, Linux y las Raspberry Pi, las impresoras, los Chromecast, ESPHome y muchas placas ESP32.
/// 1. A cada aparato, su nombre .local (búsqueda inversa por su IP) y qué tipos de servicio anuncia (DNS-SD).
/// 2. De cada tipo encontrado, los servicios concretos: su nombre, su puerto y sus datos.
/// Las preguntas salen de un puerto cualquiera, no del 5353: así los aparatos contestan directamente a este equipo
/// (RFC 6762, 6.7) y no hay que pelearse con Windows por el puerto 5353.
/// </summary>
internal static class Mdns
{
    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);
    private static readonly TimeSpan FirstRound = TimeSpan.FromSeconds(1.2);
    private static readonly TimeSpan SecondRound = TimeSpan.FromSeconds(1.5);

    private const string ServiceTypesName = "_services._dns-sd._udp.local";
    private const int TypeA = 1;
    private const int TypePtr = 12;
    private const int TypeTxt = 16;
    private const int TypeSrv = 33;

    /// <summary>Pregunta por los aparatos de la red. Nunca falla: sin respuesta (o sin red), devuelve vacío.</summary>
    public static async Task<Dictionary<IPAddress, MdnsInfo>> DiscoverAsync(IPAddress localAddress, IReadOnlyList<IPAddress> addresses,
        CancellationToken token)
    {
        try
        {
            return await RunAsync(localAddress, addresses, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sin red, o una respuesta rara de algún aparato: el escaneo sigue sin los nombres .local.
            Log.Warning($"No se ha podido preguntar por los nombres .local (mDNS): {ex.Message}");
            return [];
        }
    }

    private static async Task<Dictionary<IPAddress, MdnsInfo>> RunAsync(IPAddress localAddress, IReadOnlyList<IPAddress> addresses,
        CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(localAddress, 0));
        // Que las preguntas salgan por la tarjeta de red de esta red (el equipo puede tener varias).
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, localAddress.GetAddressBytes());
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);

        var answers = new Answers();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receiving = ReceiveAsync(socket, answers, stop.Token);
        try
        {
            await SendAsync(socket, addresses.Select(ReverseName).Append(ServiceTypesName), token);
            await Task.Delay(FirstRound, token);

            var types = answers.ServiceTypes();
            if (types.Count > 0)
            {
                await SendAsync(socket, types, token);
                await Task.Delay(SecondRound, token);
            }
        }
        finally
        {
            stop.Cancel();
            await receiving;
        }
        return answers.Result();
    }

    /// <summary>Una pregunta por paquete: hay aparatos pequeños (ESP8266) que solo leen la primera.</summary>
    private static async Task SendAsync(Socket socket, IEnumerable<string> names, CancellationToken token)
    {
        foreach (var name in names)
        {
            await socket.SendToAsync(Query(name), SocketFlags.None, Group, token);
        }
    }

    private static async Task ReceiveAsync(Socket socket, Answers answers, CancellationToken token)
    {
        var buffer = new byte[9000];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, token);
                if (result.RemoteEndPoint is IPEndPoint from) answers.Add(from.Address, buffer.AsSpan(0, result.ReceivedBytes).ToArray());
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                // Un aviso de la red (por ejemplo, un ICMP): se sigue escuchando.
            }
        }
    }

    /// <summary>«192.168.1.47» → «47.1.168.192.in-addr.arpa».</summary>
    private static string ReverseName(IPAddress address) =>
        string.Join('.', Enumerable.Reverse(address.GetAddressBytes())) + ".in-addr.arpa";

    /// <summary>Pregunta de tipo PTR con el bit «respuesta directa» (QU) en la clase.</summary>
    private static byte[] Query(string name)
    {
        var packet = new List<byte> { 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            packet.Add((byte)bytes.Length);
            packet.AddRange(bytes);
        }
        packet.AddRange([0x00, 0x00, (byte)TypePtr, 0x80, 0x01]);
        return [.. packet];
    }

    // ---- Respuestas ----

    /// <summary>Un registro de una respuesta (solo los tipos que interesan).</summary>
    private sealed record DnsRecord(string[] Name, int Type)
    {
        public string[] Target { get; init; } = [];
        public IPAddress? Address { get; init; }
        public int Port { get; init; }
        public Dictionary<string, string> Txt { get; init; } = [];
    }

    /// <summary>Junta las respuestas que van llegando. Se rellena desde el hilo que escucha y se lee desde el principal.</summary>
    private sealed class Answers
    {
        private readonly object _sync = new();
        private readonly Dictionary<IPAddress, string> _reverse = [];                // IP → nombre .local (búsqueda inversa)
        private readonly Dictionary<IPAddress, string> _hosts = [];                  // IP → nombre .local (registro A)
        private readonly Dictionary<IPAddress, HashSet<string>> _types = [];         // IP → tipos de servicio que anuncia
        private readonly Dictionary<IPAddress, HashSet<string>> _instances = [];     // IP → servicios concretos
        private readonly Dictionary<string, string[]> _labels = [];                  // servicio → sus etiquetas
        private readonly Dictionary<string, (int Port, string Target)> _srv = [];    // servicio → puerto y nombre del aparato
        private readonly Dictionary<string, Dictionary<string, string>> _txt = [];   // servicio → datos

        public void Add(IPAddress from, byte[] packet)
        {
            List<DnsRecord> records;
            try
            {
                records = Read(packet);
            }
            catch (Exception)
            {
                return; // Paquete roto o de otro tipo: se ignora.
            }
            lock (_sync)
            {
                foreach (var record in records) Apply(from, record);
            }
        }

        public List<string> ServiceTypes()
        {
            lock (_sync)
            {
                return _types.Values.SelectMany(t => t).Distinct().ToList();
            }
        }

        private void Apply(IPAddress from, DnsRecord record)
        {
            var name = Key(record.Name);
            switch (record.Type)
            {
                case TypePtr when name.EndsWith(".in-addr.arpa", StringComparison.Ordinal):
                    if (ReverseAddress(record.Name) is { } ip && Key(record.Target) is { } host && host.EndsWith(".local", StringComparison.Ordinal))
                    {
                        _reverse[ip] = Key(record.Target, keepCase: true);
                    }
                    break;
                case TypePtr when name == ServiceTypesName:
                    if (IsServiceType(record.Target)) Set(_types, from).Add(Key(record.Target));
                    break;
                case TypePtr when IsServiceType(record.Name):
                    if (record.Target.Length >= 4 && IsServiceType(record.Target[^3..])) AddInstance(from, record.Target);
                    break;
                case TypeSrv:
                    _srv[name] = (record.Port, Key(record.Target, keepCase: true));
                    if (record.Name.Length >= 4 && IsServiceType(record.Name[^3..])) AddInstance(from, record.Name);
                    break;
                case TypeTxt:
                    _txt[name] = record.Txt;
                    break;
                case TypeA when record.Address is { } address && name.EndsWith(".local", StringComparison.Ordinal):
                    _hosts[address] = Key(record.Name, keepCase: true);
                    break;
            }
        }

        private void AddInstance(IPAddress from, string[] labels)
        {
            var key = Key(labels);
            _labels[key] = labels;
            Set(_instances, from).Add(key);
            Set(_types, from).Add(Key(labels[^3..]));
        }

        public Dictionary<IPAddress, MdnsInfo> Result()
        {
            lock (_sync)
            {
                var result = new Dictionary<IPAddress, MdnsInfo>();
                foreach (var ip in _reverse.Keys.Union(_hosts.Keys).Union(_types.Keys).Union(_instances.Keys))
                {
                    var host = _reverse.GetValueOrDefault(ip) ?? _hosts.GetValueOrDefault(ip) ?? "";
                    var services = new List<MdnsService>();
                    foreach (var key in _instances.GetValueOrDefault(ip) ?? [])
                    {
                        var labels = _labels[key];
                        var (port, target) = _srv.GetValueOrDefault(key);
                        if (host.Length == 0 && target?.EndsWith(".local", StringComparison.OrdinalIgnoreCase) == true) host = target;
                        services.Add(new MdnsService(ShortType(labels[^3..]), string.Join('.', labels[..^3]), port, _txt.GetValueOrDefault(key) ?? []));
                    }
                    // Los tipos de los que no ha llegado ningún servicio concreto.
                    foreach (var type in _types.GetValueOrDefault(ip) ?? [])
                    {
                        var shortType = type[..^".local".Length];
                        if (services.All(s => s.Type != shortType)) services.Add(new MdnsService(shortType, "", 0, new Dictionary<string, string>()));
                    }
                    result[ip] = new MdnsInfo(host, services);
                }
                return result;
            }
        }

        private static HashSet<string> Set(Dictionary<IPAddress, HashSet<string>> map, IPAddress ip)
        {
            if (!map.TryGetValue(ip, out var set)) map[ip] = set = new HashSet<string>(StringComparer.Ordinal);
            return set;
        }
    }

    /// <summary>«_http», «_tcp», «local»: un tipo de servicio.</summary>
    private static bool IsServiceType(string[] labels) =>
        labels.Length == 3 && labels[0].StartsWith('_') && labels[1].ToLowerInvariant() is "_tcp" or "_udp" &&
        labels[2].Equals("local", StringComparison.OrdinalIgnoreCase);

    private static string ShortType(string[] labels) => $"{labels[0]}.{labels[1]}".ToLowerInvariant();

    private static string Key(string[] labels, bool keepCase = false)
    {
        var text = string.Join('.', labels);
        return keepCase ? text : text.ToLowerInvariant();
    }

    /// <summary>«47», «1», «168», «192», «in-addr», «arpa» → 192.168.1.47.</summary>
    private static IPAddress? ReverseAddress(string[] labels)
    {
        if (labels.Length != 6) return null;
        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            if (!byte.TryParse(labels[3 - i], out bytes[i])) return null;
        }
        return new IPAddress(bytes);
    }

    // ---- Lectura de un mensaje DNS ----

    private static List<DnsRecord> Read(byte[] data)
    {
        var reader = new DnsReader(data);
        reader.Skip(2);
        var flags = reader.U16();
        if ((flags & 0x8000) == 0) return []; // Es una pregunta, no una respuesta.
        var questions = reader.U16();
        var count = reader.U16() + reader.U16() + reader.U16(); // Respuestas, autoridad y datos adicionales.
        for (var i = 0; i < questions; i++)
        {
            reader.Name();
            reader.Skip(4);
        }

        var records = new List<DnsRecord>();
        for (var i = 0; i < count; i++)
        {
            var name = reader.Name();
            var type = reader.U16();
            reader.Skip(2 + 4); // Clase y TTL.
            var length = reader.U16();
            var end = reader.Position + length;
            if (end > data.Length) throw new FormatException();
            switch (type)
            {
                case TypePtr:
                    records.Add(new DnsRecord(name, type) { Target = reader.Name() });
                    break;
                case TypeSrv:
                    reader.Skip(4); // Prioridad y peso.
                    var port = reader.U16();
                    records.Add(new DnsRecord(name, type) { Port = port, Target = reader.Name() });
                    break;
                case TypeA when length == 4:
                    records.Add(new DnsRecord(name, type) { Address = new IPAddress(data.AsSpan(reader.Position, 4)) });
                    break;
                case TypeTxt:
                    records.Add(new DnsRecord(name, type) { Txt = ReadTxt(data, reader.Position, end) });
                    break;
            }
            reader.Position = end;
        }
        return records;
    }

    /// <summary>Datos TXT: textos con su longitud delante, normalmente «clave=valor».</summary>
    private static Dictionary<string, string> ReadTxt(byte[] data, int position, int end)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (position < end)
        {
            int length = data[position++];
            if (position + length > end) break;
            var text = Encoding.UTF8.GetString(data, position, length);
            position += length;
            var equals = text.IndexOf('=');
            var key = equals >= 0 ? text[..equals] : text;
            if (key.Length > 0) values.TryAdd(key, equals >= 0 ? text[(equals + 1)..] : "");
        }
        return values;
    }

    private sealed class DnsReader(byte[] data)
    {
        public int Position { get; set; }

        public void Skip(int count)
        {
            if (Position + count > data.Length) throw new FormatException();
            Position += count;
        }

        public int U16()
        {
            if (Position + 2 > data.Length) throw new FormatException();
            var value = data[Position] << 8 | data[Position + 1];
            Position += 2;
            return value;
        }

        /// <summary>Un nombre, con las etiquetas comprimidas (punteros a nombres anteriores del mismo mensaje).</summary>
        public string[] Name()
        {
            var labels = new List<string>();
            var position = Position;
            var jumped = false;
            for (var guard = 0; ; guard++)
            {
                if (guard > 128 || position >= data.Length) throw new FormatException();
                int length = data[position];
                if (length == 0)
                {
                    position++;
                    break;
                }
                if ((length & 0xC0) == 0xC0)
                {
                    if (position + 1 >= data.Length) throw new FormatException();
                    if (!jumped) Position = position + 2;
                    jumped = true;
                    position = (length & 0x3F) << 8 | data[position + 1];
                    continue;
                }
                if ((length & 0xC0) != 0 || position + 1 + length > data.Length) throw new FormatException();
                labels.Add(Encoding.UTF8.GetString(data, position + 1, length));
                position += 1 + length;
            }
            if (!jumped) Position = position;
            return [.. labels];
        }
    }
}
