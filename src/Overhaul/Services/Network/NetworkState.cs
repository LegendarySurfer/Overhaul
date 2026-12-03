using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Overhaul.Services.Network;

/// <summary>Un aparato tal y como se ve en la tabla.</summary>
public sealed record DeviceView(NetworkDevice Device)
{
    public string Name => Device.Name?.Display is { Length: > 0 } name ? name : "Sin nombre";
    public bool HasName => Device.Name?.Display.Length > 0;

    /// <summary>De dónde sale el nombre, para el tooltip.</summary>
    public string NameDetail
    {
        get
        {
            if (Device.IsThisComputer) return "El nombre de este equipo.";
            if (Device.Name is not { } name || name.Display.Length == 0) return "El aparato no da su nombre ni al router ni por NetBIOS.";
            var lines = new List<string>();
            if (name.NetBios.Length > 0) lines.Add($"Nombre del equipo (NetBIOS): {name.NetBios}");
            if (name.Dns.Length > 0) lines.Add($"Nombre en la red (DNS): {name.Dns}");
            return string.Join("\n", lines);
        }
    }

    public string Vendor => Device.Vendor.Length > 0 ? Device.Vendor
        : Device.IsPrivateMac ? "MAC privada"
        : Device.Mac.Length > 0 ? "Desconocido" : "—";

    public bool HasVendor => Device.Vendor.Length > 0;

    public string VendorDetail => Device.IsPrivateMac
        ? "El aparato usa una MAC inventada en lugar de la de fábrica. Lo hacen los móviles y algunos portátiles\n" +
          "(una distinta para cada red, por privacidad) y las máquinas virtuales: no se puede saber la marca."
        : Device.Vendor.Length > 0 ? $"Fabricante de la tarjeta de red, según el registro oficial del IEEE: {Device.Vendor}"
        : "Su MAC no está en el registro oficial de fabricantes.";

    public string Ip => Device.Address.ToString();
    public string Mac => Device.Mac.Length > 0 ? Device.Mac : "—";
    public string Response => Device.PingMs switch
    {
        null => "No responde al ping",
        < 1 => "< 1 ms",
        var ms => $"{ms} ms",
    };
    public bool RespondsToPing => Device.RespondsToPing;
    public string Role => Device.IsThisComputer ? "Este equipo" : Device.IsGateway ? "Router" : "";
    public bool HasRole => Role.Length > 0;

    /// <summary>Icono: este equipo, el router (salida a internet) o un aparato cualquiera.</summary>
    public string Glyph => Device.IsThisComputer ? "" : Device.IsGateway ? "" : "";
}

/// <summary>Estado de la sección Red e IoT › Escáner de red.</summary>
public sealed class NetworkState : INotifyPropertyChanged
{
    public static NetworkState Current { get; } = new();

    private LocalNetwork? _selected;

    private NetworkState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskManager.IsBusy)) Notify(nameof(CanScan));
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

    public LocalNetwork? SelectedNetwork
    {
        get => _selected;
        set
        {
            if (Equals(_selected, value)) return;
            _selected = value;
            Notify();
            Notify(nameof(NetworkText));
            Notify(nameof(CanScan));
        }
    }

    public string NetworkText
    {
        get
        {
            if (SelectedNetwork is not { } network) return "Este equipo no está conectado a ninguna red.";
            var parts = new List<string>
            {
                network.Kind.Length > 0 ? $"{network.Kind} ({network.AdapterName})" : network.AdapterName,
                $"este equipo es {network.Address}",
            };
            if (network.Gateway is { } gateway) parts.Add($"router {gateway}");
            parts.Add($"se revisan {network.HostCount} direcciones ({network.RangeText})");
            var text = string.Join(" · ", parts) + ".";
            return network.IsLimited ? text + " La red es muy grande: solo se revisa la parte de este equipo." : text;
        }
    }

    /// <summary>Busca las redes de este equipo. Se llama al abrir la sección.</summary>
    public void LoadNetworks()
    {
        var previous = SelectedNetwork;
        Networks = NetworkScanner.DetectNetworks();
        SelectedNetwork = Networks.FirstOrDefault(n => previous is not null && n.Address.Equals(previous.Address)) ?? Networks.FirstOrDefault();
        foreach (var name in new[] { nameof(Networks), nameof(HasManyNetworks), nameof(HasNoNetwork), nameof(NetworkText), nameof(CanScan) })
        {
            Notify(name);
        }
    }

    public async Task ScanAsync()
    {
        if (SelectedNetwork is not { } network) return;
        IReadOnlyList<NetworkDevice>? found = null;
        var stopwatch = Stopwatch.StartNew();

        var outcome = await TaskManager.Current.RunAsync("Escanear la red", async context =>
        {
            found = await NetworkScanner.ScanAsync(network, context);
        });
        if (outcome != TaskOutcome.Completed || found is null) return;

        Devices = found.Select(d => new DeviceView(d)).ToList();
        var ping = found.Count(d => d.RespondsToPing);
        var named = Devices.Count(d => d.HasName);
        var identified = Devices.Count(d => d.HasVendor);
        var privateMacs = found.Count(d => d.IsPrivateMac);
        Summary = $"{Plural(found.Count, "aparato encontrado", "aparatos encontrados")} · {ping} responden al ping · {named} con nombre · " +
                  (Vendors.IsLoaded ? $"{identified} con fabricante" : "sin la lista de fabricantes (hace falta internet la primera vez)") +
                  (privateMacs > 0 ? $" · {privateMacs} con MAC privada" : "") +
                  $" · escaneado a las {DateTime.Now:HH:mm} en {stopwatch.Elapsed.TotalSeconds:0} s.";
        Log.Info($"Red {network.Address}/{network.PrefixLength}: {Plural(found.Count, "aparato", "aparatos")} " +
                 $"({ping} responden al ping, {named} con nombre, {identified} con fabricante, {privateMacs} con MAC privada).");
        foreach (var name in new[] { nameof(Devices), nameof(HasDevices), nameof(Summary), nameof(HasSummary) }) Notify(name);
    }

    private static string Plural(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
