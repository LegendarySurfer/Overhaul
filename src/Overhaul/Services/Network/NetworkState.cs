using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace Overhaul.Services.Network;

/// <summary>Un aparato tal y como se ve en la tabla: los encontrados en el escaneo y los que tienen nombre y están apagados.</summary>
public sealed class DeviceView : INotifyPropertyChanged
{
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");

    private readonly SavedDevice? _saved;
    private string _customName;
    private bool _isEditing;
    private string _editText = "";

    public DeviceView(NetworkDevice device, bool isOnline, SavedDevice? saved, bool isNew)
    {
        Device = device;
        IsOnline = isOnline;
        IsNew = isNew;
        _saved = saved;
        _customName = saved?.Name ?? "";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public NetworkDevice Device { get; }
    public bool IsOnline { get; }
    public bool IsOffline => !IsOnline;

    /// <summary>Es la primera vez que aparece en esta red.</summary>
    public bool IsNew { get; }

    // ---- Nombre ----

    /// <summary>El nombre que le ha puesto el usuario.</summary>
    public string CustomName
    {
        get => _customName;
        set
        {
            if (_customName == value) return;
            _customName = value;
            Notify(nameof(CustomName), nameof(HasCustomName), nameof(Name), nameof(HasName), nameof(NameDetail));
        }
    }

    public bool HasCustomName => CustomName.Length > 0;

    /// <summary>El que da el propio aparato; de un aparato apagado, el último que dio.</summary>
    private string DetectedName => Device.Name?.Display is { Length: > 0 } name ? name : IsOffline ? _saved?.DetectedName ?? "" : "";

    public string Name => HasCustomName ? CustomName : DetectedName.Length > 0 ? DetectedName : "Sin nombre";
    public bool HasName => HasCustomName || DetectedName.Length > 0;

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
            else if (Device.Name is { } name)
            {
                if (name.NetBios.Length > 0) lines.Add($"Nombre del equipo (NetBIOS): {name.NetBios}");
                if (name.Announced.Length > 0) lines.Add($"Se anuncia en la red como: {name.Announced}");
                if (name.Dns.Length > 0) lines.Add($"Nombre en la red (DNS): {name.Dns}");
                if (name.Mdns.Length > 0) lines.Add($"Nombre .local (mDNS): {name.Mdns}");
            }
            if (IsOffline && _saved is { } saved)
            {
                if (saved.DetectedName.Length > 0) lines.Add($"Último nombre que dio: {saved.DetectedName}");
                lines.Add($"Visto por última vez el {saved.LastSeen.ToString("d 'de' MMMM 'a las' HH:mm", Spanish)}, con la IP {saved.LastIp}.");
            }
            if (IsOnline && !Device.IsThisComputer && Device.Name?.Display is not { Length: > 0 })
            {
                lines.Add("El aparato no da su nombre ni al router, ni por NetBIOS, ni por mDNS.");
            }
            if (CanRename) lines.Add(HasCustomName ? "Cámbialo con el botón ⋯ de la derecha." : "Ponle un nombre con el botón ⋯ de la derecha.");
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

    public string Vendor => Device.Vendor.Length > 0 ? Device.Vendor
        : Device.IsPrivateMac ? "MAC privada"
        : Device.Mac.Length > 0 ? "Fabricante desconocido" : "—";

    public bool HasVendor => Device.Vendor.Length > 0;
    public bool IsPrivateMac => Device.IsPrivateMac;

    public string VendorDetail => Device.IsPrivateMac
        ? "El aparato usa una MAC inventada en lugar de la de fábrica, así que no se puede saber la marca.\n" +
          "Lo hacen los móviles y algunos portátiles (una distinta para cada red, por privacidad) y las máquinas virtuales.\n" +
          "Si la cambia, aparecerá como aparato nuevo. En el móvil se puede desactivar solo para tu red («MAC del dispositivo»)."
        : Device.Vendor.Length > 0 ? $"Fabricante de la tarjeta de red, según el registro oficial del IEEE: {Device.Vendor}"
        : Device.Mac.Length > 0 ? "Su MAC no está en el registro oficial de fabricantes (o la lista aún no se ha descargado)."
        : "No se conoce su MAC.";

    // ---- Dirección y respuesta ----

    public string Ip => Device.Address.Equals(IPAddress.None) ? "—" : Device.Address.ToString();
    public string Mac => Device.Mac.Length > 0 ? Device.Mac : "—";

    public string Response => IsOffline ? "Desconectado" : Device.PingMs switch
    {
        null => "Sin ping",
        < 1 => "< 1 ms",
        var ms => $"{ms} ms",
    };

    public string ResponseDetail => IsOffline
        ? "No está en la red ahora mismo: apagado, dormido o fuera de casa. Si es un PC, puedes encenderlo con «Encender»."
        : Device.PingMs is null
            ? "No responde al ping, pero está conectado: ha contestado cuando la red ha preguntado por su dirección (ARP).\n" +
              "Suele ser un PC con el cortafuegos de Windows."
            : $"Responde al ping en {Response}.";

    public bool RespondsToPing => IsOnline && Device.RespondsToPing;
    public string Role => Device.IsThisComputer ? "Este equipo" : Device.IsGateway ? "Router" : "";
    public bool HasRole => Role.Length > 0;

    /// <summary>Icono: este equipo, el router (salida a internet) o un aparato cualquiera.</summary>
    public string Glyph => Device.IsThisComputer ? "" : Device.IsGateway ? "" : "";

    // ---- Novedad ----

    public string NewDetail => _saved is { } saved
        ? $"Es la primera vez que aparece en esta red (hoy a las {saved.FirstSeen:HH:mm}).\nSi no lo conoces, compruébalo: puede ser un aparato que no es tuyo."
        : "Es la primera vez que aparece en esta red.";

    // ---- Servicios y acciones ----

    public IReadOnlyList<DeviceService> Services => Device.Services;
    public bool HasServices => Services.Count > 0;

    /// <summary>Solo los apagados: a uno encendido no hace falta despertarlo.</summary>
    public bool CanWake => IsOffline && Device.Mac.Length > 0;

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>Estado de la sección Red e IoT › Escáner de red.</summary>
public sealed class NetworkState : INotifyPropertyChanged
{
    public static NetworkState Current { get; } = new();

    private LocalNetwork? _selected;
    private string _whyNoNetwork = "";

    /// <summary>La red del último escaneo y cómo se reconoce (para guardar los nombres y encender equipos).</summary>
    private LocalNetwork? _scanned;
    private string _networkId = "";

    private NetworkState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskManager.IsBusy)) Notify(nameof(CanScan));
        };
        // Otra Wi-Fi, un cable, una VPN…: se vuelve a mirar a qué redes está conectado el equipo (llega en el hilo de la ventana).
        NetworkStatus.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NetworkStatus.State)) LoadNetworks();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<LocalNetwork> Networks { get; private set; } = [];
    public bool HasManyNetworks => Networks.Count > 1;
    public bool HasNoNetwork => Networks.Count == 0;
    public IReadOnlyList<DeviceView> Devices { get; private set; } = [];
    public bool HasDevices => Devices.Count > 0;
    public string Summary { get; private set; } = "";
    public bool HasSummary => Summary.Length > 0;
    public bool CanScan => SelectedNetwork is not null && TaskManager.Current.IsIdle;

    /// <summary>Avisos bajo el resumen: aparatos nuevos, primer escaneo de la red, MAC privadas.</summary>
    public IReadOnlyList<string> Notes { get; private set; } = [];

    public LocalNetwork? SelectedNetwork
    {
        get => _selected;
        set
        {
            if (Equals(_selected, value)) return;
            _selected = value;
            Notify(nameof(SelectedNetwork), nameof(NetworkText), nameof(CanScan));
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
        Notify(nameof(Networks), nameof(HasManyNetworks), nameof(HasNoNetwork), nameof(SelectedNetwork), nameof(NetworkText), nameof(CanScan));
    }

    public async Task ScanAsync()
    {
        // Por si ha cambiado la red desde que se abrió la sección: si no, se recorrería la de antes.
        LoadNetworks();
        if (SelectedNetwork is not { } network) return;
        NetworkScan? scan = null;
        NetworkMemory? memory = null;
        var networkId = "";
        var stopwatch = Stopwatch.StartNew();

        var outcome = await TaskManager.Current.RunAsync("Escanear la red", async context =>
        {
            scan = await NetworkScanner.ScanAsync(network, context);
            // La red se reconoce por la MAC de su router; sin router, por su rango de direcciones.
            networkId = scan.RouterMac.Length > 0 ? $"router {scan.RouterMac}" : $"red {network.NetworkText}";
            var description = $"{(network.Kind.Length > 0 ? network.Kind : network.AdapterName)} · {network.NetworkText}";
            memory = KnownDevices.Remember(networkId, description, scan.Devices);
        });
        if (outcome != TaskOutcome.Completed || scan is null || memory is null) return;

        _scanned = network;
        _networkId = networkId;
        var found = scan.Devices;
        var online = found.Select(d => new DeviceView(d, true, memory.Devices.GetValueOrDefault(d.Mac), memory.NewMacs.Contains(d.Mac)));
        var offline = memory.Offline.Select(saved => new DeviceView(OfflineDevice(saved), false, saved, false));
        Devices = online.Concat(offline).ToList();

        var ping = found.Count(d => d.RespondsToPing);
        var named = Devices.Count(d => d.IsOnline && d.HasName);
        var identified = found.Count(d => d.Vendor.Length > 0);
        var privateMacs = found.Count(d => d.IsPrivateMac);
        var withServices = found.Count(d => d.Services.Count > 0);
        var newOnes = Devices.Where(d => d.IsNew).ToList();
        var parts = new List<string>
        {
            Plural(found.Count, "aparato encontrado", "aparatos encontrados"),
            Plural(ping, "responde al ping", "responden al ping"),
            $"{named} con nombre",
            VendorsText(identified),
            $"{withServices} con servicios",
        };
        if (newOnes.Count > 0) parts.Add(Plural(newOnes.Count, "nuevo", "nuevos"));
        if (memory.Offline.Count > 0) parts.Add(Plural(memory.Offline.Count, "apagado o desconectado", "apagados o desconectados"));
        Summary = string.Join(" · ", parts) + $" · escaneado a las {DateTime.Now:HH:mm} en {stopwatch.Elapsed.TotalSeconds:0} s.";

        var notes = new List<string>();
        if (newOnes.Count > 0)
        {
            var names = string.Join(", ", newOnes.Select(d => d.HasName ? $"{d.Name} ({d.Ip})" : d.Ip));
            notes.Add($"{(newOnes.Count == 1 ? "Hay un aparato nuevo" : $"Hay {newOnes.Count} aparatos nuevos")} desde el último escaneo: {names}. " +
                      "Si no sabes qué es, compruébalo.");
        }
        if (memory.IsFirstScan)
        {
            notes.Add("Es la primera vez que se escanea esta red: desde el próximo escaneo, Overhaul te avisará de los aparatos nuevos.");
        }
        if (privateMacs > 0)
        {
            notes.Add($"{(privateMacs == 1 ? "Un aparato usa" : $"{privateMacs} aparatos usan")} una MAC privada (suelen ser móviles): " +
                      "no se puede saber su marca y, si la cambian, aparecerán como nuevos.");
        }
        Notes = notes;

        Log.Info($"Red {network.NetworkText}: {Plural(found.Count, "aparato", "aparatos")} ({Plural(ping, "responde", "responden")} al ping, " +
                 $"{named} con nombre, {identified} con fabricante, {privateMacs} con MAC privada, {withServices} con servicios, " +
                 $"{Plural(newOnes.Count, "nuevo", "nuevos")}).");
        foreach (var device in newOnes)
        {
            Log.Warning($"Aparato nuevo en la red: {(device.HasName ? $"«{device.Name}», " : "")}{device.Ip} · {device.Mac} · {device.Vendor}.");
        }
        Notify(nameof(Devices), nameof(HasDevices), nameof(Summary), nameof(HasSummary), nameof(Notes));
    }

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
    }

    /// <summary>Envía la señal de encendido (Wake-on-LAN) a un aparato de la red escaneada.</summary>
    public void Wake(DeviceView device)
    {
        if (_scanned is not { } network || !device.CanWake) return;
        try
        {
            WakeOnLan.Send(device.Device.Mac, network);
            Log.Success($"Enviada la señal de encendido a «{device.Name}» ({device.Mac}). Si tiene activado el encendido por red " +
                        "(Wake-on-LAN, en la BIOS y en Windows), arrancará en unos segundos: vuelve a escanear dentro de un minuto.");
        }
        catch (Exception ex)
        {
            Log.Error($"No se ha podido enviar la señal de encendido a «{device.Name}»", ex);
        }
    }

    /// <summary>Lo que se sabe de los fabricantes, o por qué no hay lista (sin internet no es lo mismo que si el IEEE no responde).</summary>
    private static string VendorsText(int identified) =>
        Vendors.IsLoaded ? $"{identified} con fabricante"
        : Vendors.IsDownloading ? "la lista de fabricantes aún se está descargando (saldrán en el próximo escaneo)"
        : NetworkStatus.Current.HasInternet ? "sin la lista de fabricantes (no se ha podido descargar del IEEE; se volverá a probar mañana)"
        : "sin la lista de fabricantes (hace falta internet la primera vez)";

    private static string Plural(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
