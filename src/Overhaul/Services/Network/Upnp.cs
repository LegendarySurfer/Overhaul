using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace Overhaul.Services.Network;

/// <summary>
/// Lo que cuenta un aparato de sí mismo por UPnP: el nombre que le ha puesto su dueño («Tele del salón»), la marca y el
/// modelo («Samsung», «QE55Q80B») y qué tipo de aparato es (un router, una tele, un servidor multimedia…).
/// </summary>
public sealed record UpnpInfo(string FriendlyName, string Manufacturer, string Model, string DeviceType)
{
    /// <summary>«Samsung QE55Q80B», o lo que se sepa de los dos.</summary>
    [JsonIgnore]
    public string MakeAndModel
    {
        get
        {
            if (Manufacturer.Length == 0) return Model;
            if (Model.Length == 0 || Model.Contains(Manufacturer, StringComparison.OrdinalIgnoreCase)) return Model.Length > 0 ? Model : Manufacturer;
            return $"{Manufacturer} {Model}";
        }
    }

    /// <summary>Qué es, según su tipo UPnP (urn:schemas-upnp-org:device:MediaRenderer:1…).</summary>
    [JsonIgnore]
    public UpnpType Type => DeviceType switch
    {
        var t when t.Contains(":InternetGatewayDevice:", StringComparison.OrdinalIgnoreCase) => UpnpType.Router,
        var t when t.Contains(":MediaRenderer:", StringComparison.OrdinalIgnoreCase) => UpnpType.MediaRenderer,
        var t when t.Contains(":MediaServer:", StringComparison.OrdinalIgnoreCase) => UpnpType.MediaServer,
        var t when t.Contains(":Printer:", StringComparison.OrdinalIgnoreCase) => UpnpType.Printer,
        var t when t.Contains(":WLANAccessPoint", StringComparison.OrdinalIgnoreCase) => UpnpType.AccessPoint,
        _ => UpnpType.Other,
    };

    /// <summary>El tipo, en cristiano: «router», «reproductor multimedia»… (vacío si no es uno conocido).</summary>
    [JsonIgnore]
    public string Kind => Type switch
    {
        UpnpType.Router => "router",
        UpnpType.MediaRenderer => "reproductor multimedia (DLNA)",
        UpnpType.MediaServer => "servidor multimedia (DLNA)",
        UpnpType.Printer => "impresora",
        UpnpType.AccessPoint => "punto de acceso Wi-Fi",
        _ => "",
    };
}

/// <summary>Los tipos de aparato UPnP que Overhaul reconoce.</summary>
public enum UpnpType { Other, Router, MediaRenderer, MediaServer, Printer, AccessPoint }

/// <summary>
/// Pregunta por UPnP (SSDP) quién hay en la red: la pregunta va a todos a la vez (239.255.255.250, puerto 1900) y cada
/// aparato contesta con la dirección de su ficha, un XML con su nombre, marca y modelo. Lo hacen las teles, las consolas,
/// los altavoces, los NAS, las impresoras y casi todos los routers. Solo se leen fichas de la propia red.
/// </summary>
internal static class Upnp
{
    private static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.255.250"), 1900);
    private static readonly TimeSpan Listen = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan DescriptionTimeout = TimeSpan.FromSeconds(3);
    private const int MaxDescription = 128 * 1024;

    /// <summary>Pregunta y lee las fichas. Nunca falla: sin respuesta (o sin red), devuelve vacío.</summary>
    public static async Task<Dictionary<IPAddress, UpnpInfo>> DiscoverAsync(IPAddress localAddress, IReadOnlyCollection<IPAddress> addresses,
        CancellationToken token)
    {
        try
        {
            var locations = await SearchAsync(localAddress, addresses.ToHashSet(), token);
            var result = new Dictionary<IPAddress, UpnpInfo>();
            using var gate = new SemaphoreSlim(16);
            var reads = locations.Select(async pair =>
            {
                await gate.WaitAsync(token);
                try
                {
                    // Varias fichas por aparato (una por servicio): vale la primera que diga algo.
                    foreach (var url in pair.Value.Take(3))
                    {
                        if (await ReadAsync(url, token) is not { } info) continue;
                        lock (result) result[pair.Key] = info;
                        break;
                    }
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(reads);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning($"No se ha podido preguntar a los aparatos por UPnP: {ex.Message}");
            return [];
        }
    }

    /// <summary>Envía la pregunta dos veces (por si se pierde una) y junta las fichas que anuncia cada aparato.</summary>
    private static async Task<Dictionary<IPAddress, List<Uri>>> SearchAsync(IPAddress localAddress, HashSet<IPAddress> addresses, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(localAddress, 0));
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, localAddress.GetAddressBytes());
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);

        var found = new Dictionary<IPAddress, List<Uri>>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receiving = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var reply = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stop.Token);
                    if (reply.RemoteEndPoint is not IPEndPoint from || !addresses.Contains(from.Address)) continue;
                    if (Location(Encoding.UTF8.GetString(buffer, 0, reply.ReceivedBytes), from.Address) is not { } location) continue;
                    lock (found)
                    {
                        if (!found.TryGetValue(from.Address, out var list)) found[from.Address] = list = [];
                        if (!list.Contains(location)) list.Add(location);
                    }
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
        }, CancellationToken.None);

        try
        {
            var search = Encoding.ASCII.GetBytes(
                "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: ssdp:all\r\n\r\n");
            await socket.SendToAsync(search, SocketFlags.None, Group, token);
            await Task.Delay(300, token);
            await socket.SendToAsync(search, SocketFlags.None, Group, token);
            await Task.Delay(Listen, token);
        }
        finally
        {
            stop.Cancel();
            await receiving;
        }
        return found;
    }

    /// <summary>La ficha que anuncia la respuesta, solo si está en el propio aparato que contesta (nunca en otro sitio).</summary>
    private static Uri? Location(string reply, IPAddress from)
    {
        foreach (var line in reply.Split("\r\n"))
        {
            if (!line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase)) continue;
            return Uri.TryCreate(line[9..].Trim(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttp &&
                   IPAddress.TryParse(url.Host, out var host) && host.Equals(from)
                ? url
                : null;
        }
        return null;
    }

    private static async Task<UpnpInfo?> ReadAsync(Uri url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DescriptionTimeout);
        try
        {
            using var response = await ServiceScanner.Lan.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while (buffer.Length < MaxDescription && (read = await stream.ReadAsync(chunk, timeout.Token)) > 0) buffer.Write(chunk, 0, read);
            buffer.Position = 0;
            return Parse(buffer);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return null; // No contesta a tiempo o la ficha no es un XML válido.
        }
    }

    /// <summary>Del primer «device» de la ficha. Sin DTD ni referencias externas: es un archivo de otro aparato.</summary>
    internal static UpnpInfo? Parse(Stream xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true };
        using var reader = XmlReader.Create(xml, settings);
        var device = XDocument.Load(reader).Descendants().FirstOrDefault(e => e.Name.LocalName == "device");
        if (device is null) return null;

        string Field(string name) => Clean(device.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value);
        // El número de modelo, si no repite el nombre ni es una versión («7.2-72806», «AllShare1.0»), que no dicen qué aparato es.
        var model = Field("modelName");
        var number = Field("modelNumber");
        if (number.Length > 0 && !number.Contains('.'))
        {
            model = model.Length == 0 || number.Contains(model, StringComparison.OrdinalIgnoreCase) ? number
                : model.Contains(number, StringComparison.OrdinalIgnoreCase) ? model
                : $"{model} {number}";
        }
        else if (model.Length == 0)
        {
            model = number;
        }
        var info = new UpnpInfo(Field("friendlyName"), Vendors.ShortName(Field("manufacturer")), model, Field("deviceType"));
        return info.FriendlyName.Length > 0 || info.MakeAndModel.Length > 0 ? info : null;
    }

    private static string Clean(string? text)
    {
        var value = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return value.Length > 80 ? value[..79] + "…" : value;
    }
}
