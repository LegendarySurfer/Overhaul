using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows.Threading;
using Windows.Networking.Connectivity;
using WinRtNetwork = Windows.Networking.Connectivity.NetworkInformation;

namespace Overhaul.Services;

/// <summary>Cómo está la conexión: Checking solo al abrir Overhaul, hasta la primera comprobación.</summary>
public enum ConnectionState { Checking, Online, NoInternet, Offline }

public enum ConnectionKind { None, Ethernet, WiFi, Mobile, Other }

/// <summary>
/// Si el equipo tiene red e internet, y por dónde (cable, Wi-Fi o datos móviles), para el indicador de la barra inferior
/// y para desactivar lo que necesita internet. Se fía de lo que sabe Windows (el mismo dato que el icono de red de la
/// barra de tareas) y, si Windows dice que no hay internet, lo comprueba descargando su página de prueba: en algunas
/// redes (con proxy, por ejemplo) Windows se equivoca. Se vuelve a mirar cuando cambia la red y cada 30 segundos.
/// </summary>
public sealed class NetworkStatus : INotifyPropertyChanged
{
    public static NetworkStatus Current { get; } = new();

    /// <summary>La página con la que Windows comprueba si hay internet: devuelve siempre este texto.</summary>
    private const string ProbeUrl = "http://www.msftconnecttest.com/connecttest.txt";
    private const string ProbeText = "Microsoft Connect Test";

    /// <summary>Sin seguir redirecciones: una red con portal de acceso (hoteles, Wi-Fi públicas) redirige a su página.</summary>
    private static readonly HttpClient Probe = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };

    private static readonly string[] VirtualAdapters =
        ["Hyper-V", "Virtual", "VMware", "VirtualBox", "Loopback", "TAP-", "WireGuard", "Tunnel", "Pseudo"];

    private DispatcherTimer? _poll;
    private DispatcherTimer? _changed;
    private bool _checking;
    private bool _checkAgain;

    private NetworkStatus() { }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Ha cambiado la conexión de verdad (otra red, otro adaptador, se ha ido o ha vuelto internet). No salta porque cambie
    /// la cobertura de la Wi-Fi, como sí hacen los avisos de las propiedades.
    /// </summary>
    public event EventHandler? ConnectionChanged;

    public ConnectionState State { get; private set; } = ConnectionState.Checking;
    public ConnectionKind Kind { get; private set; }

    /// <summary>El nombre de la Wi-Fi (o del perfil de red), o vacío.</summary>
    public string NetworkName { get; private set; } = "";

    /// <summary>Las rayas de cobertura de la Wi-Fi o de los datos móviles (0–5), o null si no se sabe.</summary>
    public int? SignalBars { get; private set; }

    /// <summary>La red pide iniciar sesión en una página antes de dar internet (hoteles, Wi-Fi públicas).</summary>
    public bool NeedsSignIn { get; private set; }

    /// <summary>Si se puede usar internet. Mientras se hace la primera comprobación se da por hecho que sí.</summary>
    public bool HasInternet => State is ConnectionState.Online or ConnectionState.Checking;

    public string Text => State switch
    {
        ConnectionState.Online => "Internet",
        ConnectionState.NoInternet => "Sin internet",
        ConnectionState.Offline => "Sin red",
        _ => "Comprobando…",
    };

    public string Glyph => (State, Kind) switch
    {
        (ConnectionState.Offline, _) => "",
        (ConnectionState.Checking, _) => "",
        (ConnectionState.NoInternet, ConnectionKind.WiFi) => "",
        (ConnectionState.NoInternet, _) => "",
        (_, ConnectionKind.WiFi) => "",
        (_, ConnectionKind.Ethernet) => "",
        (_, ConnectionKind.Mobile) => "",
        _ => "",
    };

    /// <summary>Por dónde está conectado: «por cable», «por Wi-Fi («Casa», cobertura 4 de 5)»…</summary>
    private string Via => Kind switch
    {
        ConnectionKind.WiFi => "por Wi-Fi" + Describe(NetworkName, SignalBars),
        ConnectionKind.Mobile => "por datos móviles" + Describe(NetworkName, SignalBars),
        ConnectionKind.Ethernet => "por cable",
        _ => "",
    };

    /// <summary>Explicación para el indicador y el aviso de las secciones.</summary>
    public string Detail => State switch
    {
        ConnectionState.Online => $"Conectado a internet{(Via.Length > 0 ? " " + Via : "")}.",
        ConnectionState.NoInternet =>
            $"Conectado a la red{(Via.Length > 0 ? " " + Via : "")}, pero sin acceso a internet." +
            (NeedsSignIn ? " Esta red pide iniciar sesión: pulsa en el indicador para abrir su página." : "") +
            " Lo que descarga algo (aplicaciones, actualizaciones, Ventoy, ISOs…) no funcionará hasta que vuelva.",
        ConnectionState.Offline =>
            "No hay ningún cable de red ni Wi-Fi conectado. Lo que descarga algo (aplicaciones, actualizaciones, Ventoy, ISOs…) " +
            "no funcionará hasta que te conectes.",
        _ => "Comprobando la conexión a internet…",
    };

    public string ToolTip => Detail + (NeedsSignIn ? "" : " Pulsa para abrir la configuración de red de Windows.");

    /// <summary>Empieza a vigilar la red. Se llama una vez desde el hilo de la interfaz.</summary>
    public void Start(Dispatcher dispatcher)
    {
        if (_poll is not null) return;
        _poll = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, async (_, _) => await CheckAsync(), dispatcher);
        // Al cambiar de red llegan varios avisos seguidos y Windows tarda un poco en saber si hay internet.
        _changed = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, async (_, _) =>
        {
            _changed!.Stop();
            await CheckAsync();
        }, dispatcher) { IsEnabled = false };
        try
        {
            WinRtNetwork.NetworkStatusChanged += _ => dispatcher.InvokeAsync(() =>
            {
                _changed.Stop();
                _changed.Start();
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"No se pueden recibir los avisos de cambio de red de Windows: {ex.Message}");
        }
        _ = CheckAsync();
    }

    /// <summary>Abre lo que más ayuda: la página de inicio de sesión de la red si la pide, o la configuración de red.</summary>
    public void OpenSettings()
    {
        try
        {
            WindowPin.LetOthersInFront();
            if (NeedsSignIn) Explorer.OpenUrl("http://www.msftconnecttest.com/redirect");
            else Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir la configuración de red: {ex.Message}");
        }
    }

    /// <summary>Vuelve a mirar la conexión (en segundo plano) y avisa si ha cambiado. Si ya se está mirando, se repite al acabar.</summary>
    public async Task CheckAsync()
    {
        if (_checking)
        {
            _checkAgain = true;
            return;
        }
        _checking = true;
        try
        {
            do
            {
                _checkAgain = false;
                Apply(await Task.Run(ReadAsync));
            } while (_checkAgain);
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido comprobar la conexión: {ex.Message}");
        }
        finally
        {
            _checking = false;
        }
    }

    // ---- Comprobación ----

    private sealed record Snapshot(ConnectionState State, ConnectionKind Kind, string Name, int? Bars, bool NeedsSignIn);

    private static async Task<Snapshot> ReadAsync()
    {
        ConnectionProfile? internet = null;
        var level = NetworkConnectivityLevel.None;
        try
        {
            internet = WinRtNetwork.GetInternetConnectionProfile();
            level = internet?.GetNetworkConnectivityLevel() ?? NetworkConnectivityLevel.None;
        }
        catch (Exception ex)
        {
            Log.Debug($"Windows no ha dicho cómo está la conexión: {ex.Message}");
        }

        // El adaptador que cuenta: el que Windows usa para internet o, si no, el primero conectado (mejor si tiene router).
        var adapters = NetworkInterface.GetAllNetworkInterfaces().Where(IsRealConnection)
            .OrderByDescending(HasGateway).ToList();
        var adapter = internet?.NetworkAdapter?.NetworkAdapterId is { } id
            ? adapters.FirstOrDefault(n => Guid.TryParse(n.Id, out var g) && g == id) ?? adapters.FirstOrDefault()
            : adapters.FirstOrDefault();
        var profile = adapter is null || SameAdapter(adapter, internet) ? internet : ProfileOf(adapter) ?? internet;

        var kind = adapter?.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Wireless80211 => ConnectionKind.WiFi,
            NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => ConnectionKind.Mobile,
            null => ConnectionKind.None,
            _ => ConnectionKind.Ethernet,
        };
        var name = "";
        int? bars = null;
        try
        {
            if (profile?.IsWlanConnectionProfile == true)
            {
                kind = ConnectionKind.WiFi;
                // El nombre de la Wi-Fi puede pedir permiso de ubicación: si no lo da, vale el del perfil (casi siempre el mismo).
                name = SafeSsid(profile) is { Length: > 0 } ssid ? ssid : profile.ProfileName ?? "";
            }
            else if (profile?.IsWwanConnectionProfile == true)
            {
                kind = ConnectionKind.Mobile;
                name = profile.ProfileName ?? "";
            }
            if (kind is ConnectionKind.WiFi or ConnectionKind.Mobile && profile?.GetSignalBars() is { } signal) bars = signal;
        }
        catch (Exception ex)
        {
            Log.Debug($"No se han podido leer los datos de la red: {ex.Message}");
        }

#if DEBUG
        // Para probar la interfaz sin desconectar el equipo: OVERHAUL_SIMULAR_RED=sin-red, sin-internet o portal.
        switch (Environment.GetEnvironmentVariable("OVERHAUL_SIMULAR_RED"))
        {
            case "sin-red": return new(ConnectionState.Offline, ConnectionKind.None, "", null, false);
            case "sin-internet": return new(ConnectionState.NoInternet, kind, name, bars, false);
            case "portal": return new(ConnectionState.NoInternet, ConnectionKind.WiFi, "Wi-Fi del hotel", 3, true);
        }
#endif
        if (level == NetworkConnectivityLevel.InternetAccess) return new(ConnectionState.Online, Fallback(kind), name, bars, false);

        // Windows dice que no hay internet: se comprueba (a veces se equivoca) antes de darlo por hecho.
        var (online, signIn) = await ProbeAsync();
        if (online) return new(ConnectionState.Online, Fallback(kind), name, bars, false);
        signIn |= level == NetworkConnectivityLevel.ConstrainedInternetAccess;
        return adapter is not null
            ? new(ConnectionState.NoInternet, kind, name, bars, signIn)
            : new(ConnectionState.Offline, ConnectionKind.None, "", null, false);
    }

    /// <summary>Hay internet si la página de prueba de Microsoft llega tal cual; si redirige, la red pide iniciar sesión.</summary>
    private static async Task<(bool Online, bool NeedsSignIn)> ProbeAsync()
    {
        try
        {
            using var response = await Probe.GetAsync(ProbeUrl);
            if ((int)response.StatusCode is >= 300 and < 400) return (false, true);
            if (!response.IsSuccessStatusCode) return (false, false);
            var text = await response.Content.ReadAsStringAsync();
            return text.StartsWith(ProbeText, StringComparison.Ordinal) ? (true, false) : (false, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or SocketException)
        {
            return (false, false);
        }
    }

    /// <summary>Un adaptador de verdad (cable, Wi-Fi o datos móviles) que está conectado. Los virtuales no cuentan.</summary>
    private static bool IsRealConnection(NetworkInterface adapter) =>
        adapter.OperationalStatus == OperationalStatus.Up &&
        adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or
            NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Wireless80211 or
            NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 &&
        !VirtualAdapters.Any(word => adapter.Description.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>Si tiene puerta de enlace (un router): sin ella está enchufado pero no conectado a ninguna red útil.</summary>
    private static bool HasGateway(NetworkInterface adapter)
    {
        try
        {
            return adapter.GetIPProperties().GatewayAddresses.Any(g =>
                !g.Address.Equals(System.Net.IPAddress.Any) && !g.Address.Equals(System.Net.IPAddress.IPv6Any));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    private static bool SameAdapter(NetworkInterface adapter, ConnectionProfile? profile) =>
        Guid.TryParse(adapter.Id, out var id) && profile?.NetworkAdapter?.NetworkAdapterId == id;

    /// <summary>
    /// El perfil de la red a la que está conectado ahora el adaptador. Windows guarda también los de las redes a las que se
    /// conectó antes con el mismo adaptador: esos no cuentan.
    /// </summary>
    private static ConnectionProfile? ProfileOf(NetworkInterface adapter)
    {
        try
        {
            return WinRtNetwork.GetConnectionProfiles().FirstOrDefault(p =>
                SameAdapter(adapter, p) && p.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? SafeSsid(ConnectionProfile profile)
    {
        try
        {
            return profile.WlanConnectionProfileDetails?.GetConnectedSsid();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Si no se ha reconocido el adaptador (una conexión poco habitual), se cuenta como «otra».</summary>
    private static ConnectionKind Fallback(ConnectionKind kind) =>
        kind == ConnectionKind.None ? ConnectionKind.Other : kind;

    private static string Describe(string name, int? bars)
    {
        var parts = new List<string>();
        if (name.Length > 0) parts.Add($"«{name}»");
        if (bars is { } b) parts.Add($"cobertura {b} de 5");
        return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
    }

    // ---- Cambios ----

    private void Apply(Snapshot now)
    {
        var before = State;
        var hadInternet = HasInternet;
        var changed = now.State != State || now.Kind != Kind || now.Name != NetworkName || now.NeedsSignIn != NeedsSignIn;
        var barsChanged = now.Bars != SignalBars;
        if (!changed && !barsChanged) return;

        State = now.State;
        Kind = now.Kind;
        NetworkName = now.Name;
        SignalBars = now.Bars;
        NeedsSignIn = now.NeedsSignIn;
        foreach (var property in new[] { nameof(State), nameof(Kind), nameof(NetworkName), nameof(SignalBars), nameof(NeedsSignIn),
                     nameof(Text), nameof(Glyph), nameof(Detail), nameof(ToolTip) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
        // Solo cuando cambia de verdad: quien lo escucha (los botones que necesitan internet, Preparar USB…) no tiene que
        // rehacer nada porque cambie la cobertura.
        if (HasInternet != hadInternet) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasInternet)));

        // Al registro solo van los cambios de verdad (no los de cobertura).
        if (!changed) return;
        ConnectionChanged?.Invoke(this, EventArgs.Empty);
        if (before == ConnectionState.Checking) Log.Info($"Red: {Detail}");
        else if (State == ConnectionState.Online && before != ConnectionState.Online) Log.Success($"Vuelve a haber internet: {Detail}");
        else if (State != ConnectionState.Online) Log.Warning($"Red: {Detail}");
        else Log.Info($"Red: {Detail}");
    }
}
