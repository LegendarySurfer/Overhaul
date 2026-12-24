using System.ComponentModel;
using System.IO;
using System.Windows.Threading;

namespace Overhaul.Services.Network;

/// <summary>Un aparato en el resumen del tráfico: quién es y con quién ha hablado.</summary>
public sealed record TrafficRow(string Title, string Detail, IReadOnlyList<string> Peers);

/// <summary>Estado de la sección Red e IoT › Diagnóstico: la prueba de conexión y la captura del tráfico.</summary>
public sealed class DiagnosticsState : INotifyPropertyChanged
{
    public static DiagnosticsState Current { get; } = new();

    private DispatcherTimer? _clock;
    private DateTime _captureStarted;
    private bool _isStarting;

    private DiagnosticsState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.RunningLanes))
            {
                Notify(nameof(CanTest), nameof(CanStartCapture), nameof(CanStopCapture), nameof(CanToggleCapture));
            }
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // ---- Prueba de conexión ----

    public ConnectionReport? Report { get; private set; }
    public bool HasReport => Report is not null;
    public bool CanTest => TaskManager.Current.IsIdle;

    public string ReportTime => Report is { } report ? $"Prueba hecha {Network.DeviceView.When(report.At)}." : "";

    public async Task TestAsync()
    {
        var state = NetworkState.Current;
        state.LoadNetworks();
        if (state.SelectedNetwork is not { } network)
        {
            Report = new ConnectionReport([], state.NetworkText, true, DateTime.Now);
            Notify(nameof(Report), nameof(HasReport), nameof(ReportTime));
            return;
        }
        ConnectionReport? result = null;
        var outcome = await TaskManager.Current.RunAsync("Probar la conexión", async context =>
        {
            result = await ConnectionTest.RunAsync(network, context);
        });
        if (outcome != TaskOutcome.Completed || result is null) return;
        Report = result;
        Notify(nameof(Report), nameof(HasReport), nameof(ReportTime));
    }

    // ---- Capturar el tráfico ----

    public bool IsAdministrator { get; } = Elevation.IsAdministrator();
    public bool IsCapturing => TrafficCapture.IsRunning;
    public bool CanStartCapture => IsAdministrator && TrafficCapture.IsAvailable && !IsCapturing && !_isStarting && TaskManager.Current.IsIdle;
    /// <summary>
    /// Parar y guardar la captura no choca con las comprobaciones de Inicio (no usa nada de lo suyo): así no hay que
    /// esperar a que terminen para pararla. Con una tarea de las de siempre (o el chequeo del equipo) sí espera.
    /// </summary>
    private static readonly TaskLane SaveCaptureLane = new("guardar-captura", TaskUses.None);

    public bool CanStopCapture => IsCapturing && TaskManager.Current.CanStart(SaveCaptureLane);
    public bool CanToggleCapture => IsCapturing ? CanStopCapture : CanStartCapture;
    public string CaptureButtonText => IsCapturing ? "Parar y guardar…" : "Empezar a capturar";

    /// <summary>Por qué no se puede capturar (sin permisos de administrador, Windows sin pktmon), o vacío.</summary>
    public string CaptureBlocker =>
        !IsAdministrator ? "Para capturar el tráfico hace falta abrir Overhaul como administrador."
        : !TrafficCapture.IsAvailable ? "Este Windows no tiene pktmon (hace falta Windows 10 de mayo de 2020 o posterior): no se puede capturar el tráfico."
        : "";

    public bool HasCaptureBlocker => CaptureBlocker.Length > 0;

    public string CaptureStatus { get; private set; } = "";
    public bool HasCaptureStatus => CaptureStatus.Length > 0;

    /// <summary>El resumen de la última captura: con quién ha hablado cada aparato.</summary>
    public IReadOnlyList<TrafficRow> Traffic { get; private set; } = [];
    public bool HasTraffic => Traffic.Count > 0;

    /// <summary>Dónde se guardó la última captura (para abrir su carpeta).</summary>
    public string SavedCapture { get; private set; } = "";
    public bool HasSavedCapture => SavedCapture.Length > 0;

    public static string CaptureFileName => $"trafico-{DateTime.Now:yyyy-MM-dd-HHmm}.pcapng";

    public async Task StartCaptureAsync()
    {
        if (!CanStartCapture) return;
        _isStarting = true;
        NotifyCapture();
        try
        {
            await TrafficCapture.StartAsync(CancellationToken.None);
            _captureStarted = DateTime.Now;
            _clock ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => ShowElapsed(), Dispatcher.CurrentDispatcher);
            _clock.Start();
            ShowElapsed();
        }
        catch (Exception ex)
        {
            CaptureStatus = $"No se ha podido empezar a capturar: {ex.Message}";
            Log.Warning(CaptureStatus);
        }
        finally
        {
            _isStarting = false;
            NotifyCapture();
        }
    }

    private void ShowElapsed()
    {
        var elapsed = DateTime.Now - _captureStarted;
        CaptureStatus = $"Capturando desde hace {(elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes} min {elapsed.Seconds} s" : $"{elapsed.Seconds} s")}. " +
                        "Haz lo que quieras estudiar (abrir una app, encender un aparato…) y luego pulsa «Parar y guardar».";
        Notify(nameof(CaptureStatus), nameof(HasCaptureStatus));
    }

    /// <summary>Para la captura, la guarda en destination y resume con quién ha hablado cada aparato.</summary>
    public async Task StopCaptureAsync(string destination)
    {
        if (!CanStopCapture) return;
        _clock?.Stop();
        var network = NetworkState.Current.SelectedNetwork;
        IReadOnlyList<TrafficDevice> summary = [];
        Exception? error = null;
        var outcome = await TaskManager.Current.RunAsync("Guardar la captura del tráfico", async context =>
        {
            try
            {
                context.Report("Parando la captura y pasándola a .pcapng…");
                await TrafficCapture.StopAsync(destination, context.Token);
                if (network is not null)
                {
                    context.Report("Resumiendo con quién ha hablado cada aparato…");
                    summary = await Task.Run(() => TrafficCapture.Summarize(destination, network), context.Token);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex;
            }
        }, cancellable: false, lane: SaveCaptureLane);

        if (error is not null || outcome != TaskOutcome.Completed)
        {
            CaptureStatus = $"No se ha podido guardar la captura: {error?.Message ?? "se ha interrumpido"}";
            Log.Warning(CaptureStatus);
            NotifyCapture();
            return;
        }
        SavedCapture = destination;
        var size = TrafficCapture.Size(new FileInfo(destination).Length);
        Traffic = summary.Select(Row).ToList();
        CaptureStatus = $"Guardada en {destination} ({size}). Ábrela con Wireshark para verla paquete a paquete." +
                        (summary.Count == 0 ? " No se ha visto a ningún aparato de la red hablar con internet." : "");
        NotifyCapture();
    }

    private static TrafficRow Row(TrafficDevice device)
    {
        var name = NetworkState.Current.NameOf(device.Address);
        var title = name.Length > 0 ? $"{name} ({device.Address})" : device.Address.ToString();
        var detail = $"{TrafficCapture.Size(device.Bytes)} con internet · {MachineInfo.Plural(device.Peers.Count, "destino principal", "destinos principales")}";
        return new TrafficRow(title, detail, device.Peers.Select(p => p.Text).ToList());
    }

    private void NotifyCapture() =>
        Notify(nameof(IsCapturing), nameof(CanStartCapture), nameof(CanStopCapture), nameof(CanToggleCapture), nameof(CaptureButtonText),
            nameof(CaptureStatus), nameof(HasCaptureStatus),
            nameof(Traffic), nameof(HasTraffic), nameof(SavedCapture), nameof(HasSavedCapture));

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
