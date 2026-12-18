using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace Overhaul.Services.Serial;

/// <summary>Estado de la sección Red e IoT › Placas USB: las placas conectadas y los puertos serie del equipo.</summary>
public sealed class BoardsState : INotifyPropertyChanged
{
    public static BoardsState Current { get; } = new();

    private bool _refreshing;
    private bool _refreshAgain;
    private bool _loaded;

    // Al enchufar una placa llegan varios avisos seguidos: se espera un momento y se busca una sola vez.
    private readonly DispatcherTimer _devicesChanged;

    private BoardsState()
    {
        _devicesChanged = new DispatcherTimer(DispatcherPriority.Background, Application.Current.Dispatcher) { Interval = TimeSpan.FromSeconds(1.2) };
        _devicesChanged.Tick += async (_, _) =>
        {
            _devicesChanged.Stop();
            await RefreshAsync();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>La pestaña Placas USB está a la vista (solo entonces se buscan placas a cada cambio).</summary>
    public bool IsShown { get; set; }

    /// <summary>
    /// Windows avisa de que se ha conectado o quitado algo (MainWindow.DevicesChanged). Se busca si se ve la pestaña o si
    /// el monitor serie espera a que vuelva su placa, esté o no a la vista: así reconecta enseguida y no se pierde el
    /// arranque de la placa.
    /// </summary>
    public void OnDevicesChanged()
    {
        if (!IsShown && !SerialMonitor.Current.IsWaitingForPort) return;
        _devicesChanged.Stop();
        _devicesChanged.Start();
    }

    public IReadOnlyList<UsbBoard> Boards { get; private set; } = [];
    public IReadOnlyList<SerialPortInfo> Ports { get; private set; } = [];
    public bool IsLoading { get; private set; }
    public bool IsIdle => !IsLoading;
    public bool HasBoards => Boards.Count > 0;

    /// <summary>Ya se ha buscado y no hay ninguna placa.</summary>
    public bool IsEmpty => _loaded && Boards.Count == 0;

    /// <summary>Lo que dice el selector de puerto cuando no tiene ninguno elegido.</summary>
    public string PortPlaceholder => !_loaded ? (IsLoading ? "Buscando puertos…" : "Pulsa «Buscar placas»") : Ports.Count == 0 ? "No hay ningún puerto" : "Elige el puerto…";

    /// <summary>Al abrir la pestaña no se busca nada: se pulsa «Buscar placas» (o se enchufa una con la pestaña a la vista).</summary>
    public string SearchText => _loaded ? "Buscar otra vez" : "Buscar placas";

    public string SummaryText
    {
        get
        {
            if (!_loaded)
                return IsLoading ? "Buscando placas…" : "Pulsa «Buscar placas» para ver las que hay conectadas. Si enchufas una con esta pestaña abierta, aparece sola.";
            var ready = Boards.Count(b => b.State == BoardState.Ready);
            var problems = Boards.Count(b => b.HasProblem);
            if (Boards.Count == 0) return "Ninguna placa conectada.";
            var parts = new List<string> { ready == 1 ? "1 placa lista" : $"{ready} placas listas" };
            if (problems > 0) parts.Add(problems == 1 ? "1 sin driver" : $"{problems} sin driver");
            var loading = Boards.Count(b => b.State == BoardState.Bootloader);
            if (loading > 0) parts.Add(loading == 1 ? "1 en modo de carga" : $"{loading} en modo de carga");
            return string.Join(" · ", parts) + ". Se actualiza sola al enchufar o desenchufar una placa.";
        }
    }

    /// <summary>Vuelve a buscar. Si ya se está buscando, se repite al terminar (al enchufar llegan varios avisos seguidos).</summary>
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }
        _refreshing = true;
        IsLoading = true;
        Notify(nameof(IsLoading), nameof(IsIdle), nameof(SummaryText), nameof(PortPlaceholder));
        try
        {
            do
            {
                _refreshAgain = false;
                var previous = _loaded ? Boards : null;
                var (boards, ports) = await Task.Run(UsbBoards.Read);
                Boards = boards;
                Ports = ports;
                _loaded = true;
                if (previous is not null) LogChanges(previous, boards);
                else foreach (var board in boards.Where(b => b.HasProblem)) LogProblem(board);
                Notify(nameof(Boards), nameof(Ports), nameof(HasBoards), nameof(IsEmpty), nameof(SummaryText), nameof(PortPlaceholder), nameof(SearchText));
                await SerialMonitor.Current.OnPortsChangedAsync(ports);
            } while (_refreshAgain);
        }
        catch (Exception ex)
        {
            Log.Error("No se han podido buscar las placas USB", ex);
        }
        finally
        {
            _refreshing = false;
            IsLoading = false;
            Notify(nameof(IsLoading), nameof(IsIdle));
        }
    }

    private static string KeyOf(UsbBoard board) => $"{board.UsbId}|{board.Port}|{board.State}|{board.WindowsName}";

    private static void LogChanges(IReadOnlyList<UsbBoard> before, IReadOnlyList<UsbBoard> after)
    {
        var old = before.Select(KeyOf).ToHashSet();
        var now = after.Select(KeyOf).ToHashSet();
        foreach (var board in after.Where(b => !old.Contains(KeyOf(b))))
        {
            if (board.HasProblem) LogProblem(board);
            else Log.Info($"Placa conectada: {board.Title}{(board.HasPort ? $" en {board.Port}" : "")} ({board.WindowsName}).");
        }
        foreach (var board in before.Where(b => !now.Contains(KeyOf(b))))
        {
            Log.Info($"Placa desconectada: {board.Title}{(board.HasPort ? $" ({board.Port})" : "")}.");
        }
    }

    private static void LogProblem(UsbBoard board) =>
        Log.Warning($"{board.Title} ({board.WindowsName}): {board.StateText.ToLowerInvariant()}. {board.Advice}");

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
