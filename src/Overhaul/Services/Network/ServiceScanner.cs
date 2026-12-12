using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Network;

/// <summary>Un servicio de un aparato: una web, MQTT, escritorio remoto, una cámara…</summary>
public sealed record DeviceService(string Label, string Description, string Url)
{
    /// <summary>De dónde sale: «Puerto TCP 80», «Se anuncia en la red (mDNS) como «Salón»».</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>El título de su página web, si tiene.</summary>
    public string Title { get; init; } = "";

    [JsonIgnore]
    public bool IsWeb => Url.Length > 0;

    [JsonIgnore]
    public string Tooltip
    {
        get
        {
            var lines = new List<string> { Description };
            if (Title.Length > 0) lines.Add($"Página: «{Title}»");
            lines.AddRange(Sources);
            if (IsWeb) lines.Add($"Pulsa para abrirla en el navegador: {Url}");
            return string.Join("\n", lines);
        }
    }
}

/// <summary>
/// Qué servicios tiene cada aparato: se prueban unos cuantos puertos conocidos de todos a la vez (como Advanced IP
/// Scanner) y se añade lo que el aparato anuncia por mDNS. De las webs se lee el título, que suele decir qué es
/// («WLED», «Tasmota», el modelo del router…).
/// </summary>
internal static partial class ServiceScanner
{
    private sealed record KnownPort(int Number, string Label, string Description, string Scheme = "", string Path = "/");

    /// <summary>Los puertos que se prueban. Los que tienen esquema son webs, en el orden en que se prefieren.</summary>
    private static readonly KnownPort[] Ports =
    [
        new(80, "Web", "Página web del aparato: la configuración de un router, una cámara, una impresora o una placa con WLED o Tasmota.", "http"),
        new(443, "Web", "Página web segura (https) del aparato.", "https"),
        new(8080, "Web :8080", "Página web en el puerto 8080 (NAS de QNAP, cámaras, servidores…).", "http"),
        new(8443, "Web :8443", "Página web segura en el puerto 8443.", "https"),
        new(5000, "Web :5000", "Página web en el puerto 5000 (NAS de Synology…).", "http"),
        new(5001, "Web :5001", "Página web segura en el puerto 5001 (NAS de Synology…).", "https"),
        new(8123, "Home Assistant", "Home Assistant, el centro de la domótica de casa.", "http"),
        new(1880, "Node-RED", "Node-RED: automatizaciones con bloques, muy usado con MQTT y Home Assistant.", "http"),
        new(32400, "Plex", "Servidor multimedia Plex.", "http", "/web"),
        new(1883, "MQTT", "Servidor MQTT (broker): por aquí se comunican los sensores y las placas con la domótica."),
        new(8883, "MQTT seguro", "Servidor MQTT con cifrado."),
        new(6053, "ESPHome", "Placa con ESPHome: Home Assistant se conecta a ella por este puerto."),
        new(22, "SSH", "Consola remota segura (Linux, Raspberry Pi, NAS, routers…)."),
        new(23, "Telnet", "Consola remota sin cifrar: la usan aparatos antiguos y algunos routers."),
        new(21, "FTP", "Servidor de archivos FTP."),
        new(445, "Carpetas compartidas", "Comparte carpetas o impresoras en la red (Windows, NAS, Samba)."),
        new(3389, "Escritorio remoto", "Escritorio remoto de Windows: este PC se puede controlar desde otro."),
        new(5900, "VNC", "Control remoto de la pantalla con VNC (Raspberry Pi, Mac, Linux…)."),
        new(554, "Cámara", "Vídeo en directo (RTSP): casi siempre es una cámara IP o un grabador de cámaras."),
        new(502, "Modbus", "Modbus TCP: autómatas, variadores, inversores y contadores industriales."),
        new(9100, "Impresora", "Impresora de red."),
        new(631, "Impresora", "Impresora de red (IPP)."),
        new(8009, "Chromecast", "Google Cast: un Chromecast, un altavoz o una tele con Chromecast integrado."),
        new(62078, "iPhone o iPad", "Servicio de sincronización de Apple: es un iPhone o un iPad."),
    ];

    /// <summary>Los servicios que se anuncian por mDNS y no son webs: tipo → etiqueta y descripción.</summary>
    private static readonly Dictionary<string, (string Label, string Description)> MdnsTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["_googlecast._tcp"] = ("Chromecast", "Google Cast: un Chromecast, un altavoz o una tele con Chromecast integrado."),
        ["_airplay._tcp"] = ("AirPlay", "Se le puede enviar vídeo o música desde un iPhone, un iPad o un Mac (AirPlay)."),
        ["_raop._tcp"] = ("AirPlay", "Se le puede enviar música desde un iPhone, un iPad o un Mac (AirPlay)."),
        ["_companion-link._tcp"] = ("Apple", "Aparato de Apple: un iPhone, un iPad, un Mac o un Apple TV."),
        ["_hap._tcp"] = ("HomeKit", "Accesorio de domótica compatible con Apple Casa (HomeKit)."),
        ["_matter._tcp"] = ("Matter", "Aparato de domótica compatible con Matter."),
        ["_matterc._udp"] = ("Matter", "Aparato de domótica compatible con Matter, esperando a que lo configuren."),
        ["_esphomelib._tcp"] = ("ESPHome", "Placa con ESPHome: Home Assistant se conecta a ella."),
        ["_arduino._tcp"] = ("Arduino OTA", "Placa que se puede programar por Wi-Fi desde Arduino IDE."),
        ["_mqtt._tcp"] = ("MQTT", "Servidor MQTT (broker): por aquí se comunican los sensores y las placas con la domótica."),
        ["_ipp._tcp"] = ("Impresora", "Impresora de red."),
        ["_ipps._tcp"] = ("Impresora", "Impresora de red."),
        ["_printer._tcp"] = ("Impresora", "Impresora de red."),
        ["_pdl-datastream._tcp"] = ("Impresora", "Impresora de red."),
        ["_uscan._tcp"] = ("Escáner", "Escáner de documentos en red."),
        ["_scanner._tcp"] = ("Escáner", "Escáner de documentos en red."),
        ["_smb._tcp"] = ("Carpetas compartidas", "Comparte carpetas en la red (Windows, NAS, Samba)."),
        ["_afpovertcp._tcp"] = ("Carpetas compartidas", "Comparte carpetas en la red (Mac, NAS)."),
        ["_ssh._tcp"] = ("SSH", "Consola remota segura (Linux, Raspberry Pi, NAS, routers…)."),
        ["_sftp-ssh._tcp"] = ("SSH", "Consola remota segura (Linux, Raspberry Pi, NAS, routers…)."),
        ["_rfb._tcp"] = ("VNC", "Control remoto de la pantalla (VNC o Compartir pantalla del Mac)."),
        ["_spotify-connect._tcp"] = ("Spotify", "Se puede poner música en él desde Spotify (Spotify Connect)."),
        ["_sonos._tcp"] = ("Sonos", "Altavoz Sonos."),
        ["_hue._tcp"] = ("Philips Hue", "Puente de las luces Philips Hue."),
        ["_shelly._tcp"] = ("Shelly", "Relé o enchufe inteligente Shelly."),
        ["_wled._tcp"] = ("WLED", "Tira de LED con WLED."),
    };

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan TitleTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Para leer las páginas de los aparatos de casa: sin proxy y aceptando sus certificados, que casi siempre son
    /// caseros (solo se lee el título, no se envía nada).
    /// </summary>
    private static readonly HttpClient Lan = CreateLanClient();

    private static HttpClient CreateLanClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            UseProxy = false,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Mozilla", "5.0"));
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Overhaul", AppInfo.Version));
        return client;
    }

    // ---- Puertos ----

    /// <summary>Prueba los puertos conocidos de todos los aparatos a la vez. Devuelve los abiertos de cada uno.</summary>
    public static async Task<Dictionary<IPAddress, HashSet<int>>> ScanPortsAsync(IReadOnlyList<IPAddress> addresses, CancellationToken token)
    {
        var open = new ConcurrentDictionary<IPAddress, ConcurrentBag<int>>();
        using var gate = new SemaphoreSlim(256);
        var probes = addresses.SelectMany(address => Ports.Select(port => (Address: address, Port: port.Number))).Select(async probe =>
        {
            await gate.WaitAsync(token);
            try
            {
                if (await IsOpenAsync(probe.Address, probe.Port, token)) open.GetOrAdd(probe.Address, _ => []).Add(probe.Port);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(probes);
        return open.ToDictionary(p => p.Key, p => p.Value.ToHashSet());
    }

    private static async Task<bool> IsOpenAsync(IPAddress address, int port, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await socket.ConnectAsync(address, port, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false; // No contesta: un cortafuegos que descarta la conexión.
        }
        catch (SocketException)
        {
            return false; // Cerrado.
        }
    }

    // ---- Servicios de un aparato ----

    /// <summary>Junta los puertos abiertos y lo que anuncia por mDNS, uno por etiqueta (la web del 80 y la del 443 son la misma).</summary>
    public static IReadOnlyList<DeviceService> Build(IPAddress address, IReadOnlyCollection<int> openPorts, MdnsInfo? mdns)
    {
        var found = new List<(string Label, string Description, string Url, string Source)>();
        foreach (var port in Ports.Where(p => openPorts.Contains(p.Number)))
        {
            var url = port.Scheme.Length > 0 ? Url(port.Scheme, address, port.Number, port.Path) : "";
            found.Add((port.Label, port.Description, url, $"Puerto TCP {port.Number}"));
        }
        foreach (var service in mdns?.Services ?? [])
        {
            if (Describe(service, address) is { } item) found.Add(item);
        }

        return found
            .GroupBy(f => f.Label)
            .Select(g => new DeviceService(g.Key, g.First().Description, g.Select(f => f.Url).FirstOrDefault(u => u.Length > 0) ?? "")
            {
                Sources = g.Select(f => f.Source).Distinct().ToList(),
            })
            .ToList();
    }

    private static (string Label, string Description, string Url, string Source)? Describe(MdnsService service, IPAddress address)
    {
        var source = service.Instance.Length > 0
            ? $"Se anuncia en la red (mDNS) como «{service.Instance}»"
            : $"Se anuncia en la red (mDNS) como {service.Type}";

        if (service.Type is "_http._tcp" or "_https._tcp" or "_home-assistant._tcp")
        {
            var scheme = service.Type == "_https._tcp" ? "https" : "http";
            var number = service.Port > 0 ? service.Port : service.Type == "_home-assistant._tcp" ? 8123 : scheme == "https" ? 443 : 80;
            var known = Ports.FirstOrDefault(p => p.Number == number && p.Scheme.Length > 0);
            var label = service.Type == "_home-assistant._tcp" ? "Home Assistant" : known?.Label ?? $"Web :{number}";
            var description = known?.Description ?? $"Página web en el puerto {number}.";
            var path = service.Txt.TryGetValue("path", out var p) && p.StartsWith('/') ? p : known?.Path ?? "/";
            return (label, description, Url(scheme, address, number, path), source);
        }
        return MdnsTypes.TryGetValue(service.Type, out var info) ? (info.Label, info.Description, "", source) : null;
    }

    private static string Url(string scheme, IPAddress address, int port, string path)
    {
        var standard = (scheme == "http" && port == 80) || (scheme == "https" && port == 443);
        return $"{scheme}://{address}{(standard ? "" : $":{port}")}{path}";
    }

    // ---- Título de las webs ----

    /// <summary>Lee el título de todas las webs a la vez (como mucho 3 segundos cada una).</summary>
    public static async Task<Dictionary<IPAddress, IReadOnlyList<DeviceService>>> AddTitlesAsync(
        Dictionary<IPAddress, IReadOnlyList<DeviceService>> services, CancellationToken token)
    {
        var urls = services.Values.SelectMany(s => s).Where(s => s.IsWeb).Select(s => s.Url).Distinct().ToList();
        var titles = new ConcurrentDictionary<string, string>();
        using var gate = new SemaphoreSlim(24);
        await Task.WhenAll(urls.Select(async url =>
        {
            await gate.WaitAsync(token);
            try
            {
                if (await TitleAsync(url, token) is { Length: > 0 } title) titles[url] = title;
            }
            finally
            {
                gate.Release();
            }
        }));

        return services.ToDictionary(
            p => p.Key,
            p => (IReadOnlyList<DeviceService>)p.Value.Select(s => titles.TryGetValue(s.Url, out var title) ? s with { Title = title } : s).ToList());
    }

    private static async Task<string> TitleAsync(string url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TitleTimeout);
        try
        {
            using var response = await Lan.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[64 * 1024];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token)) > 0) total += read;

            var html = EncodingOf(response.Content.Headers.ContentType?.CharSet).GetString(buffer, 0, total);
            var match = TitlePattern().Match(html);
            if (!match.Success) return "";
            var title = WhiteSpace().Replace(WebUtility.HtmlDecode(match.Groups[1].Value), " ").Trim();
            return title.Length > 80 ? title[..79] + "…" : title;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return ""; // No contesta a tiempo, no es una web de verdad o el certificado es muy antiguo.
        }
    }

    private static Encoding EncodingOf(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        try
        {
            return Encoding.GetEncoding(charset.Trim('"', ' '));
        }
        catch (ArgumentException)
        {
            return Encoding.Latin1; // windows-1252 y parecidos: Latin-1 acierta con las tildes.
        }
    }

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitlePattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
