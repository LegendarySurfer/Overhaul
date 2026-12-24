using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Windows.Threading;

namespace Overhaul.Services.Network;

/// <summary>Qué aparatos se ven en la tabla.</summary>
public enum DeviceFilter { All, Online, Offline, New, WithServices, WithWarnings }

/// <summary>Cómo se ordena la tabla.</summary>
public enum DeviceSort { Ip, Name, Vendor, Response }

/// <summary>Una opción de un desplegable: el valor y cómo se lee.</summary>
public sealed record Choice<T>(T Value, string Text);

/// <summary>Un aviso bajo el resumen del escaneo: de los que conviene mirar (IsWarning) o solo para informar.</summary>
public sealed record ScanNote(string Text, bool IsWarning = false);

/// <summary>
/// Un ping por segundo a un aparato hasta que se para, con la media, la fluctuación y lo que se pierde. Si se vuelve a
/// escanear, pasa a la fila nueva del mismo aparato (Target) sin empezar de cero.
/// </summary>
public sealed class PingSession(DeviceView target)
{
    private readonly CancellationTokenSource _stop = new();

    public IPAddress Address { get; } = target.Device.Address;
    public DeviceView Target { get; set; } = target;
    public PingCounter Counter { get; } = new();
    public DateTime StartedAt { get; } = DateTime.Now;
    public bool IsStopped => _stop.IsCancellationRequested;

    public async Task RunAsync()
    {
        var token = _stop.Token;
        Log.Info($"Ping continuo a {Address}.");
        try
        {
            while (!token.IsCancellationRequested)
            {
                var watch = Stopwatch.StartNew();
                Counter.Add(await NetworkScanner.PingOnceAsync(Address, token));
                Target.ShowPing(this);
                var wait = TimeSpan.FromSeconds(1) - watch.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Parado.
        }
        catch (Exception ex)
        {
            Log.Warning($"El ping continuo a {Address} se ha parado: {ex.Message}");
            Target.StopContinuousPing();
        }
    }

    /// <summary>Lo que lleva: «2 min», «35 s».</summary>
    public string Duration
    {
        get
        {
            var elapsed = DateTime.Now - StartedAt;
            return elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes} min" : $"{Math.Max(1, (int)elapsed.TotalSeconds)} s";
        }
    }

    public void Stop()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        Log.Info($"Ping continuo a {Address} parado tras {Duration}: {Counter.Long}");
    }
}

/// <summary>Un aparato tal y como se ve en la tabla: los encontrados en el escaneo y los que tienen nombre y están apagados.</summary>
public sealed class DeviceView : INotifyPropertyChanged
{
    private readonly SavedDevice? _saved;
    private string _customName;
    private bool _isEditing;
    private string _editText = "";
    private string _liveText = "";
    private string _liveDetail = "";
    private bool _pinging;
    private PingSession? _session;

    /// <param name="restoredAt">Si la fila sale del último escaneo guardado (no de uno de ahora), cuándo se hizo.</param>
    public DeviceView(NetworkDevice device, bool isOnline, SavedDevice? saved, bool isNew, DateTime? restoredAt = null)
    {
        Device = device;
        IsOnline = isOnline;
        IsNew = isNew;
        RestoredAt = restoredAt;
        _saved = saved;
        _customName = saved?.Name ?? "";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public NetworkDevice Device { get; }
    public bool IsOnline { get; }
    public bool IsOffline => !IsOnline;

    /// <summary>Ha aparecido por primera vez en esta red en el último escaneo (o en otro desde que se abrió Overhaul).</summary>
    public bool IsNew { get; }

    /// <summary>Cuándo se hizo el escaneo guardado del que sale la fila, o null si es de un escaneo de ahora.</summary>
    public DateTime? RestoredAt { get; }
    public bool IsRestored => RestoredAt is not null;

    /// <summary>Lo de la columna Respuesta es de otro momento (y no hay un ping nuevo encima).</summary>
    public bool IsStale => IsRestored && IsOnline && _liveText.Length == 0;

    /// <summary>Lo que se recuerda del aparato en esta red (para la ficha y la exportación), si se recuerda.</summary>
    public SavedDevice? Saved => _saved;

    // ---- Nombre ----

    /// <summary>El nombre que le ha puesto el usuario.</summary>
    public string CustomName
    {
        get => _customName;
        set
        {
            if (_customName == value) return;
            _customName = value;
            Notify(nameof(CustomName), nameof(HasCustomName), nameof(Name), nameof(HasName), nameof(NameDetail), nameof(SpokenName), nameof(Details));
        }
    }

    public bool HasCustomName => CustomName.Length > 0;

    /// <summary>El que da el propio aparato; de un aparato apagado, el último que dio.</summary>
    private string DetectedName => Device.DetectedName is { Length: > 0 } name ? name : IsOffline ? _saved?.DetectedName ?? "" : "";

    public string Name => HasCustomName ? CustomName : DetectedName.Length > 0 ? DetectedName : "Sin nombre";
    public bool HasName => HasCustomName || DetectedName.Length > 0;

    /// <summary>Para el Narrador: «Salón (192.168.1.20)», o solo la IP si no tiene nombre.</summary>
    public string SpokenName => HasName ? $"{Name} ({Ip})" : Ip;

    /// <summary>De dónde sale el nombre, para el tooltip.</summary>
    public string NameDetail
    {
        get
        {
            var lines = new List<string>();
            if (HasCustomName) lines.Add($"Nombre puesto por ti: {CustomName}");
            if (Device.IsThisComputer)
            {
                lines.Add($"El nombre de este equipo: {Device.Name?.NetBios}");
            }
            else
            {
                if (Device.Name is { } name)
                {
                    if (name.NetBios.Length > 0) lines.Add($"Nombre del equipo (NetBIOS): {name.NetBios}");
                    if (name.Announced.Length > 0) lines.Add($"Se anuncia en la red como: {name.Announced}");
                    if (name.Dns.Length > 0) lines.Add($"Nombre en la red (DNS): {name.Dns}");
                    if (name.Mdns.Length > 0) lines.Add($"Nombre .local (mDNS): {name.Mdns}");
                }
                if (Device.Upnp?.FriendlyName is { Length: > 0 } upnpName) lines.Add($"Se anuncia por UPnP como: {upnpName}");
                if (Device.DetectedNameSource == "web") lines.Add($"Nombre sacado del título de su página web: {Device.WebTitleName}");
            }
            if (IsOffline && _saved is { } saved)
            {
                if (saved.DetectedName.Length > 0) lines.Add($"Último nombre que dio: {saved.DetectedName}");
                lines.Add($"Visto por última vez el {saved.LastSeen.ToString("d 'de' MMMM 'a las' HH:mm", MachineInfo.Spanish)}, con la IP {saved.LastIp}.");
            }
            if (IsOnline && !Device.IsThisComputer && Device.DetectedName.Length == 0)
            {
                lines.Add("El aparato no da su nombre: ni al router, ni por NetBIOS, mDNS o UPnP, ni en su página web.");
            }
            if (CanRename)
            {
                lines.Add(HasCustomName ? "Cámbialo con el botón ⋯ de la derecha."
                    : Device.IsThisComputer ? "Ponle un nombre con el botón ⋯ de la derecha."
                    : "Ponle un nombre con el botón ⋯ de la derecha: así lo reconocerás, seguirá en la lista cuando esté apagado " +
                      "y, si es un PC, podrás encenderlo desde aquí.");
            }
            return string.Join("\n", lines);
        }
    }

    /// <summary>Hace falta la MAC: es lo que no cambia aunque el router le dé otra IP.</summary>
    public bool CanRename => Device.Mac.Length > 0;

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (_isEditing == value) return;
            _isEditing = value;
            Notify(nameof(IsEditing));
        }
    }

    public string EditText
    {
        get => _editText;
        set
        {
            _editText = value;
            Notify(nameof(EditText));
        }
    }

    public void BeginEdit()
    {
        EditText = HasCustomName ? CustomName : DetectedName;
        IsEditing = true;
    }

    // ---- Fabricante ----

    /// <summary>La marca y el modelo que dice el propio aparato por UPnP (más concreto que la marca de la MAC), o vacío.</summary>
    private string Model => Device.IsThisComputer ? "" : Device.Upnp?.MakeAndModel ?? "";

    public string Vendor => Model.Length > 0 ? Model
        : Device.Vendor.Length > 0 ? Device.Vendor
        : Device.IsPrivateMac ? "MAC privada"
        : Device.Mac.Length > 0 ? "Fabricante desconocido" : "—";

    public bool IsPrivateMac => Device.IsPrivateMac;

    /// <summary>La MAC privada se marca cuando no hay nada mejor que enseñar en su lugar (la marca y el modelo de UPnP).</summary>
    public bool MarksPrivateMac => Device.IsPrivateMac && Model.Length == 0;

    private const string PrivateMacText =
        "El aparato usa una MAC inventada en lugar de la de fábrica, así que no se puede saber la marca por ella.\n" +
        "Lo hacen los móviles y algunos portátiles (una distinta para cada red, por privacidad) y las máquinas virtuales.\n" +
        "Si la cambia, aparecerá como aparato nuevo. En el móvil se puede desactivar solo para tu red («MAC del dispositivo»).";

    public string VendorDetail
    {
        get
        {
            var lines = new List<string>();
            if (Device.Upnp is { } upnp && Model.Length > 0)
            {
                lines.Add("Lo dice el propio aparato (UPnP): " + MachineInfo.JoinParts(
                    upnp.Manufacturer.Length > 0 ? $"marca {upnp.Manufacturer}" : "",
                    upnp.Model.Length > 0 ? $"modelo {upnp.Model}" : "",
                    upnp.Kind.Length > 0 ? $"es {(upnp.Type == UpnpType.Printer ? "una" : "un")} {upnp.Kind}" : "") + ".");
            }
            lines.Add(Device.IsThisComputer && Device.Vendor.Length > 0
                    ? $"La tarjeta de red de este equipo: {Device.Vendor}" +
                      (Device.IsPrivateMac ? "\nEn esta red usa una MAC inventada (las «direcciones de hardware aleatorias» de Windows)." : "")
                : Device.IsPrivateMac ? PrivateMacText
                : Device.Vendor.Length > 0 ? $"Fabricante de la tarjeta de red, según el registro oficial del IEEE: {Device.Vendor}"
                : Device.Mac.Length > 0 ? "Su MAC no está en el registro oficial de fabricantes."
                : "No se conoce su MAC.");
            return string.Join("\n", lines);
        }
    }

    // ---- Dirección y respuesta ----

    public string Ip => Device.Address.Equals(IPAddress.None) ? "—" : Device.Address.ToString();
    public string Mac => Device.Mac.Length > 0 ? Device.Mac : "—";

    public string Response =>
        _liveText.Length > 0 ? _liveText
        : IsOffline ? "Desconectado"
        : IsRestored ? Device.PingMs is { } then ? $"Estaba · {PingCounter.ShortMs(then)}" : "Estaba · sin ping"
        : Device.PingMs is { } ms ? PingCounter.ShortMs(ms) : "Sin ping";

    public string ResponseDetail =>
        _liveDetail.Length > 0 ? _liveDetail
        : IsOffline
            ? CanWake ? "No está en la red ahora mismo: apagado, dormido o fuera de casa. Si es un PC, puedes encenderlo con «Encender»."
              : "No está en la red ahora mismo: apagado, dormido o fuera de casa."
        : IsRestored
            ? $"Estaba conectado en el último escaneo ({When(RestoredAt!.Value)})" +
              (Device.PingMs is { } then ? $" y respondía al ping en {PingCounter.ShortMs(then)}." : ", aunque no respondía al ping.") +
              " Puede que ahora no esté: vuelve a escanear o haz ping desde el botón ⋯ para saberlo."
        : Device.PingMs is null
            ? "No responde al ping, pero está conectado: ha contestado cuando la red ha preguntado por su dirección (ARP).\n" +
              "Suele ser un PC con el cortafuegos de Windows."
            : $"Responde al ping en {Response}.";

    public bool RespondsToPing => IsOnline && Device.RespondsToPing;
    public string Role => Device.IsThisComputer ? "Este equipo" : Device.IsGateway ? "Router" : "";

    /// <summary>Icono: este equipo, el router (salida a internet) o un aparato cualquiera.</summary>
    public string Glyph => Device.IsThisComputer ? "" : Device.IsGateway ? "" : "";

    // ---- Novedad ----

    public string NewDetail => _saved is { } saved
        ? $"Es la primera vez que aparece en esta red ({When(saved.FirstSeen)}).\nSi no lo conoces, compruébalo: puede ser un aparato que no es tuyo."
        : "Es la primera vez que aparece en esta red.";

    // ---- Servicios y acciones ----

    public IReadOnlyList<DeviceService> Services => Device.Services;

    /// <summary>Tiene algún servicio que conviene revisar (sin contraseña, sin cifrar…).</summary>
    public bool HasWarnings => Device.RiskyServices.Any();

    /// <summary>
    /// Se puede intentar encender si se conoce su MAC: los apagados y, en un escaneo guardado (que puede ser de otro día),
    /// también los que entonces estaban. Este equipo y el router, no.
    /// </summary>
    public bool CanWake => Device.Mac.Length > 0 && !Device.IsThisComputer && !Device.IsGateway && (IsOffline || IsRestored);

    /// <summary>El botón Encender a la vista, solo en los apagados (en los demás está en el menú ⋯).</summary>
    public bool ShowsWakeButton => CanWake && IsOffline;

    /// <summary>Se puede hacer ping si se conoce su IP (los apagados con nombre guardan la última).</summary>
    public bool CanPing => !Device.Address.Equals(IPAddress.None);

    /// <summary>Un ping suelto: no mientras ya se está haciendo uno (suelto o continuo).</summary>
    public bool CanPingOnce => CanPing && !IsPinging && _session is null;

    /// <summary>El ping continuo se puede empezar o parar mientras no haya uno suelto en marcha.</summary>
    public bool CanPingContinuously => CanPing && !IsPinging;

    public string ContinuousPingHeader => _session is null ? "Ping continuo" : "Parar el ping continuo";

    /// <summary>Se puede bloquear en el router si se conoce su MAC y no es este equipo ni el propio router.</summary>
    public bool CanBlock => Device.Mac.Length > 0 && !Device.IsThisComputer && !Device.IsGateway;

    /// <summary>Evita hacer dos pings a la vez sobre la misma fila.</summary>
    public bool IsPinging
    {
        get => _pinging;
        private set
        {
            _pinging = value;
            Notify(nameof(IsPinging), nameof(CanPingOnce), nameof(CanPingContinuously));
        }
    }

    /// <summary>Un texto temporal para la columna Respuesta (ping o Wake-on-LAN); se pierde al volver a escanear.</summary>
    public void ShowStatus(string text, string detail)
    {
        _liveText = text;
        _liveDetail = detail;
        Notify(nameof(Response), nameof(ResponseDetail), nameof(Details), nameof(IsStale));
    }

    /// <summary>Hace unos pings y deja el resultado en la columna Respuesta de la fila.</summary>
    public async Task PingAsync()
    {
        if (!CanPingOnce) return;
        IsPinging = true;
        var ip = Device.Address;
        ShowStatus("Haciendo ping…", $"Enviando pings a {ip}…");
        try
        {
            // Cuatro pings, uno cada 0,6 s.
            var counter = new PingCounter();
            for (var i = 0; i < 4; i++)
            {
                if (i > 0) await Task.Delay(600);
                counter.Add(await NetworkScanner.PingOnceAsync(ip, CancellationToken.None));
            }
            if (counter.Received == 0)
            {
                ShowStatus("Sin respuesta",
                    $"No ha respondido a ninguno de los {counter.Sent} pings a {ip}. Puede estar apagado o dormido, o tener el " +
                    "cortafuegos bloqueando el ping (un PC con Windows, por ejemplo, aunque esté encendido).");
            }
            else
            {
                var average = PingCounter.ShortMs(counter.Average);
                ShowStatus(counter.Lost == 0 ? average : $"{average} · {counter.LostPercent} % perdido",
                    $"Pings a {ip}: {counter.Long}\n" +
                    "Para vigilarlo un rato (si se corta, si va a tirones), usa ⋯ › Ping continuo.");
            }
            Log.Info($"Ping a {ip}: {counter.Received}/{counter.Sent} respondieron" +
                     (counter.Received > 0 ? $" (media {PingCounter.Ms(counter.Average)})." : "."));
        }
        catch (Exception ex)
        {
            ShowStatus("No se ha podido", $"No se ha podido hacer ping a {ip}: {ex.Message}");
        }
        finally
        {
            IsPinging = false;
        }
    }

    /// <summary>Empieza el ping continuo o, si ya está en marcha, lo para y deja el resumen en la fila.</summary>
    public void ToggleContinuousPing()
    {
        if (_session is not null)
        {
            StopContinuousPing();
            return;
        }
        if (!CanPingContinuously) return;
        _session = new PingSession(this);
        ShowStatus("Ping continuo…", $"Haciendo un ping por segundo a {Device.Address}…");
        NotifySession();
        _ = _session.RunAsync();
    }

    /// <summary>Para el ping continuo (si lo hay) y deja en la fila cómo ha ido.</summary>
    public void StopContinuousPing()
    {
        if (_session is not { } session) return;
        session.Stop();
        _session = null;
        var counter = session.Counter;
        ShowStatus(counter.Received == 0 ? "Sin respuesta" : $"{PingCounter.ShortMs(counter.Average)} · {counter.LostPercent} % perdido",
            $"Ping continuo a {session.Address} durante {session.Duration}, ya parado. {counter.Long}");
        NotifySession();
    }

    /// <summary>La fila nueva de un aparato (al volver a escanear) sigue con el ping continuo de la anterior.</summary>
    internal void Adopt(PingSession session)
    {
        _session = session;
        session.Target = this;
        ShowPing(session);
        NotifySession();
    }

    /// <summary>Se lleva el ping continuo de la fila, para que lo siga otra (o null si no tiene).</summary>
    internal PingSession? TakeSession()
    {
        var session = _session;
        _session = null;
        return session;
    }

    internal void ShowPing(PingSession session)
    {
        if (session.IsStopped) return;
        var counter = session.Counter;
        var last = counter.Last is { } ms ? PingCounter.ShortMs(ms) : "Sin respuesta";
        // La fluctuación solo si la hay: «±0 ms» no dice nada (el tooltip la da siempre).
        var jitter = counter.Jitter >= 1 ? $" · ±{counter.Jitter} ms" : "";
        ShowStatus($"{last}{jitter} · {counter.LostPercent} % perdido",
            $"Ping continuo a {session.Address}, uno por segundo, desde hace {session.Duration}. {counter.Long}\n" +
            "Para pararlo: ⋯ › Parar el ping continuo.");
    }

    private void NotifySession() =>
        Notify(nameof(ContinuousPingHeader), nameof(CanPingOnce), nameof(CanPingContinuously));

    // ---- Historial ----

    /// <summary>Las IP que ha tenido en esta red, con sus fechas (la más reciente primero).</summary>
    public IReadOnlyList<string> IpHistory => (_saved?.Ips ?? [])
        .Select(ip => ip.LastSeen - ip.FirstSeen < TimeSpan.FromHours(1)
            ? $"{ip.Ip} · {When(ip.LastSeen)}"
            : $"{ip.Ip} · desde {When(ip.FirstSeen)} hasta {When(ip.LastSeen)}")
        .ToList();

    /// <summary>«Visto por primera vez el 3 de diciembre a las 18:40 y por última vez hoy a las 10:32.»</summary>
    public string SeenText => _saved is { } saved
        ? $"Visto por primera vez {When(saved.FirstSeen)} y por última vez {When(saved.LastSeen)}."
        : "";

    /// <summary>
    /// Todo lo que dicen los tooltips de la fila, junto: para la ficha y el Narrador (los tooltips no se pueden abrir con el
    /// teclado ni en pantallas táctiles).
    /// </summary>
    public string Details
    {
        get
        {
            var parts = new List<string> { NameDetail };
            if (IsNew) parts.Add(NewDetail);
            parts.Add(VendorDetail);
            parts.Add(ResponseDetail);
            if (Services.Count > 0) parts.Add("Servicios:\n" + string.Join("\n", Services.Select(ServiceLine)));
            return string.Join("\n\n", parts.Where(part => part.Length > 0));
        }
    }

    internal static string ServiceLine(DeviceService service)
    {
        var line = $"• {service.Label}: {service.Description}";
        if (service.HasWarning) line += $" Conviene revisarlo: {service.Warning}";
        if (service.Title.Length > 0) line += $" Página: «{service.Title}».";
        if (service.IsWeb) line += $" {service.Url}";
        if (service.Sources.Count > 0) line += $" ({string.Join(", ", service.Sources)})";
        return line;
    }

    /// <summary>Si el texto buscado sale en su nombre, IP, MAC, marca o servicios.</summary>
    public bool Matches(string text) =>
        new[] { Name, DetectedName, Ip, Mac, Mac.Replace('-', ':'), Vendor, Device.Vendor, Role }
            .Concat(Services.SelectMany(s => new[] { s.Label, s.Title }))
            .Any(field => field.Contains(text, StringComparison.CurrentCultureIgnoreCase));

    /// <summary>«hoy a las 10:32», «ayer a las 22:05», «el 3 de diciembre a las 18:40».</summary>
    internal static string When(DateTime time) =>
        time.Date == DateTime.Today ? $"hoy a las {time:HH:mm}"
        : time.Date == DateTime.Today.AddDays(-1) ? $"ayer a las {time:HH:mm}"
        : time.ToString("'el' d 'de' MMMM 'a las' HH:mm", MachineInfo.Spanish);

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>Estado de la sección Red e IoT › Escáner de red.</summary>
public sealed class NetworkState : INotifyPropertyChanged
{
    public static NetworkState Current { get; } = new();

    /// <summary>Cada cuánto se vuelve a escanear al vigilar la red.</summary>
    public static readonly TimeSpan WatchInterval = TimeSpan.FromMinutes(5);

    private const int MaxChanges = 40;

    private LocalNetwork? _selected;
    private string _whyNoNetwork = "";
    private bool _lastScanLooked;

    /// <summary>La red de lo que se ve en la tabla y cómo se reconoce (para guardar los nombres y encender equipos).</summary>
    private LocalNetwork? _scanned;
    private string _networkId = "";

    /// <summary>Lo de la tabla es de un escaneo de ahora (no del guardado): sirve para comparar con el siguiente.</summary>
    private bool _isLive;

    /// <summary>Todos los aparatos del escaneo; Devices son los que pasan el filtro y la búsqueda, ya ordenados.</summary>
    private List<DeviceView> _all = [];

    /// <summary>Los que han salido como nuevos desde que se abrió Overhaul: siguen marcados en los escaneos siguientes.</summary>
    private readonly HashSet<string> _newThisSession = new(StringComparer.OrdinalIgnoreCase);

    private string _search = "";
    private DeviceFilter _filter = DeviceFilter.All;
    private DeviceSort _sort = DeviceSort.Ip;
    private bool _isWatching;
    private bool _scanning;
    private DispatcherTimer? _watchTimer;
    private DateTime _nextWatch;

    /// <summary>Por qué no se ha podido hacer el último escaneo de vigilancia (vacío si se hizo).</summary>
    private string _watchProblem = "";

    private NetworkState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskManager.IsBusy)) Notify(nameof(CanScan));
        };
        // Otra Wi-Fi, un cable, una VPN…: se vuelve a mirar a qué redes está conectado el equipo (llega en el hilo de la
        // ventana). Solo con cambios de verdad: no cada vez que la Wi-Fi gana o pierde una raya de cobertura.
        NetworkStatus.Current.ConnectionChanged += (_, _) => LoadNetworks();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<LocalNetwork> Networks { get; private set; } = [];
    public bool HasManyNetworks => Networks.Count > 1;

    /// <summary>Los aparatos que se ven: los que pasan el filtro y la búsqueda, en el orden elegido.</summary>
    public IReadOnlyList<DeviceView> Devices { get; private set; } = [];

    /// <summary>Hay un escaneo que enseñar (aunque el filtro deje la tabla vacía).</summary>
    public bool HasDevices => _all.Count > 0;

    /// <summary>Hay escaneo, pero ningún aparato pasa el filtro y la búsqueda.</summary>
    public bool HasNoMatches => _all.Count > 0 && Devices.Count == 0;

    /// <summary>«Se ven 4 de los 23 aparatos», si el filtro o la búsqueda esconden alguno.</summary>
    public string ShownText => Devices.Count == _all.Count ? "" : $"Se ven {Devices.Count} de los {_all.Count} aparatos.";

    public bool HasShownText => ShownText.Length > 0;

    public string Summary { get; private set; } = "";
    public bool HasSummary => Summary.Length > 0;
    public bool CanScan => SelectedNetwork is not null && TaskManager.Current.IsIdle && !_scanning;

    /// <summary>Hay red y aún no hay nada en la tabla: se dice qué botón pulsar (la pestaña no escanea sola).</summary>
    public bool NeedsScan => SelectedNetwork is not null && _all.Count == 0 && !_scanning;

    /// <summary>Hay un router al que ir (para el botón «Abrir el panel del router»).</summary>
    public bool HasRouter => SelectedNetwork?.Gateway is not null;

    /// <summary>La página del router de la red elegida (para abrirla), o null si esa red no tiene router.</summary>
    public string? SelectedRouterUrl => SelectedNetwork?.Gateway is { } gateway ? $"http://{gateway}" : null;

    /// <summary>La página del router de la red escaneada (para bloquear en ella los aparatos de la tabla).</summary>
    public string? ScannedRouterUrl => _scanned?.Gateway is { } gateway ? $"http://{gateway}" : null;

    public string RouterTooltip => SelectedNetwork?.Gateway is { } gateway
        ? $"Abre la página de tu router ({gateway}) en el navegador: ahí puedes cambiar la contraseña del Wi-Fi, " +
          "bloquear aparatos y ver quién se conecta."
        : "";

    /// <summary>Avisos bajo el resumen: aparatos nuevos, primer escaneo de la red, servicios que revisar, MAC privadas.</summary>
    public IReadOnlyList<ScanNote> Notes { get; private set; } = [];

    /// <summary>Quién ha entrado y salido de la red entre escaneos, lo último primero.</summary>
    public IReadOnlyList<string> Changes { get; private set; } = [];
    public bool HasChanges => Changes.Count > 0;

    public LocalNetwork? SelectedNetwork
    {
        get => _selected;
        set
        {
            if (Equals(_selected, value)) return;
            _selected = value;
            Notify(nameof(SelectedNetwork), nameof(NetworkText), nameof(CanScan), nameof(NeedsScan), nameof(HasRouter), nameof(RouterTooltip));
        }
    }

    public string NetworkText
    {
        get
        {
            if (SelectedNetwork is not { } network) return _whyNoNetwork.Length > 0 ? _whyNoNetwork : "Este equipo no está conectado a ninguna red.";
            var hasOwnName = network.Kind.Length > 0 && !network.Kind.Equals(network.AdapterName, StringComparison.OrdinalIgnoreCase);
            var parts = new List<string>
            {
                hasOwnName ? $"{network.Kind} ({network.AdapterName})" : network.AdapterName,
                $"este equipo es {network.Address}",
            };
            if (network.Gateway is { } gateway) parts.Add($"router {gateway}");
            parts.Add($"se revisan {network.HostCount} direcciones ({network.RangeText})");
            var text = string.Join(" · ", parts) + ".";
            return network.IsLimited ? text + " La red es muy grande: solo se revisa la parte de este equipo." : text;
        }
    }

    // ---- Buscar, filtrar y ordenar ----

    public IReadOnlyList<Choice<DeviceFilter>> FilterChoices { get; } =
    [
        new(DeviceFilter.All, "Todos"),
        new(DeviceFilter.Online, "Conectados"),
        new(DeviceFilter.Offline, "Apagados o desconectados"),
        new(DeviceFilter.New, "Nuevos"),
        new(DeviceFilter.WithServices, "Con servicios"),
        new(DeviceFilter.WithWarnings, "Con avisos"),
    ];

    public IReadOnlyList<Choice<DeviceSort>> SortChoices { get; } =
    [
        new(DeviceSort.Ip, "Por IP"),
        new(DeviceSort.Name, "Por nombre"),
        new(DeviceSort.Vendor, "Por fabricante"),
        new(DeviceSort.Response, "Por respuesta"),
    ];

    public string SearchText
    {
        get => _search;
        set
        {
            if (_search == value) return;
            _search = value;
            Notify(nameof(SearchText));
            ApplyView();
        }
    }

    public DeviceFilter Filter
    {
        get => _filter;
        set
        {
            if (_filter == value) return;
            _filter = value;
            Notify(nameof(Filter));
            ApplyView();
        }
    }

    public DeviceSort Sort
    {
        get => _sort;
        set
        {
            if (_sort == value) return;
            _sort = value;
            Notify(nameof(Sort));
            ApplyView();
        }
    }

    private void ApplyView()
    {
        IEnumerable<DeviceView> shown = _filter switch
        {
            DeviceFilter.Online => _all.Where(d => d.IsOnline),
            DeviceFilter.Offline => _all.Where(d => d.IsOffline),
            DeviceFilter.New => _all.Where(d => d.IsNew),
            DeviceFilter.WithServices => _all.Where(d => d.Services.Count > 0),
            DeviceFilter.WithWarnings => _all.Where(d => d.HasWarnings),
            _ => _all,
        };
        var search = _search.Trim();
        if (IsFullIp(search, out var ip)) shown = shown.Where(d => d.Device.Address.Equals(ip));
        else if (search.Length > 0) shown = shown.Where(d => d.Matches(search));
        shown = _sort switch
        {
            DeviceSort.Name => shown.OrderBy(d => !d.HasName).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase),
            DeviceSort.Vendor => shown.OrderBy(d => d.Vendor is "Fabricante desconocido" or "MAC privada" or "—")
                .ThenBy(d => d.Vendor, StringComparer.CurrentCultureIgnoreCase),
            DeviceSort.Response => shown.OrderBy(d => d.IsOffline).ThenBy(d => d.Device.PingMs ?? long.MaxValue),
            _ => shown.OrderBy(d => d.IsOffline)
                .ThenBy(d => d.Device.Address.Equals(IPAddress.None) ? uint.MaxValue : NetworkScanner.ToUInt(d.Device.Address)),
        };
        Devices = shown.ToList();
        Notify(nameof(Devices), nameof(HasDevices), nameof(HasNoMatches), nameof(ShownText), nameof(HasShownText), nameof(NeedsScan));
    }

    /// <summary>Una IPv4 entera, con sus cuatro números (IPAddress.TryParse también da por buena «192.168.1»).</summary>
    private static bool IsFullIp(string text, out IPAddress ip) =>
        IPAddress.TryParse(text, out ip!) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        text.Count(c => c == '.') == 3;

    // ---- Redes ----

    /// <summary>
    /// Busca las redes de este equipo. Se llama al abrir la sección, al cambiar la conexión y antes de cada escaneo. La
    /// elegida se mantiene si sigue ahí (misma IP en el mismo adaptador); si no, se pasa a la primera.
    /// </summary>
    public void LoadNetworks()
    {
        var previous = SelectedNetwork;
        Networks = NetworkScanner.DetectNetworks(out _whyNoNetwork);
        SelectedNetwork = Networks.FirstOrDefault(n => previous is not null && n.Address.Equals(previous.Address) && n.AdapterName == previous.AdapterName)
                          ?? Networks.FirstOrDefault();
        Notify(nameof(Networks), nameof(HasManyNetworks), nameof(SelectedNetwork), nameof(NetworkText), nameof(CanScan),
            nameof(NeedsScan), nameof(HasRouter), nameof(RouterTooltip));
    }

    // ---- Escanear ----

    /// <summary>
    /// Al pulsar «Escanear la red» la primera vez: si esta red ya se escaneó otro día, se enseña ese escaneo (con su fecha)
    /// mientras se hace el nuevo, en vez de la tabla vacía. Para reconocer la red solo se le pregunta su MAC al router.
    /// </summary>
    private async Task ShowLastScanAsync()
    {
        if (_lastScanLooked || HasDevices || SelectedNetwork is not { } network) return;
        _lastScanLooked = true;
        string networkId;
        SavedScan? last;
        try
        {
            (networkId, last) = await Task.Run(() =>
            {
                var id = NetworkScanner.NetworkId(network, NetworkScanner.AskRouterMac(network));
                return (id, KnownDevices.LastScan(id));
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido leer el último escaneo de la red: {ex.Message}");
            return;
        }
        // Mientras tanto ha podido terminar un escaneo nuevo o cambiar la red.
        if (last is null || HasDevices || !Equals(SelectedNetwork, network)) return;
        Show(network, networkId, last.Devices, last.Memory, last.ScannedAt, last.Duration, restored: true);
    }

    public async Task ScanAsync()
    {
        // Por si ha cambiado la red desde que se abrió la sección: si no, se recorrería la de antes.
        LoadNetworks();
        if (SelectedNetwork is not { } network || _scanning) return;
        (NetworkScan Scan, string NetworkId, NetworkMemory Memory)? result = null;
        var stopwatch = Stopwatch.StartNew();

        SetScanning(true);
        try
        {
            await ShowLastScanAsync();
            var outcome = await TaskManager.Current.RunAsync("Escanear la red", async context =>
            {
                result = await ScanAndRememberAsync(network, context, stopwatch);
            });
            if (outcome != TaskOutcome.Completed || result is not { } done) return;
            Show(network, done.NetworkId, done.Scan.Devices, done.Memory, DateTime.Now, stopwatch.Elapsed, restored: false);
        }
        finally
        {
            if (_isWatching) _nextWatch = DateTime.Now + WatchInterval;
            SetScanning(false);
        }
    }

    private static async Task<(NetworkScan Scan, string NetworkId, NetworkMemory Memory)> ScanAndRememberAsync(LocalNetwork network,
        TaskContext context, Stopwatch stopwatch)
    {
        var scan = await NetworkScanner.ScanAsync(network, context);
        var (networkId, memory) = Remember(network, scan, stopwatch.Elapsed);
        return (scan, networkId, memory);
    }

    /// <summary>Apunta el escaneo en los aparatos conocidos: desde aquí, los nuevos ya no cuentan como nuevos.</summary>
    private static (string NetworkId, NetworkMemory Memory) Remember(LocalNetwork network, NetworkScan scan, TimeSpan duration)
    {
        var networkId = NetworkScanner.NetworkId(network, scan.RouterMac);
        var description = $"{(network.Kind.Length > 0 ? network.Kind : network.AdapterName)} · {network.NetworkText}";
        return (networkId, KnownDevices.Remember(networkId, description, scan.Devices, duration));
    }

    private void SetScanning(bool scanning)
    {
        _scanning = scanning;
        Notify(nameof(CanScan), nameof(NeedsScan), nameof(WatchText));
    }

    /// <summary>Pone en la tabla un escaneo: el que acaba de terminar o, mientras se hace el primero, el último guardado (restored).</summary>
    private void Show(LocalNetwork network, string networkId, IReadOnlyList<NetworkDevice> found, NetworkMemory memory,
        DateTime scannedAt, TimeSpan duration, bool restored)
    {
        var sameNetwork = _networkId == networkId;
        var previous = _all;
        var compare = _isLive && !restored && sameNetwork;
        _scanned = network;
        _networkId = networkId;
        _isLive = !restored;
        if (!sameNetwork)
        {
            _newThisSession.Clear();
            if (Changes.Count > 0)
            {
                Changes = [];
                Notify(nameof(Changes), nameof(HasChanges));
            }
        }
        if (!restored) _newThisSession.UnionWith(memory.NewMacs);

        DateTime? restoredAt = restored ? scannedAt : null;
        bool IsNew(string mac) => mac.Length > 0 && (memory.NewMacs.Contains(mac) || (!restored && _newThisSession.Contains(mac)));
        var online = found.Select(d => new DeviceView(d, true, memory.Devices.GetValueOrDefault(d.Mac), IsNew(d.Mac), restoredAt));
        var offline = memory.Offline.Select(saved => new DeviceView(OfflineDevice(saved), false, saved, false, restoredAt));
        _all = online.Concat(offline).ToList();
        KeepPingSessions(previous, _all);
        if (compare) RecordChanges(previous, _all, memory);

        var ping = found.Count(d => d.RespondsToPing);
        var named = _all.Count(d => d.IsOnline && d.HasName);
        var identified = found.Count(d => d.Vendor.Length > 0 || d.Upnp?.MakeAndModel.Length > 0);
        var privateMacs = found.Count(d => d.IsPrivateMac);
        var withServices = found.Count(d => d.Services.Count > 0);
        var newOnes = _all.Where(d => d.IsOnline && memory.NewMacs.Contains(d.Device.Mac)).ToList();
        var risky = _all.Where(d => d.IsOnline).SelectMany(d => d.Device.RiskyServices.Select(s => (Device: d, Service: s))).ToList();
        var parts = new List<string>
        {
            MachineInfo.Plural(found.Count, "aparato encontrado", "aparatos encontrados"),
            MachineInfo.Plural(ping, "responde al ping", "responden al ping"),
            $"{named} con nombre",
            $"{identified} con fabricante",
            $"{withServices} con servicios",
        };
        if (risky.Count > 0) parts.Add($"{risky.Select(r => r.Device).Distinct().Count()} con avisos");
        if (newOnes.Count > 0) parts.Add(MachineInfo.Plural(newOnes.Count, "nuevo", "nuevos"));
        if (memory.Offline.Count > 0) parts.Add(MachineInfo.Plural(memory.Offline.Count, "apagado o desconectado", "apagados o desconectados"));
        var when = restored ? DeviceView.When(scannedAt) : $"a las {scannedAt:HH:mm}";
        Summary = (restored ? $"Último escaneo, {when}: " : "") + string.Join(" · ", parts) +
                  (restored ? $" · tardó {duration.TotalSeconds:0} s." : $" · escaneado {when} en {duration.TotalSeconds:0} s.");

        var notes = new List<ScanNote>();
        if (restored)
        {
            notes.Add(new($"Son los datos del último escaneo ({when}): puede que ahora haya otros aparatos o que alguno ya no esté. " +
                          "Al terminar el escaneo se cambian por los de ahora; mientras tanto, puedes encender los equipos desde aquí " +
                          "(⋯ › Encender)."));
        }
        if (newOnes.Count > 0)
        {
            var names = string.Join(", ", newOnes.Select(d => d.SpokenName));
            var intro = restored
                ? newOnes.Count == 1 ? "En ese escaneo apareció un aparato nuevo" : $"En ese escaneo aparecieron {newOnes.Count} aparatos nuevos"
                : newOnes.Count == 1 ? "Hay un aparato nuevo desde el último escaneo" : $"Hay {newOnes.Count} aparatos nuevos desde el último escaneo";
            notes.Add(new($"{intro}: {names}. Si no sabes qué es, compruébalo.", IsWarning: true));
        }
        if (risky.Count > 0)
        {
            var list = string.Join(", ", risky.Select(r => $"{r.Service.Label} en {r.Device.SpokenName}"));
            notes.Add(new((risky.Count == 1 ? "Hay un servicio que conviene revisar" : $"Hay {risky.Count} servicios que conviene revisar") +
                          $" (sin contraseña o sin cifrar): {list}. Están marcados en amarillo: pasa el ratón por encima o abre su ficha " +
                          "(⋯ › Ficha del aparato) para ver por qué y qué hacer.", IsWarning: true));
        }
        if (memory.IsFirstScan && !restored)
        {
            notes.Add(new("Es la primera vez que se escanea esta red: desde el próximo escaneo, Overhaul te avisará de los aparatos nuevos. " +
                          "Ponles nombre a los que conozcas con el botón ⋯: así los reconocerás, seguirán en la lista cuando estén apagados " +
                          "y podrás encender los PC desde aquí."));
        }
        if (privateMacs > 0)
        {
            notes.Add(new($"{(privateMacs == 1 ? "Un aparato usa" : $"{privateMacs} aparatos usan")} una MAC privada (suelen ser móviles): " +
                          "no se puede saber su marca por ella y, si la cambian, aparecerán como nuevos."));
        }
        Notes = notes;
        ApplyView();
        Notify(nameof(Summary), nameof(HasSummary), nameof(Notes));
        if (restored) return;

        Log.Info($"Red {network.NetworkText}: {MachineInfo.Plural(found.Count, "aparato", "aparatos")} ({MachineInfo.Plural(ping, "responde", "responden")} al ping, " +
                 $"{named} con nombre, {identified} con fabricante, {privateMacs} con MAC privada, {withServices} con servicios, " +
                 $"{MachineInfo.Plural(newOnes.Count, "nuevo", "nuevos")}).");
        foreach (var device in newOnes)
        {
            Log.Warning($"Aparato nuevo en la red: {(device.HasName ? $"«{device.Name}», " : "")}{device.Ip} · {device.Mac} · {device.Vendor}.");
        }
        foreach (var (device, service) in risky)
        {
            Log.Warning($"Conviene revisar {service.Label} en {device.SpokenName}: {service.Warning}");
        }
    }

    /// <summary>Los pings continuos siguen en la fila nueva del mismo aparato; los de los que ya no están, se paran.</summary>
    private static void KeepPingSessions(List<DeviceView> previous, List<DeviceView> current)
    {
        foreach (var old in previous)
        {
            if (old.TakeSession() is not { } session) continue;
            var next = current.FirstOrDefault(d => d.CanPing && (old.Device.Mac.Length > 0
                ? d.Device.Mac.Equals(old.Device.Mac, StringComparison.OrdinalIgnoreCase)
                : d.Device.Address.Equals(old.Device.Address)));
            if (next is not null && next.Device.Address.Equals(session.Address)) next.Adopt(session);
            else session.Stop();
        }
    }

    /// <summary>Apunta quién ha entrado y quién ha salido de la red desde el escaneo anterior.</summary>
    private void RecordChanges(List<DeviceView> previous, List<DeviceView> current, NetworkMemory memory)
    {
        static string Key(DeviceView d) => d.Device.Mac.Length > 0 ? d.Device.Mac.ToUpperInvariant() : d.Ip;
        var before = previous.Where(d => d.IsOnline).GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
        var now = current.Where(d => d.IsOnline).GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
        var time = DateTime.Now.ToString("HH:mm");
        var events = new List<string>();
        foreach (var (key, device) in now.Where(p => !before.ContainsKey(p.Key)))
        {
            events.Add(memory.NewMacs.Contains(key)
                ? $"Aparato nuevo: {device.SpokenName} · {device.Vendor}"
                : $"Se ha conectado {device.SpokenName}");
        }
        foreach (var (_, device) in before.Where(p => !now.ContainsKey(p.Key)))
        {
            events.Add($"Se ha desconectado {device.SpokenName}");
        }
        if (events.Count == 0) return;
        foreach (var text in events) Log.Info($"Red: {text}.");
        Changes = events.Select(text => $"{time} · {text}").Concat(Changes).Take(MaxChanges).ToList();
        Notify(nameof(Changes), nameof(HasChanges));
    }

    public void ClearChanges()
    {
        Changes = [];
        Notify(nameof(Changes), nameof(HasChanges));
    }

    // ---- Vigilar la red ----

    /// <summary>Vuelve a escanear cada pocos minutos, sin ocupar la barra de tareas, y apunta quién entra y quién sale.</summary>
    public bool IsWatching
    {
        get => _isWatching;
        set
        {
            if (_isWatching == value) return;
            _isWatching = value;
            if (value)
            {
                if (_watchTimer is null)
                {
                    _watchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
                    _watchTimer.Tick += WatchTimer_Tick;
                }
                // Si la tabla no es de un escaneo de ahora, se escanea enseguida para tener con qué comparar.
                _nextWatch = _isLive ? DateTime.Now + WatchInterval : DateTime.Now;
                _watchTimer.Start();
                Log.Info($"Vigilando la red: se escanea cada {WatchInterval.TotalMinutes:0} minutos.");
            }
            else
            {
                _watchTimer?.Stop();
                Log.Info("Ya no se vigila la red.");
            }
            Notify(nameof(IsWatching), nameof(WatchText));
            if (value && !_isLive) _ = WatchScanAsync();
        }
    }

    public string WatchText =>
        !_isWatching ? $"Vuelve a escanear cada {WatchInterval.TotalMinutes:0} minutos mientras Overhaul esté abierto y apunta quién entra y quién sale."
        : _scanning ? "Escaneando…"
        : _watchProblem.Length > 0 ? $"{_watchProblem}: se vuelve a probar a las {_nextWatch:HH:mm}."
        : $"Próximo escaneo a las {_nextWatch:HH:mm}. Los que entran y salen aparecen aquí debajo y en el registro.";

    private async void WatchTimer_Tick(object? sender, EventArgs e)
    {
        if (DateTime.Now >= _nextWatch) await WatchScanAsync();
    }

    /// <summary>
    /// Un escaneo en silencio (sin la barra de tareas, que queda libre para otras cosas). Si ya hay uno en marcha, o se
    /// está escribiendo un nombre, se deja para dentro de un minuto; sin red, se vuelve a probar al minuto.
    /// </summary>
    private async Task WatchScanAsync()
    {
        if (_scanning || _all.Any(d => d.IsEditing))
        {
            _nextWatch = DateTime.Now + TimeSpan.FromMinutes(1);
            Notify(nameof(WatchText));
            return;
        }
        var stopwatch = Stopwatch.StartNew();
        var next = WatchInterval;
        _watchProblem = "";
        SetScanning(true);
        try
        {
            LoadNetworks();
            if (SelectedNetwork is not { } network)
            {
                _watchProblem = "No hay ninguna red";
                next = TimeSpan.FromMinutes(1);
                return;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var context = new TaskContext(timeout.Token, new Silent());
            var scan = await Task.Run(() => NetworkScanner.ScanAsync(network, context));
            // Si se está escribiendo un nombre, se espera a que acabe: rehacer la tabla se llevaría lo escrito.
            while (_isWatching && _all.Any(d => d.IsEditing)) await Task.Delay(500);
            // Si se ha dejado de vigilar o se ha cambiado de red, no se apunta nada: los aparatos nuevos quedarían como
            // conocidos sin haberlos enseñado, y el siguiente escaneo ya no avisaría de ellos.
            if (!_isWatching || !Equals(SelectedNetwork, network)) return;
            var (networkId, memory) = await Task.Run(() => Remember(network, scan, stopwatch.Elapsed));
            Show(network, networkId, scan.Devices, memory, DateTime.Now, stopwatch.Elapsed, restored: false);
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido escanear la red al vigilarla: {ex.Message}");
        }
        finally
        {
            _nextWatch = DateTime.Now + next;
            SetScanning(false);
        }
    }

    /// <summary>El progreso de un escaneo en silencio no va a ningún sitio.</summary>
    private sealed class Silent : IProgress<TaskProgress>
    {
        public void Report(TaskProgress value) { }
    }

    // ---- Acciones ----

    /// <summary>Un aparato con nombre que no está en la red: se muestra con sus últimos datos.</summary>
    private static NetworkDevice OfflineDevice(SavedDevice saved) =>
        new(IPAddress.TryParse(saved.LastIp, out var ip) ? ip : IPAddress.None, saved.Mac, null, false, false)
        {
            Vendor = saved.Vendor,
            IsPrivateMac = Vendors.IsPrivate(saved.Mac),
        };

    /// <summary>Guarda el nombre que el usuario le pone a un aparato (vacío = quitárselo).</summary>
    public void Rename(DeviceView device, string name)
    {
        device.IsEditing = false;
        name = name.Trim();
        if (!device.CanRename || _networkId.Length == 0 || name == device.CustomName) return;
        if (!KnownDevices.SetName(_networkId, device.Device.Mac, name)) return;
        device.CustomName = name;
        Log.Info(name.Length > 0
            ? $"Nombre de {device.Ip} ({device.Mac}): «{name}»."
            : $"Quitado el nombre de {device.Ip} ({device.Mac}).");
        if (_sort == DeviceSort.Name || _search.Length > 0) ApplyView();
    }

    /// <summary>Envía la señal de encendido (Wake-on-LAN) a un aparato de la red escaneada. Cómo ha ido se ve en su fila.</summary>
    public void Wake(DeviceView device)
    {
        if (_scanned is not { } network || !device.CanWake) return;
        try
        {
            WakeOnLan.Send(device.Device.Mac, network);
            device.ShowStatus("Señal enviada",
                $"Se ha enviado la señal de encendido a las {DateTime.Now:HH:mm}. Si tiene activado el encendido por red (Wake-on-LAN, " +
                "en la BIOS y en Windows), arrancará en unos segundos: vuelve a escanear dentro de un minuto.");
            Log.Success($"Enviada la señal de encendido a «{device.Name}» ({device.Mac}). Si tiene activado el encendido por red " +
                        "(Wake-on-LAN, en la BIOS y en Windows), arrancará en unos segundos: vuelve a escanear dentro de un minuto.");
        }
        catch (Exception ex)
        {
            device.ShowStatus("No se ha enviado", $"No se ha podido enviar la señal de encendido: {ex.Message}");
            Log.Error($"No se ha podido enviar la señal de encendido a «{device.Name}»", ex);
        }
    }

    /// <summary>El nombre que se le ve en la tabla a una dirección (para el resumen del tráfico), o vacío.</summary>
    public string NameOf(IPAddress address) =>
        _all.FirstOrDefault(d => d.IsOnline && d.Device.Address.Equals(address)) is { HasName: true } device ? device.Name : "";

    // ---- Exportar ----

    /// <summary>Nombre propuesto para el CSV: «aparatos-red-2026-12-15-1032.csv».</summary>
    public static string CsvFileName => $"aparatos-red-{DateTime.Now:yyyy-MM-dd-HHmm}.csv";

    /// <summary>
    /// Guarda en CSV los aparatos que se ven en la tabla, separado por «;» y con BOM, que es como lo abre bien el Excel en
    /// español. Devuelve cuántos ha guardado.
    /// </summary>
    public int ExportCsv(string path)
    {
        var text = new StringBuilder();
        text.AppendLine(CsvRow("Nombre", "Nombre puesto por ti", "IP", "MAC", "Fabricante o modelo", "MAC privada", "Estado",
            "Respuesta (ms)", "Nuevo", "Servicios", "Avisos", "Visto por primera vez", "Visto por última vez", "IP que ha tenido"));
        foreach (var device in Devices)
        {
            var saved = device.Saved;
            text.AppendLine(CsvRow(
                device.HasName ? device.Name : "",
                device.CustomName,
                device.Ip == "—" ? "" : device.Ip,
                device.Mac == "—" ? "" : device.Mac,
                device.Vendor,
                device.IsPrivateMac ? "sí" : "no",
                device.IsOffline ? "Desconectado" : device.IsRestored ? "Conectado en el último escaneo" : "Conectado",
                device.IsOnline && device.Device.PingMs is { } ms ? ms.ToString() : "",
                device.IsNew ? "sí" : "no",
                string.Join(", ", device.Services.Select(s => s.IsWeb ? $"{s.Label} ({s.Url})" : s.Label)),
                string.Join(" | ", device.Services.Where(s => s.HasWarning).Select(s => $"{s.Label}: {s.Warning}")),
                saved is null ? "" : saved.FirstSeen.ToString("yyyy-MM-dd HH:mm"),
                saved is null ? "" : saved.LastSeen.ToString("yyyy-MM-dd HH:mm"),
                string.Join(", ", (saved?.Ips ?? []).Select(i => i.Ip))));
        }
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(true));
        Log.Success($"Aparatos de la red exportados a {path} ({MachineInfo.Plural(Devices.Count, "aparato", "aparatos")}).");
        return Devices.Count;
    }

    private static string CsvRow(params string[] fields) => string.Join(';', fields.Select(CsvField));

    /// <summary>
    /// Entre comillas si hace falta y con un apóstrofo delante si empieza como una fórmula: los nombres los ponen los
    /// propios aparatos, y uno que se llame «=HIPERVINCULO(…)» no debe ejecutarse al abrir el CSV.
    /// </summary>
    private static string CsvField(string value)
    {
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0])) value = "'" + value;
        return value.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
