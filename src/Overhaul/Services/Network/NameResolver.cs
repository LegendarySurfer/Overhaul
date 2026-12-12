using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;

namespace Overhaul.Services.Network;

/// <summary>
/// El nombre de un aparato: el de NetBIOS (nombre del equipo), el de DNS (el que conoce el router) y los de mDNS: su
/// nombre .local («raspberrypi.local») y el nombre con el que se anuncia («Salón», «HP OfficeJet Pro 8020»).
/// </summary>
public sealed record DeviceName(string NetBios, string Dns, string Mdns = "", string Announced = "")
{
    /// <summary>
    /// El que se enseña: el de NetBIOS si lo hay; si no, el que anuncia (suele ser el que le puso su dueño); si no, el de
    /// DNS o el .local, sin el dominio de la red local.
    /// </summary>
    [JsonIgnore]
    public string Display =>
        NetBios.Length > 0 ? NetBios
        : Announced.Length > 0 ? Announced
        : Dns.Length > 0 ? ShortDns(Dns)
        : ShortDns(Mdns);

    private static readonly string[] LocalDomains = [".lan", ".local", ".home", ".localdomain", ".home.arpa", ".fritz.box", ".router"];

    /// <summary>
    /// Si un nombre DNS es de la red local: sin dominio, con uno de los dominios locales habituales o con alguno de los de
    /// la propia red (el que da el router o el de la empresa). Algunos routers contestan por su IP con un nombre de su
    /// fabricante en internet («csp1.zte.com.cn»), que además cambia de una vez a otra y no dice nada del aparato.
    /// </summary>
    public static bool IsLocalDnsName(string name, IReadOnlyCollection<string> networkDomains) =>
        !name.Contains('.') ||
        LocalDomains.Any(domain => name.EndsWith(domain, StringComparison.OrdinalIgnoreCase)) ||
        networkDomains.Any(domain => domain.Length > 0 && name.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    private static string ShortDns(string name)
    {
        foreach (var domain in LocalDomains)
        {
            if (name.EndsWith(domain, StringComparison.OrdinalIgnoreCase)) return name[..^domain.Length];
        }
        return name;
    }
}

/// <summary>
/// Busca el nombre de los aparatos de la red, a la vez y con poco tiempo de espera:
/// - DNS inverso: el nombre que el aparato le dio al router al conectarse («esp32-cocina.lan», «Galaxy-S23»).
/// - NetBIOS (puerto UDP 137): el nombre de los PC con Windows y de muchos NAS e impresoras.
/// </summary>
internal static class NameResolver
{
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NetBiosWait = TimeSpan.FromSeconds(2.5);

    /// <param name="dnsSuffix">El dominio de la red (el que da el router): los nombres DNS de otros dominios no se usan.</param>
    public static async Task<Dictionary<IPAddress, DeviceName>> ResolveAsync(IReadOnlyList<IPAddress> addresses, string dnsSuffix,
        CancellationToken token)
    {
        var dns = ReverseDnsAsync(addresses, token);
        var netBios = NetBiosAsync(addresses, token);
        var dnsNames = await dns;
        var netBiosNames = await netBios;

        var domains = new[] { dnsSuffix, DomainOfThisComputer() };
        foreach (var (address, name) in dnsNames.Where(n => !DeviceName.IsLocalDnsName(n.Value, domains)).ToList())
        {
            Log.Debug($"Nombre DNS de {address} descartado por no ser de la red local: {name}.");
            dnsNames.Remove(address);
        }
        return addresses.ToDictionary(a => a, a => new DeviceName(netBiosNames.GetValueOrDefault(a, ""), dnsNames.GetValueOrDefault(a, "")));
    }

    /// <summary>El dominio del equipo, si está en uno (el de la empresa): sus aparatos se llaman «pc12.empresa.com».</summary>
    private static string DomainOfThisComputer()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().DomainName.Trim().TrimEnd('.');
        }
        catch (NetworkInformationException)
        {
            return "";
        }
    }

    // ---- DNS inverso ----

    /// <summary>
    /// Windows no deja cancelar una búsqueda inversa a medias, y con los aparatos sin nombre tarda varios segundos en
    /// rendirse. Así que se lanzan todas a la vez, cada una en su propio hilo (para no bloquear los del programa), y se
    /// recoge lo que haya llegado en el tiempo límite; las que sigan buscando terminan solas en segundo plano.
    /// </summary>
    private static async Task<Dictionary<IPAddress, string>> ReverseDnsAsync(IReadOnlyList<IPAddress> addresses, CancellationToken token)
    {
        var lookups = addresses.ToDictionary(a => a, LookUpOnOwnThread);
        await Task.WhenAny(Task.WhenAll(lookups.Values), Task.Delay(DnsTimeout, token));
        token.ThrowIfCancellationRequested();

        return lookups
            .Where(l => l.Value.IsCompletedSuccessfully && l.Value.Result is not null)
            .ToDictionary(l => l.Key, l => l.Value.Result!);
    }

    private static Task<string?> LookUpOnOwnThread(IPAddress address)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var name = Dns.GetHostEntry(address).HostName.TrimEnd('.');
                result.TrySetResult(name.Length > 0 && !IPAddress.TryParse(name, out _) ? name : null);
            }
            catch (Exception)
            {
                result.TrySetResult(null); // Sin nombre en el DNS.
            }
        })
        {
            IsBackground = true,
            Name = "Overhaul: nombre de " + address,
        };
        thread.Start();
        return result.Task;
    }

    // ---- NetBIOS ----

    /// <summary>Pide a todos a la vez su tabla de nombres NetBIOS («node status») y espera las respuestas un momento.</summary>
    private static async Task<ConcurrentDictionary<IPAddress, string>> NetBiosAsync(IReadOnlyList<IPAddress> addresses, CancellationToken token)
    {
        var names = new ConcurrentDictionary<IPAddress, string>();
        using var udp = new UdpClient(0);
        // Windows avisa en la siguiente lectura de cada aparato que no tiene el puerto abierto: se desactiva ese aviso.
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        udp.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);

        var request = NodeStatusRequest();
        foreach (var address in addresses)
        {
            try
            {
                await udp.SendAsync(request, new IPEndPoint(address, 137), token);
            }
            catch (SocketException)
            {
                // No se puede enviar a esa dirección: se sigue con las demás.
            }
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(NetBiosWait);
        while (true)
        {
            try
            {
                var response = await udp.ReceiveAsync(wait.Token);
                if (ParseComputerName(response.Buffer) is { } name) names[response.RemoteEndPoint.Address] = name;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                break; // Se acabó el tiempo de espera.
            }
            catch (SocketException)
            {
                // Una respuesta rota: se ignora.
            }
        }
        return names;
    }

    /// <summary>
    /// Petición NBSTAT para el nombre comodín «*»: cabecera de 12 bytes, el nombre codificado (cada medio byte + 'A',
    /// 32 letras), tipo 0x21 (estado del nodo) y clase 0x01 (Internet).
    /// </summary>
    private static byte[] NodeStatusRequest()
    {
        var packet = new List<byte> { 0x4F, 0x48, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x20 };
        var name = new byte[16];
        name[0] = (byte)'*';
        foreach (var b in name)
        {
            packet.Add((byte)('A' + (b >> 4)));
            packet.Add((byte)('A' + (b & 0x0F)));
        }
        packet.AddRange([0x00, 0x00, 0x21, 0x00, 0x01]);
        return [.. packet];
    }

    /// <summary>
    /// De la respuesta, el primer nombre único de tipo «equipo» (sufijo 0x00, sin la marca de grupo).
    /// Cada nombre ocupa 18 bytes: 15 letras, el sufijo y 2 bytes de marcas.
    /// </summary>
    private static string? ParseComputerName(byte[] data)
    {
        if (data.Length < 57) return null;
        var offset = 12;
        if ((data[offset] & 0xC0) == 0xC0)
        {
            offset += 2; // Nombre comprimido.
        }
        else
        {
            while (offset < data.Length && data[offset] != 0) offset += data[offset] + 1;
            offset++;
        }
        offset += 2 + 2 + 4 + 2; // Tipo, clase, TTL y longitud de los datos.
        if (offset >= data.Length) return null;

        int count = data[offset++];
        for (var i = 0; i < count && offset + 18 <= data.Length; i++, offset += 18)
        {
            var name = Encoding.Latin1.GetString(data, offset, 15).TrimEnd(' ', '\0');
            var suffix = data[offset + 15];
            var isGroup = (data[offset + 16] & 0x80) != 0;
            if (suffix == 0x00 && !isGroup && name.Length > 0) return name;
        }
        return null;
    }
}
