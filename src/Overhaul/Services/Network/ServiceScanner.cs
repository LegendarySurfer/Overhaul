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

    /// <summary>Por qué conviene revisarlo (sin contraseña, sin cifrar…), o vacío si no hay nada que decir.</summary>
    public string Warning { get; init; } = "";

    [JsonIgnore]
    public bool IsWeb => Url.Length > 0;

    [JsonIgnore]
    public bool HasWarning => Warning.Length > 0;

    [JsonIgnore]
    public string Tooltip
    {
        get
        {
            var lines = new List<string>();
            if (HasWarning) lines.Add($"Conviene revisarlo: {Warning}");
            lines.Add(Description);
            if (Title.Length > 0) lines.Add($"Página: «{Title}»");
            lines.AddRange(Sources);
            if (IsWeb) lines.Add($"Pulsa para abrirla en el navegador: {Url}");
            return string.Join("\n", lines);
        }
    }
}

/// <summary>
/// Qué servicios tiene cada aparato: se prueban unos cuantos puertos conocidos de todos a la vez (como Advanced IP
/// Scanner) y se añade lo que el aparato anuncia por mDNS y UPnP. De las webs se lee el título, que suele decir qué es
/// («WLED», «Tasmota», «Pi-hole», el modelo del router…). Los servicios que a menudo se quedan sin contraseña (MQTT,
/// Node-RED, VNC, Redis, FTP) se prueban sin dar ninguna: solo se mira si dejan pasar; no se lee ni se cambia nada.
/// </summary>
internal static partial class ServiceScanner
{
    private sealed record KnownPort(int Number, string Label, string Description, string Scheme = "", string Path = "/", string Warning = "");

    private const string TelnetWarning =
        "Telnet no cifra nada (ni la contraseña) y muchos aparatos lo traen con la contraseña de fábrica. Si no lo usas, desactívalo.";
    private const string FtpWarning =
        "FTP no cifra nada: el usuario, la contraseña y los archivos viajan a la vista por la red. Si puedes, usa SFTP o carpetas compartidas.";
    private const string DockerWarning =
        "Cualquiera conectado a tu red puede manejar Docker en ese equipo y, con ello, el equipo entero. Desactiva el acceso sin " +
        "cifrar (puerto 2375) o protégelo con TLS (puerto 2376).";

    /// <summary>Los puertos que se prueban. Los que tienen esquema son webs, en el orden en que se prefieren.</summary>
    private static readonly KnownPort[] Ports =
    [
        new(80, "Web", "Página web del aparato: la configuración de un router, una cámara, una impresora o una placa con WLED o Tasmota.", "http"),
        new(443, "Web", "Página web segura (https) del aparato.", "https"),
        new(8080, "Web :8080", "Página web en el puerto 8080 (NAS de QNAP, cámaras, servidores…).", "http"),
        new(8443, "Web :8443", "Página web segura en el puerto 8443 (UniFi, servidores…).", "https"),
        new(5000, "Web :5000", "Página web en el puerto 5000 (NAS de Synology, OctoPrint, Frigate…).", "http"),
        new(5001, "Web :5001", "Página web segura en el puerto 5001 (NAS de Synology…).", "https"),
        new(8081, "Web :8081", "Página web en el puerto 8081.", "http"),
        new(8888, "Web :8888", "Página web en el puerto 8888.", "http"),
        new(3000, "Web :3000", "Página web en el puerto 3000 (Grafana, AdGuard Home al configurarlo, Gitea…).", "http"),
        new(9000, "Web :9000", "Página web en el puerto 9000 (Portainer, MinIO…).", "http"),
        new(9090, "Web :9090", "Página web en el puerto 9090 (Cockpit, Prometheus…).", "http"),
        new(8123, "Home Assistant", "Home Assistant, el centro de la domótica de casa.", "http"),
        new(1880, "Node-RED", "Node-RED: automatizaciones con bloques, muy usado con MQTT y Home Assistant.", "http"),
        new(6052, "ESPHome", "Panel de ESPHome: desde aquí se programan las placas.", "http"),
        new(32400, "Plex", "Servidor multimedia Plex.", "http", "/web"),
        new(8096, "Jellyfin", "Servidor multimedia Jellyfin (o Emby).", "http"),
        new(8006, "Proxmox", "Proxmox: el panel de las máquinas virtuales.", "https"),
        new(9443, "Portainer", "Portainer: el panel para manejar los contenedores Docker.", "https"),
        new(8971, "Frigate", "Frigate: grabador de cámaras con detección de personas y coches.", "https"),
        new(8086, "InfluxDB", "Base de datos InfluxDB (sensores, Home Assistant, Grafana).", "http"),
        new(8384, "Syncthing", "Syncthing: sincroniza carpetas entre equipos.", "http"),
        new(9091, "Transmission", "Descargas con Transmission.", "http"),
        new(10000, "Webmin", "Webmin: el panel de un servidor Linux.", "https"),
        new(18083, "EMQX", "Panel del servidor MQTT EMQX.", "http"),
        new(15672, "RabbitMQ", "Panel del servidor de mensajes RabbitMQ.", "http"),
        new(1883, "MQTT", "Servidor MQTT (broker): por aquí se comunican los sensores y las placas con la domótica."),
        new(8883, "MQTT seguro", "Servidor MQTT con cifrado."),
        new(6053, "ESPHome", "Placa con ESPHome: Home Assistant se conecta a ella por este puerto."),
        new(6668, "Tuya", "Enchufe, bombilla o aparato de Tuya o Smart Life: se puede controlar sin pasar por internet."),
        new(22, "SSH", "Consola remota segura (Linux, Raspberry Pi, NAS, routers…)."),
        new(23, "Telnet", "Consola remota sin cifrar: la usan aparatos antiguos y algunos routers.", Warning: TelnetWarning),
        new(21, "FTP", "Servidor de archivos FTP.", Warning: FtpWarning),
        new(53, "DNS", "Servidor DNS: traduce los nombres de las webs (el router, Pi-hole, AdGuard Home…)."),
        new(445, "Carpetas compartidas", "Comparte carpetas o impresoras en la red (Windows, NAS, Samba)."),
        new(548, "Carpetas compartidas", "Comparte carpetas en la red (Mac, NAS)."),
        new(2049, "NFS", "Carpetas compartidas por NFS (NAS, Linux)."),
        new(3389, "Escritorio remoto", "Escritorio remoto de Windows: este PC se puede controlar desde otro."),
        new(5985, "WinRM", "Administración remota de Windows (PowerShell remoto)."),
        new(5900, "VNC", "Control remoto de la pantalla con VNC (Raspberry Pi, Mac, Linux…)."),
        new(2375, "Docker", "API de Docker sin cifrar.", Warning: DockerWarning),
        new(3306, "MySQL", "Base de datos MySQL o MariaDB."),
        new(5432, "PostgreSQL", "Base de datos PostgreSQL."),
        new(6379, "Redis", "Base de datos Redis."),
        new(27017, "MongoDB", "Base de datos MongoDB."),
        new(554, "Cámara", "Vídeo en directo (RTSP): casi siempre es una cámara IP o un grabador de cámaras."),
        new(502, "Modbus", "Modbus TCP: autómatas, variadores, inversores y contadores industriales."),
        new(4840, "OPC UA", "Servidor OPC UA: autómatas y sistemas industriales."),
        new(102, "Siemens S7", "Autómata Siemens (protocolo S7)."),
        new(44818, "EtherNet/IP", "Autómatas de Allen-Bradley (Rockwell) y otros equipos industriales (EtherNet/IP)."),
        new(8291, "MikroTik", "Router MikroTik: se configura con Winbox por este puerto."),
        new(9100, "Impresora", "Impresora de red."),
        new(631, "Impresora", "Impresora de red (IPP)."),
        new(8009, "Chromecast", "Google Cast: un Chromecast, un altavoz o una tele con Chromecast integrado."),
        new(62078, "iPhone o iPad", "Servicio de sincronización de Apple: es un iPhone o un iPad."),
    ];

    /// <summary>Otros puertos habituales: solo para la búsqueda completa de la ficha de un aparato.</summary>
    private static readonly Dictionary<int, (string Label, string Description)> OtherPorts = new()
    {
        [25] = ("Correo (SMTP)", "Servidor de correo saliente."),
        [110] = ("Correo (POP3)", "Servidor de correo entrante, sin cifrar."),
        [135] = ("Windows (RPC)", "Servicios internos de Windows."),
        [139] = ("Carpetas compartidas", "Carpetas compartidas al estilo antiguo (NetBIOS)."),
        [143] = ("Correo (IMAP)", "Servidor de correo entrante, sin cifrar."),
        [389] = ("LDAP", "Directorio de usuarios (Active Directory, LDAP)."),
        [465] = ("Correo (SMTPS)", "Servidor de correo saliente, cifrado."),
        [515] = ("Impresora", "Impresora de red (LPD)."),
        [623] = ("Intel AMT o IPMI", "Gestión remota del equipo por hardware (Intel AMT o IPMI): funciona aunque esté apagado."),
        [587] = ("Correo (SMTP)", "Servidor de correo saliente."),
        [636] = ("LDAP seguro", "Directorio de usuarios, cifrado."),
        [873] = ("rsync", "Copias de archivos con rsync (NAS, Linux)."),
        [993] = ("Correo (IMAPS)", "Servidor de correo entrante, cifrado."),
        [995] = ("Correo (POP3S)", "Servidor de correo entrante, cifrado."),
        [1400] = ("Sonos", "Altavoz Sonos."),
        [1433] = ("SQL Server", "Base de datos SQL Server."),
        [1723] = ("VPN (PPTP)", "VPN antigua (PPTP), poco segura."),
        [2376] = ("Docker (TLS)", "API de Docker con cifrado."),
        [3128] = ("Proxy", "Proxy web (Squid…)."),
        [5060] = ("Telefonía (SIP)", "Teléfono IP o centralita."),
        [5357] = ("Windows (WSD)", "Windows se anuncia en la red (impresoras y equipos)."),
        [5986] = ("WinRM seguro", "Administración remota de Windows, cifrada."),
        [7000] = ("AirPlay", "AirPlay de Apple."),
        [7547] = ("Gestión del operador", "El operador gestiona el router a distancia (TR-069)."),
        [8000] = ("Web :8000", "Página web en el puerto 8000."),
        [8008] = ("Chromecast", "Google Cast."),
        [8088] = ("Web :8088", "Página web en el puerto 8088."),
        [8200] = ("DLNA", "Servidor multimedia (MiniDLNA)."),
        [9200] = ("Elasticsearch", "Base de datos Elasticsearch."),
        [16992] = ("Intel AMT", "Página de la gestión remota por hardware de Intel (AMT)."),
        [16993] = ("Intel AMT", "Página segura de la gestión remota por hardware de Intel (AMT)."),
        [49152] = ("UPnP", "Servicio UPnP del aparato."),
    };

    /// <summary>Los servicios que se anuncian por mDNS y no son webs: tipo → etiqueta y descripción.</summary>
    private static readonly Dictionary<string, (string Label, string Description)> MdnsTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["_googlecast._tcp"] = ("Chromecast", "Google Cast: un Chromecast, un altavoz o una tele con Chromecast integrado."),
        ["_airplay._tcp"] = ("AirPlay", "Se le puede enviar vídeo o música desde un iPhone, un iPad o un Mac (AirPlay)."),
        ["_raop._tcp"] = ("AirPlay", "Se le puede enviar música desde un iPhone, un iPad o un Mac (AirPlay)."),
        ["_companion-link._tcp"] = ("Apple", "Aparato de Apple: un iPhone, un iPad, un Mac o un Apple TV."),
        ["_touch-able._tcp"] = ("Apple TV", "Apple TV: se puede manejar desde el iPhone."),
        ["_adisk._tcp"] = ("Time Machine", "Disco para las copias de seguridad de los Mac (Time Machine)."),
        ["_hap._tcp"] = ("HomeKit", "Accesorio de domótica compatible con Apple Casa (HomeKit)."),
        ["_matter._tcp"] = ("Matter", "Aparato de domótica compatible con Matter."),
        ["_matterc._udp"] = ("Matter", "Aparato de domótica compatible con Matter, esperando a que lo configuren."),
        ["_meshcop._udp"] = ("Thread", "Router de borde Thread: conecta los aparatos Thread y Matter con la red de casa."),
        ["_esphomelib._tcp"] = ("ESPHome", "Placa con ESPHome: Home Assistant se conecta a ella."),
        ["_arduino._tcp"] = ("Arduino OTA", "Placa que se puede programar por Wi-Fi desde Arduino IDE."),
        ["_mqtt._tcp"] = ("MQTT", "Servidor MQTT (broker): por aquí se comunican los sensores y las placas con la domótica."),
        ["_octoprint._tcp"] = ("OctoPrint", "OctoPrint: controla una impresora 3D."),
        ["_ewelink._tcp"] = ("eWeLink", "Aparato de Sonoff (eWeLink) que se puede controlar sin pasar por internet."),
        ["_miio._udp"] = ("Xiaomi", "Aparato de Xiaomi (Mi Home) que se puede controlar sin pasar por internet."),
        ["_elg._tcp"] = ("Elgato", "Luz o accesorio de Elgato."),
        ["_ipp._tcp"] = ("Impresora", "Impresora de red."),
        ["_ipps._tcp"] = ("Impresora", "Impresora de red."),
        ["_printer._tcp"] = ("Impresora", "Impresora de red."),
        ["_pdl-datastream._tcp"] = ("Impresora", "Impresora de red."),
        ["_uscan._tcp"] = ("Escáner", "Escáner de documentos en red."),
        ["_scanner._tcp"] = ("Escáner", "Escáner de documentos en red."),
        ["_smb._tcp"] = ("Carpetas compartidas", "Comparte carpetas en la red (Windows, NAS, Samba)."),
        ["_afpovertcp._tcp"] = ("Carpetas compartidas", "Comparte carpetas en la red (Mac, NAS)."),
        ["_nfs._tcp"] = ("NFS", "Carpetas compartidas por NFS (NAS, Linux)."),
        ["_ssh._tcp"] = ("SSH", "Consola remota segura (Linux, Raspberry Pi, NAS, routers…)."),
        ["_sftp-ssh._tcp"] = ("SSH", "Consola remota segura (Linux, Raspberry Pi, NAS, routers…)."),
        ["_rfb._tcp"] = ("VNC", "Control remoto de la pantalla (VNC o Compartir pantalla del Mac)."),
        ["_rtsp._tcp"] = ("Cámara", "Vídeo en directo (RTSP): casi siempre es una cámara IP o un grabador de cámaras."),
        ["_axis-video._tcp"] = ("Cámara", "Cámara IP."),
        ["_spotify-connect._tcp"] = ("Spotify", "Se puede poner música en él desde Spotify (Spotify Connect)."),
        ["_sonos._tcp"] = ("Sonos", "Altavoz Sonos."),
        ["_amzn-wplay._tcp"] = ("Fire TV", "Amazon Fire TV o un aparato con Alexa."),
        ["_androidtvremote2._tcp"] = ("Android TV", "Tele o reproductor con Android TV o Google TV."),
        ["_nvstream._tcp"] = ("GeForce", "PC con GeForce Experience o NVIDIA Shield: se puede jugar en él a distancia."),
        ["_hue._tcp"] = ("Philips Hue", "Puente de las luces Philips Hue."),
        ["_shelly._tcp"] = ("Shelly", "Relé o enchufe inteligente Shelly."),
        ["_wled._tcp"] = ("WLED", "Tira de LED con WLED."),
    };

    /// <summary>
    /// Lo que se reconoce por el título de su web: se busca la palabra (entera) y la web pasa a llamarse como el programa.
    /// OpenPanel: si su página se abre sin pedir contraseña, cualquiera de la red puede cambiar su configuración.
    /// </summary>
    private static readonly (string Keyword, string Label, string Description, bool OpenPanel)[] Products =
    [
        ("Home Assistant", "Home Assistant", "Home Assistant, el centro de la domótica de casa.", false),
        ("Node-RED", "Node-RED", "Node-RED: automatizaciones con bloques, muy usado con MQTT y Home Assistant.", false),
        ("Pi-hole", "Pi-hole", "Pi-hole: bloquea la publicidad en toda la red (servidor DNS).", false),
        ("AdGuard Home", "AdGuard Home", "AdGuard Home: bloquea la publicidad en toda la red (servidor DNS).", false),
        ("Tasmota", "Tasmota", "Placa, enchufe o relé con Tasmota.", true),
        ("WLED", "WLED", "Tira de LED con WLED.", true),
        ("ESPHome", "ESPHome", "Panel de ESPHome: desde aquí se programan las placas.", true),
        ("Zigbee2MQTT", "Zigbee2MQTT", "Zigbee2MQTT: conecta los aparatos Zigbee con MQTT y Home Assistant.", true),
        ("Shelly", "Shelly", "Relé o enchufe inteligente Shelly.", true),
        ("OctoPrint", "OctoPrint", "OctoPrint: controla una impresora 3D.", false),
        ("Mainsail", "Klipper", "Impresora 3D con Klipper (panel Mainsail).", true),
        ("Fluidd", "Klipper", "Impresora 3D con Klipper (panel Fluidd).", true),
        ("Frigate", "Frigate", "Frigate: grabador de cámaras con detección de personas y coches.", false),
        ("Scrypted", "Scrypted", "Scrypted: lleva las cámaras a HomeKit, Google Home o Alexa.", false),
        ("Grafana", "Grafana", "Grafana: gráficas y paneles de datos.", false),
        ("InfluxDB", "InfluxDB", "Base de datos InfluxDB (sensores, Home Assistant, Grafana).", false),
        ("Proxmox", "Proxmox", "Proxmox: el panel de las máquinas virtuales.", false),
        ("Portainer", "Portainer", "Portainer: el panel para manejar los contenedores Docker.", false),
        ("Jellyfin", "Jellyfin", "Servidor multimedia Jellyfin.", false),
        ("Emby", "Emby", "Servidor multimedia Emby.", false),
        ("Plex", "Plex", "Servidor multimedia Plex.", false),
        ("Kodi", "Kodi", "Reproductor multimedia Kodi.", false),
        ("Volumio", "Volumio", "Reproductor de música Volumio.", false),
        ("Synology", "Synology", "NAS de Synology.", false),
        ("DiskStation", "Synology", "NAS de Synology.", false),
        ("QNAP", "QNAP", "NAS de QNAP.", false),
        ("TrueNAS", "TrueNAS", "NAS con TrueNAS.", false),
        ("Unraid", "Unraid", "Servidor con Unraid.", false),
        ("openmediavault", "OpenMediaVault", "NAS con OpenMediaVault.", false),
        ("Nextcloud", "Nextcloud", "Nube propia con Nextcloud.", false),
        ("Immich", "Immich", "Fotos y vídeos con Immich.", false),
        ("Paperless", "Paperless", "Documentos escaneados con Paperless.", false),
        ("Vaultwarden", "Vaultwarden", "Gestor de contraseñas Vaultwarden.", false),
        ("Uptime Kuma", "Uptime Kuma", "Uptime Kuma: vigila si los servicios siguen funcionando.", false),
        ("Syncthing", "Syncthing", "Syncthing: sincroniza carpetas entre equipos.", true),
        ("Transmission", "Transmission", "Descargas con Transmission.", false),
        ("qBittorrent", "qBittorrent", "Descargas con qBittorrent.", false),
        ("Domoticz", "Domoticz", "Domótica con Domoticz.", false),
        ("openHAB", "openHAB", "Domótica con openHAB.", false),
        ("ioBroker", "ioBroker", "Domótica con ioBroker.", false),
        ("Hubitat", "Hubitat", "Centro de domótica Hubitat.", false),
        ("Phoscon", "deCONZ", "Pasarela Zigbee deCONZ (Phoscon).", false),
        ("UniFi", "UniFi", "Panel de UniFi (Wi-Fi y redes de Ubiquiti).", false),
        ("OpenWrt", "OpenWrt", "Router con OpenWrt.", false),
        ("LuCI", "OpenWrt", "Router con OpenWrt.", false),
        ("FRITZ!Box", "FRITZ!Box", "Router FRITZ!Box.", false),
        ("RouterOS", "MikroTik", "Router MikroTik (RouterOS).", false),
        ("MikroTik", "MikroTik", "Router MikroTik (RouterOS).", false),
        ("pfSense", "pfSense", "Cortafuegos pfSense.", false),
        ("OPNsense", "OPNsense", "Cortafuegos OPNsense.", false),
        ("Cockpit", "Cockpit", "Cockpit: el panel de un servidor Linux.", false),
        ("Webmin", "Webmin", "Webmin: el panel de un servidor Linux.", false),
    ];

    /// <summary>Páginas que trae el servidor web de serie: el título habla del servidor, no del aparato.</summary>
    private static readonly string[] DefaultPages =
        ["IIS Windows", "Welcome to nginx", "Apache2", "Apache HTTP Server", "Test Page", "Default Web Site", "It works", "Index of /"];

    private const string OpenPanelWarning =
        "Su página se abre sin pedir contraseña: cualquiera conectado a tu red (también una visita con tu Wi-Fi) puede cambiar " +
        "su configuración. Ponle una contraseña en sus ajustes.";

    /// <summary>Títulos que no dicen nada del aparato: no sirven como nombre.</summary>
    private static readonly string[] EmptyTitles =
    [
        "index", "home", "inicio", "login", "log in", "sign in", "iniciar sesión", "welcome", "bienvenido", "document", "untitled",
        "web server", "http server", "webserver", "web", "router", "default page", "it works", "redirect", "redirecting", "loading",
        "please wait", "web configuration", "web configurator", "configuration", "management", "admin", "administration", "panel",
        "nginx", "apache", "iis", "lighttpd", "error", "not found", "forbidden", "unauthorized", "access denied", "bad request",
    ];

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan TitleTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Para leer las páginas y las fichas UPnP de los aparatos de casa: sin proxy y aceptando sus certificados, que casi
    /// siempre son caseros (solo se lee, no se envía nada). Las redirecciones no se siguen solas (TitleAsync las sigue
    /// dentro del mismo aparato), para que un aparato no pueda mandar a Overhaul a ninguna web de fuera, y ninguna
    /// respuesta guardada entera pasa de 1 MB.
    /// </summary>
    internal static readonly HttpClient Lan = CreateLanClient();

    private static HttpClient CreateLanClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Mozilla", "5.0"));
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Overhaul", AppInfo.Version));
        return client;
    }

    // ---- Puertos ----

    /// <summary>Prueba los puertos conocidos de todos los aparatos a la vez. Devuelve los abiertos de cada uno.</summary>
    public static Task<Dictionary<IPAddress, HashSet<int>>> ScanPortsAsync(IReadOnlyList<IPAddress> addresses, CancellationToken token) =>
        ScanAsync(addresses, Ports.Select(p => p.Number).Distinct().ToList(), null, token);

    /// <summary>
    /// Los puertos «de sistema» (del 1 al 1024) y unos cien conocidos más de un solo aparato, para su ficha. Tarda unos
    /// segundos; progress recibe cuántos lleva probados.
    /// </summary>
    public static async Task<IReadOnlyList<(int Port, string Label, string Description)>> ScanAllPortsAsync(IPAddress address,
        IProgress<(int Done, int Total)>? progress, CancellationToken token)
    {
        var ports = Enumerable.Range(1, 1024).Concat(Ports.Select(p => p.Number)).Concat(OtherPorts.Keys).Distinct().Order().ToList();
        var open = await ScanAsync([address], ports, progress, token);
        return (open.GetValueOrDefault(address) ?? []).Order().Select(port =>
        {
            var (label, description) = DescribePort(port);
            return (port, label, description);
        }).ToList();
    }

    /// <summary>Cuántos puertos prueba la búsqueda completa de la ficha.</summary>
    public static int AllPortsCount => Enumerable.Range(1, 1024).Concat(Ports.Select(p => p.Number)).Concat(OtherPorts.Keys).Distinct().Count();

    /// <summary>Qué suele haber en un puerto: los de la tabla de arriba y otros habituales.</summary>
    public static (string Label, string Description) DescribePort(int port) =>
        Ports.FirstOrDefault(p => p.Number == port) is { } known ? (known.Label, known.Description)
        : OtherPorts.TryGetValue(port, out var other) ? other
        : ($"Puerto {port}", "Un servicio que Overhaul no conoce.");

    private static async Task<Dictionary<IPAddress, HashSet<int>>> ScanAsync(IReadOnlyList<IPAddress> addresses, IReadOnlyList<int> ports,
        IProgress<(int Done, int Total)>? progress, CancellationToken token)
    {
        var open = new ConcurrentDictionary<IPAddress, ConcurrentBag<int>>();
        var total = addresses.Count * ports.Count;
        var done = 0;
        using var gate = new SemaphoreSlim(256);
        var probes = addresses.SelectMany(address => ports.Select(port => (Address: address, Port: port))).Select(async probe =>
        {
            await gate.WaitAsync(token);
            try
            {
                if (await IsOpenAsync(probe.Address, probe.Port, token)) open.GetOrAdd(probe.Address, _ => []).Add(probe.Port);
            }
            finally
            {
                gate.Release();
                var count = Interlocked.Increment(ref done);
                if (count % 32 == 0 || count == total) progress?.Report((count, total));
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

    /// <summary>
    /// Junta los puertos abiertos y lo que anuncia por mDNS y UPnP, uno por etiqueta (la web del 80 y la del 443 son la
    /// misma).
    /// </summary>
    public static IReadOnlyList<DeviceService> Build(IPAddress address, IReadOnlyCollection<int> openPorts, MdnsInfo? mdns, UpnpInfo? upnp)
    {
        var found = new List<DeviceService>();
        foreach (var port in Ports.Where(p => openPorts.Contains(p.Number)))
        {
            var url = port.Scheme.Length > 0 ? Url(port.Scheme, address, port.Number, port.Path) : "";
            found.Add(new DeviceService(port.Label, port.Description, url) { Sources = [$"Puerto TCP {port.Number}"], Warning = port.Warning });
        }
        foreach (var service in mdns?.Services ?? [])
        {
            if (Describe(service, address) is { } item) found.Add(item);
        }
        if (upnp is not null && DescribeUpnp(upnp) is { } media) found.Add(media);
        return Merge(found);
    }

    /// <summary>Uno por etiqueta: la primera web, todas las fuentes, el primer título y el primer aviso.</summary>
    private static List<DeviceService> Merge(IEnumerable<DeviceService> services) => services
        .GroupBy(s => s.Label)
        .Select(g => g.First() with
        {
            Url = g.Select(s => s.Url).FirstOrDefault(u => u.Length > 0) ?? "",
            Sources = g.SelectMany(s => s.Sources).Distinct().ToList(),
            Title = g.Select(s => s.Title).FirstOrDefault(t => t.Length > 0) ?? "",
            Warning = g.Select(s => s.Warning).FirstOrDefault(w => w.Length > 0) ?? "",
        })
        .ToList();

    private static DeviceService? Describe(MdnsService service, IPAddress address)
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
            return new DeviceService(label, description, Url(scheme, address, number, path)) { Sources = [source] };
        }
        return MdnsTypes.TryGetValue(service.Type, out var info) ? new DeviceService(info.Label, info.Description, "") { Sources = [source] } : null;
    }

    /// <summary>Lo que dice su tipo UPnP y no sale de los puertos: que es un reproductor o un servidor DLNA, o que el router abre puertos solo.</summary>
    private static DeviceService? DescribeUpnp(UpnpInfo upnp)
    {
        var source = upnp.FriendlyName.Length > 0 ? $"Se anuncia por UPnP como «{upnp.FriendlyName}»" : "Se anuncia por UPnP";
        var (label, description) = upnp.Type switch
        {
            UpnpType.MediaRenderer => ("DLNA", "Reproductor DLNA: se le puede enviar música, fotos o vídeo desde el móvil o el PC."),
            UpnpType.MediaServer => ("DLNA", "Servidor multimedia DLNA: comparte música, fotos o vídeo con las teles y reproductores de la red."),
            UpnpType.Router => ("UPnP", "El router deja que los aparatos de la red le pidan abrir puertos hacia internet (UPnP). Es cómodo para " +
                                        "consolas y videollamadas, pero un aparato infectado también podría abrirlos."),
            _ => ("", ""),
        };
        return label.Length > 0 ? new DeviceService(label, description, "") { Sources = [source] } : null;
    }

    private static string Url(string scheme, IPAddress address, int port, string path)
    {
        var standard = (scheme == "http" && port == 80) || (scheme == "https" && port == 443);
        return $"{scheme}://{address}{(standard ? "" : $":{port}")}{path}";
    }

    // ---- Título de las webs ----

    /// <summary>
    /// Lee el título de todas las webs a la vez (como mucho 3 segundos cada una). Si el título dice qué programa es
    /// («Pi-hole», «Tasmota»…), la web pasa a llamarse así y, si es un panel que a menudo se queda sin contraseña y se ha
    /// abierto sin pedirla, se avisa.
    /// </summary>
    public static async Task<Dictionary<IPAddress, IReadOnlyList<DeviceService>>> AddTitlesAsync(
        Dictionary<IPAddress, IReadOnlyList<DeviceService>> services, CancellationToken token)
    {
        var urls = services.Values.SelectMany(s => s).Where(s => s.IsWeb).Select(s => s.Url).Distinct().ToList();
        var titles = new ConcurrentDictionary<string, (string Title, bool Opened)>();
        using var gate = new SemaphoreSlim(24);
        await Task.WhenAll(urls.Select(async url =>
        {
            await gate.WaitAsync(token);
            try
            {
                if (await TitleAsync(url, token) is { Title.Length: > 0 } page) titles[url] = page;
            }
            finally
            {
                gate.Release();
            }
        }));

        return services.ToDictionary(
            p => p.Key,
            p => (IReadOnlyList<DeviceService>)Merge(p.Value.Select(s => titles.TryGetValue(s.Url, out var page) ? WithTitle(s, page.Title, page.Opened) : s)));
    }

    private static DeviceService WithTitle(DeviceService service, string title, bool opened)
    {
        service = service with { Title = title };
        var product = Products.FirstOrDefault(p => Regex.IsMatch(title, $@"(?<![\w-]){Regex.Escape(p.Keyword)}(?![\w-])", RegexOptions.IgnoreCase));
        if (product.Label is null) return service;
        return service with
        {
            Label = product.Label,
            Description = product.Description,
            Warning = service.Warning.Length > 0 ? service.Warning : product.OpenPanel && opened ? OpenPanelWarning : "",
        };
    }

    /// <summary>Si el título de una web sirve como nombre del aparato (no es «Login», «Index», «404 Not Found»…).</summary>
    public static bool IsNameLike(string title)
    {
        var text = title.Trim().TrimEnd('.', '!').Trim();
        if (text.Length is < 2 or > 60) return false;
        if (StatusTitle().IsMatch(text)) return false; // «404 Not Found», «401 Unauthorized».
        if (DefaultPages.Any(page => text.Contains(page, StringComparison.OrdinalIgnoreCase))) return false;
        return !EmptyTitles.Any(empty => text.Equals(empty, StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"^\d{3}\b")]
    private static partial Regex StatusTitle();

    /// <summary>
    /// El título y si la página se ha abierto sin pedir usuario ni contraseña: respuesta 200 a la primera (sin mandar a
    /// otra página, que suele ser la de entrar) y sin casilla de contraseña. Se siguen hasta tres redirecciones (de http a
    /// https, a /index.html…), pero solo dentro del mismo aparato.
    /// </summary>
    private static async Task<(string Title, bool Opened)> TitleAsync(string url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TitleTimeout);
        try
        {
            var target = new Uri(url);
            for (var redirects = 0; ; redirects++)
            {
                using var response = await Lan.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(target, location);
                    if (redirects == 3 || next.Scheme is not ("http" or "https") ||
                        !next.Host.Equals(target.Host, StringComparison.OrdinalIgnoreCase)) return ("", false);
                    target = next;
                    continue;
                }
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var buffer = new byte[64 * 1024];
                var total = 0;
                int read;
                while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token)) > 0) total += read;

                var html = EncodingOf(response.Content.Headers.ContentType?.CharSet).GetString(buffer, 0, total);
                var match = TitlePattern().Match(html);
                if (!match.Success) return ("", false);
                var title = WhiteSpace().Replace(WebUtility.HtmlDecode(match.Groups[1].Value), " ").Trim();
                var opened = response.IsSuccessStatusCode && redirects == 0 && !PasswordField().IsMatch(html);
                return (title.Length > 80 ? title[..79] + "…" : title, opened);
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return ("", false); // No contesta a tiempo, no es una web de verdad o el certificado es muy antiguo.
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

    /// <summary>Una casilla de contraseña: la página pide entrar aunque haya respondido 200.</summary>
    [GeneratedRegex(@"<input[^>]+type\s*=\s*[""']?password", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordField();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    // ---- Servicios sin contraseña ----

    private static readonly (int Port, string Label, Func<IPAddress, CancellationToken, Task<bool>> IsOpen, string Warning)[] PasswordChecks =
    [
        (1883, "MQTT", MqttWithoutPasswordAsync,
            "Deja conectarse sin usuario ni contraseña: cualquiera conectado a tu red puede leer los sensores y mandar órdenes a " +
            "los aparatos. Ponle usuario y contraseña al servidor MQTT."),
        (1880, "Node-RED", NodeRedWithoutPasswordAsync,
            "El editor no tiene contraseña: cualquiera conectado a tu red puede ver y cambiar las automatizaciones (y, con ellas, " +
            "ejecutar programas en ese equipo). Actívala con adminAuth en su settings.js."),
        (5900, "VNC", VncWithoutPasswordAsync,
            "Deja ver y manejar la pantalla sin contraseña: cualquiera conectado a tu red puede usar ese equipo. Ponle contraseña al VNC."),
        (6379, "Redis", RedisWithoutPasswordAsync,
            "Deja entrar sin contraseña: cualquiera conectado a tu red puede leer y borrar sus datos. Ponle contraseña (requirepass)."),
        (21, "FTP", FtpAnonymousAsync,
            "Deja entrar sin contraseña (con el usuario «anonymous»): cualquiera conectado a tu red puede ver sus archivos. Desactiva " +
            "el acceso anónimo. Además, FTP no cifra nada: el usuario, la contraseña y los archivos viajan a la vista por la red."),
    ];

    /// <summary>
    /// Prueba sin contraseña los servicios que a menudo se quedan sin ella. Solo se conecta, mira si le dejan pasar y se
    /// despide: no lee datos ni cambia nada. Devuelve los servicios con el aviso puesto donde haga falta.
    /// </summary>
    public static async Task<Dictionary<IPAddress, IReadOnlyList<DeviceService>>> AddWarningsAsync(
        Dictionary<IPAddress, IReadOnlyList<DeviceService>> services, Dictionary<IPAddress, HashSet<int>> ports, CancellationToken token)
    {
        var found = new ConcurrentDictionary<(IPAddress, string), string>();
        var probes = ports.SelectMany(p => PasswordChecks.Where(c => p.Value.Contains(c.Port)).Select(c => (Address: p.Key, Check: c)))
            .Select(async item =>
            {
                if (await item.Check.IsOpen(item.Address, token)) found[(item.Address, item.Check.Label)] = item.Check.Warning;
            });
        await Task.WhenAll(probes);
        if (found.IsEmpty) return services;

        return services.ToDictionary(
            p => p.Key,
            p => (IReadOnlyList<DeviceService>)p.Value
                .Select(s => found.TryGetValue((p.Key, s.Label), out var warning) ? s with { Warning = warning } : s)
                .ToList());
    }

    /// <summary>Abre una conexión, le pasa el diálogo y la cierra. Cualquier fallo cuenta como «no se ha podido entrar».</summary>
    private static async Task<bool> TalkAsync(IPAddress address, int port, Func<NetworkStream, CancellationToken, Task<bool>> talk, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(address, port, timeout.Token);
            await using var stream = client.GetStream();
            return await talk(stream, timeout.Token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<byte[]> ReadBytesAsync(NetworkStream stream, int count, CancellationToken token)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, token);
        return buffer;
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken token)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (line.Length < 512 && await stream.ReadAsync(one, token) == 1 && one[0] != '\n') line.Append((char)one[0]);
        return line.ToString().TrimEnd('\r');
    }

    /// <summary>MQTT 3.1.1: CONNECT sin usuario; el servidor contesta CONNACK con un 0 si acepta. Luego, DISCONNECT.</summary>
    private static Task<bool> MqttWithoutPasswordAsync(IPAddress address, CancellationToken token) =>
        TalkAsync(address, 1883, async (stream, t) =>
        {
            var clientId = "overhaul-comprobacion"u8.ToArray();
            var body = new List<byte> { 0x00, 0x04, (byte)'M', (byte)'Q', (byte)'T', (byte)'T', 0x04, 0x02, 0x00, 0x0A, 0x00, (byte)clientId.Length };
            body.AddRange(clientId);
            await stream.WriteAsync(new byte[] { 0x10, (byte)body.Count }.Concat(body).ToArray(), t);
            var reply = await ReadBytesAsync(stream, 4, t);
            var accepted = reply[0] == 0x20 && reply[3] == 0x00;
            if (accepted) await stream.WriteAsync(new byte[] { 0xE0, 0x00 }, t);
            return accepted;
        }, token);

    /// <summary>Node-RED dice en /auth/login cómo se entra: «{}» si no hay contraseña (sin tocar las automatizaciones).</summary>
    private static async Task<bool> NodeRedWithoutPasswordAsync(IPAddress address, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var response = await Lan.GetAsync($"http://{address}:1880/auth/login", timeout.Token);
            return response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync(timeout.Token)).Trim() == "{}";
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>VNC (RFB): el servidor dice qué formas de entrar acepta; la 1 es «sin contraseña».</summary>
    private static Task<bool> VncWithoutPasswordAsync(IPAddress address, CancellationToken token) =>
        TalkAsync(address, 5900, async (stream, t) =>
        {
            var version = Encoding.ASCII.GetString(await ReadBytesAsync(stream, 12, t));
            if (!version.StartsWith("RFB ", StringComparison.Ordinal)) return false;
            if (version.StartsWith("RFB 003.003", StringComparison.Ordinal))
            {
                await stream.WriteAsync("RFB 003.003\n"u8.ToArray(), t);
                var type = await ReadBytesAsync(stream, 4, t);
                return type is [0, 0, 0, 1];
            }
            await stream.WriteAsync("RFB 003.008\n"u8.ToArray(), t);
            var count = (await ReadBytesAsync(stream, 1, t))[0];
            return count > 0 && (await ReadBytesAsync(stream, count, t)).Contains((byte)1);
        }, token);

    /// <summary>Redis contesta PONG a PING si no pide contraseña (con ella, «-NOAUTH»).</summary>
    private static Task<bool> RedisWithoutPasswordAsync(IPAddress address, CancellationToken token) =>
        TalkAsync(address, 6379, async (stream, t) =>
        {
            await stream.WriteAsync("PING\r\n"u8.ToArray(), t);
            return (await ReadLineAsync(stream, t)).StartsWith("+PONG", StringComparison.Ordinal);
        }, token);

    /// <summary>FTP: entra como «anonymous» (código 230 = dentro) y se despide.</summary>
    private static Task<bool> FtpAnonymousAsync(IPAddress address, CancellationToken token) =>
        TalkAsync(address, 21, async (stream, t) =>
        {
            async Task<string> ReplyAsync()
            {
                // Las respuestas de varias líneas acaban con «NNN » (el código y un espacio).
                string line;
                do line = await ReadLineAsync(stream, t);
                while (line.Length >= 4 && line[3] == '-');
                return line;
            }

            if (!(await ReplyAsync()).StartsWith("220", StringComparison.Ordinal)) return false;
            await stream.WriteAsync("USER anonymous\r\n"u8.ToArray(), t);
            var user = await ReplyAsync();
            var inside = user.StartsWith("230", StringComparison.Ordinal);
            if (user.StartsWith("331", StringComparison.Ordinal))
            {
                await stream.WriteAsync("PASS anonymous@\r\n"u8.ToArray(), t);
                inside = (await ReplyAsync()).StartsWith("230", StringComparison.Ordinal);
            }
            await stream.WriteAsync("QUIT\r\n"u8.ToArray(), t);
            return inside;
        }, token);
}
