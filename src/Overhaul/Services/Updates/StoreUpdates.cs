using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using Windows.ApplicationModel.Store.Preview.InstallControl;
using Windows.Management.Deployment;

namespace Overhaul.Services.Updates;

public enum StoreItemState { Waiting, Preparing, Downloading, Installing, Paused, Completed, Failed, Canceled }

/// <summary>Una app de la Store que se está actualizando, con su estado en la cola de la Store.</summary>
public sealed class StoreAppItem(string familyName, string name) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string FamilyName { get; } = familyName;
    public string Name { get; } = name;
    public StoreItemState State { get; private set; }
    public double Percent { get; private set; }
    public string Reason { get; private set; } = "";
    public bool IsFinished => State is StoreItemState.Completed or StoreItemState.Failed or StoreItemState.Canceled;

    public string StateText => State switch
    {
        StoreItemState.Waiting => "En cola",
        StoreItemState.Preparing => "Preparando…",
        StoreItemState.Downloading => $"Descargando · {Percent:0} %",
        StoreItemState.Installing => "Instalando…",
        StoreItemState.Paused => Reason.Length > 0 ? $"En pausa: {Reason}" : "En pausa",
        StoreItemState.Completed => "Actualizada",
        StoreItemState.Failed => Reason.Length > 0 ? $"No se ha podido actualizar ({Reason})" : "No se ha podido actualizar",
        _ => "Cancelada",
    };

    public void Update(StoreItemState state, double percent, string reason = "")
    {
        if (State == state && Math.Abs(Percent - percent) < 0.5 && Reason == reason) return;
        (State, Percent, Reason) = (state, percent, reason);
        foreach (var property in new[] { nameof(State), nameof(Percent), nameof(Reason), nameof(StateText), nameof(IsFinished) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
    }
}

/// <summary>
/// Actualizaciones de las apps de la Microsoft Store (Fotos, Cámara, el Instalador de aplicaciones…), con la API de
/// instalaciones de la propia Store (AppInstallManager): busca las actualizaciones, le pide que las descargue e instale,
/// y sigue el progreso de cada app en su cola. No necesita permisos especiales.
/// </summary>
internal static partial class StoreUpdates
{
    /// <summary>La página «Descargas» de la Store.</summary>
    public const string DownloadsPage = "ms-windows-store://downloadsandupdates";

    /// <summary>
    /// Busca las actualizaciones y deja que la Store empiece a instalarlas. Devuelve lo que la Store tiene que hacer:
    /// lo encontrado ahora y lo que ya estaba en su cola (de una búsqueda anterior o que la Store ha encontrado sola),
    /// porque la búsqueda no vuelve a devolver lo que ya está en cola.
    /// </summary>
    public static async Task<IReadOnlyList<StoreAppItem>> SearchAndStartAsync(AppInstallManager manager, CancellationToken token)
    {
        var options = new AppUpdateOptions
        {
            AutomaticallyDownloadAndInstallUpdateIfFound = true, // Sin esto, la Store las deja «pendientes» sin descargar.
            AllowForcedAppRestart = false,                       // No cerrar apps abiertas: se actualizan al cerrarlas.
        };
        var found = await manager.SearchForAllUpdatesAsync("", "Overhaul", options).AsTask(token);
        return found.Concat(manager.AppInstallItems)
            .Where(IsActive)
            .Select(item => item.PackageFamilyName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(family => new StoreAppItem(family, DisplayName(family)))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Lo que la Store tiene ahora en su cola (sin buscar nada nuevo ni cambiar nada): los nombres de las apps que está
    /// descargando, instalando o esperando. Para la comprobación de Inicio, que no instala nada sin preguntar.
    /// </summary>
    public static IReadOnlyList<string> Queue() =>
        new AppInstallManager().AppInstallItems
            .Where(IsActive)
            .Select(item => item.PackageFamilyName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(DisplayName)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private static bool IsActive(AppInstallItem item) =>
        item.GetCurrentStatus().InstallState is not (AppInstallState.Completed or AppInstallState.Canceled);

    /// <summary>
    /// Sigue la cola de la Store hasta que todas terminan. Una app que desaparece de la cola ha terminado, y una que entra
    /// en la cola mientras tanto se añade a la lista (con added). Se deja de esperar si todas las que quedan llevan un
    /// minuto en pausa o tras 45 minutos. Devuelve un aviso si se ha dejado de esperar antes de que acabaran.
    /// </summary>
    public static async Task<string> FollowAsync(AppInstallManager manager, IReadOnlyList<StoreAppItem> initial, TaskContext context,
        Action<StoreAppItem, StoreItemState, double, string> update, Action<StoreAppItem> added)
    {
        var items = initial.ToList();
        var started = DateTime.Now;
        DateTime? allPausedSince = null;
        while (true)
        {
            context.Token.ThrowIfCancellationRequested();
            var queueItems = manager.AppInstallItems.ToList();
            var queue = queueItems
                .GroupBy(i => i.PackageFamilyName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().GetCurrentStatus(), StringComparer.OrdinalIgnoreCase);

            foreach (var family in queueItems.Where(IsActive).Select(i => i.PackageFamilyName).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (items.Any(i => i.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase))) continue;
                var item = new StoreAppItem(family, DisplayName(family));
                items.Add(item);
                added(item);
                Log.Info($"Microsoft Store: se añade {item.Name} a la cola.");
            }

            foreach (var item in items.Where(i => !i.IsFinished))
            {
                if (!queue.TryGetValue(item.FamilyName, out var status))
                {
                    update(item, StoreItemState.Completed, 100, "");
                    continue;
                }
                var (state, reason) = status.InstallState switch
                {
                    AppInstallState.Downloading => (StoreItemState.Downloading, ""),
                    AppInstallState.Installing or AppInstallState.RestoringData => (StoreItemState.Installing, ""),
                    AppInstallState.Completed => (StoreItemState.Completed, ""),
                    AppInstallState.Canceled => (StoreItemState.Canceled, ""),
                    AppInstallState.Error => (StoreItemState.Failed, status.ErrorCode is { } error ? $"0x{error.HResult:X8}" : ""),
                    AppInstallState.PausedLowBattery => (StoreItemState.Paused, "batería baja"),
                    AppInstallState.PausedWiFiRecommended or AppInstallState.PausedWiFiRequired => (StoreItemState.Paused, "espera a una conexión Wi-Fi o por cable"),
                    AppInstallState.Paused => (StoreItemState.Paused, ""),
                    AppInstallState.Starting or AppInstallState.AcquiringLicense => (StoreItemState.Preparing, ""), // «Verificando dependencias»
                    _ => (StoreItemState.Waiting, ""), // Pending, ReadyToDownload…
                };
                update(item, state, state == StoreItemState.Completed ? 100 : status.PercentComplete, reason);
            }

            var finished = items.Count(i => i.IsFinished);
            var progress = items.Average(i => i.IsFinished ? 100 : i.State == StoreItemState.Installing ? 95 : i.Percent * 0.9);
            context.Report($"Microsoft Store: {finished} de {items.Count} apps terminadas", progress);
            if (finished == items.Count) return "";

            var pending = items.Where(i => !i.IsFinished).ToList();
            allPausedSince = pending.All(i => i.State == StoreItemState.Paused) ? allPausedSince ?? DateTime.Now : null;
            if (allPausedSince is { } since && DateTime.Now - since > TimeSpan.FromMinutes(1))
            {
                return "La Store ha dejado en pausa las que faltan; las terminará por su cuenta.";
            }
            if (DateTime.Now - started > TimeSpan.FromMinutes(45))
            {
                return "La Store sigue con las que faltan; las terminará por su cuenta.";
            }
            await Task.Delay(TimeSpan.FromSeconds(2), context.Token);
        }
    }

    /// <summary>El nombre de la app en el idioma de Windows («Grabadora de sonido»), o uno sacado del nombre del paquete.</summary>
    private static string DisplayName(string familyName)
    {
        try
        {
            var package = new PackageManager().FindPackagesForUser("", familyName).FirstOrDefault();
            if (package?.DisplayName is { Length: > 0 } name && !name.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return name;
        }
        catch (Exception)
        {
            // Sin nombre bonito: se saca del paquete.
        }
        var raw = familyName.Split('_')[0];
        raw = raw.StartsWith("MicrosoftWindows.", StringComparison.Ordinal) ? raw["MicrosoftWindows.".Length..]
            : raw.StartsWith("Microsoft.", StringComparison.Ordinal) ? raw["Microsoft.".Length..]
            : raw;
        return CamelCaseBoundary().Replace(raw.Replace('.', ' '), " ");
    }

    public static void OpenDownloadsPage() => Explorer.OpenShell(DownloadsPage, "la Microsoft Store");

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])")]
    private static partial Regex CamelCaseBoundary();
}

/// <summary>Estado de la sección Actualizar › Microsoft Store.</summary>
public sealed class StoreUpdatesState : INotifyPropertyChanged
{
    public static StoreUpdatesState Current { get; } = new();

    private StoreUpdatesState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.IsIdleAndOnline) or nameof(TaskManager.RunningLanes)) Notify(nameof(CanRequest));
        };
    }

    private bool _requesting;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Las apps que está actualizando la Store; pueden entrar más mientras se sigue el progreso.</summary>
    public ObservableCollection<StoreAppItem> Items { get; } = [];
    public bool HasItems => Items.Count > 0;
    public bool CanRequest => !_requesting && TaskManager.Current.CanStartOnline(Checks.CheckLanes.Store);

    public bool IsRequesting => _requesting;

    /// <summary>
    /// La comprobación de Inicio: mira la cola de la Store sin buscar ni instalar nada. Devuelve qué hay en cola para la
    /// fila de Inicio. No cambia el resultado guardado (ese sale de «Buscar e instalar»).
    /// </summary>
    public static async Task<string> PeekAsync()
    {
        try
        {
            var queue = await Task.Run(StoreUpdates.Queue);
            Log.Info(queue.Count == 0 ? "Microsoft Store: no tiene nada en cola." : $"Microsoft Store: en cola, {string.Join(", ", queue)}.");
            return queue.Count == 0
                ? "La Store no tiene nada en cola. Para buscar actualizaciones nuevas, pulsa «Buscar e instalar»."
                : $"La Store está con {MachineInfo.Plural(queue.Count, "app", "apps")}: {string.Join(", ", queue.Take(4))}{(queue.Count > 4 ? "…" : ".")}";
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido mirar la cola de la Microsoft Store: {ex.Message}");
            return "No se ha podido mirar la Store: los detalles están en el registro.";
        }
    }
    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

    public async Task RequestAsync()
    {
        // Antes de tocar nada: si ya está con ello, o choca con otra tarea, no se empieza (y no se borra lo que hay).
        if (!CanRequest) return;
        _requesting = true;
        Notify(nameof(CanRequest));
        Notify(nameof(IsRequesting));
        try
        {
            await RequestCoreAsync();
        }
        finally
        {
            _requesting = false;
            Notify(nameof(CanRequest));
            Notify(nameof(IsRequesting));
        }
    }

    private async Task RequestCoreAsync()
    {
        var dispatcher = Application.Current.Dispatcher;
        var error = "";
        var warning = "";
        Items.Clear();
        Notify(nameof(HasItems));
        SetResult("Buscando actualizaciones en la Microsoft Store…", true);

        var outcome = await TaskManager.Current.RunOnlineAsync("Actualizar las apps de la Microsoft Store", async context =>
        {
            try
            {
                // Dentro de la tarea: si la Store no responde, el fallo sale en la tarjeta y no en una ventana de error.
                var manager = new AppInstallManager();
                context.Report("Buscando actualizaciones en la Microsoft Store…");
                var items = await StoreUpdates.SearchAndStartAsync(manager, context.Token);
                await dispatcher.InvokeAsync(() =>
                {
                    foreach (var item in items) Items.Add(item);
                    Notify(nameof(HasItems));
                });
                if (items.Count == 0) return;

                Log.Info($"Microsoft Store: {items.Count} apps por actualizar ({string.Join(", ", items.Select(i => i.Name))}).");
                SetResult($"La Store está actualizando {MachineInfo.Plural(items.Count, "app", "apps")}…", true);
                warning = await StoreUpdates.FollowAsync(manager, items, context,
                    (item, state, percent, reason) => dispatcher.Invoke(() => item.Update(state, percent, reason)),
                    item => dispatcher.Invoke(() =>
                    {
                        Items.Add(item);
                        Notify(nameof(HasItems));
                        SetResult($"La Store está actualizando {MachineInfo.Plural(Items.Count, "app", "apps")}…", true);
                    }));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
        }, lane: Checks.CheckLanes.Store);
        if (outcome == TaskOutcome.Rejected) return; // Había otra tarea en marcha.

        var updated = Items.Count(i => i.State == StoreItemState.Completed);
        var failed = Items.Count(i => i.State == StoreItemState.Failed);
        switch (outcome)
        {
            case TaskOutcome.Completed when Items.Count == 0:
                SetResult("Todas las apps de la Microsoft Store están al día.", true);
                Log.Success("Todas las apps de la Microsoft Store están al día.");
                Checks.CheckResults.Record(Checks.CheckResults.Store, Checks.CheckStatus.Good, "Todas las apps de la Store están al día.");
                break;
            case TaskOutcome.Completed:
                var summary = $"{MachineInfo.Plural(updated, "app actualizada", "apps actualizadas")}" + (failed > 0 ? $", {failed} con error" : "") + ".";
                SetResult(warning.Length > 0 ? $"{summary} {warning}" : summary, failed == 0 && warning.Length == 0);
                Checks.CheckResults.Record(Checks.CheckResults.Store,
                    failed == 0 && warning.Length == 0 ? Checks.CheckStatus.Good : Checks.CheckStatus.Warning,
                    failed == 0 && warning.Length == 0 ? $"Al día ({summary.TrimEnd('.')})." : $"{summary} {warning}".Trim());
                if (failed > 0 || warning.Length > 0) Log.Warning($"Microsoft Store: {summary} {warning}".Trim());
                else Log.Success($"Microsoft Store: {summary}");
                break;
            case TaskOutcome.Cancelled:
                SetResult("Has dejado de seguirlas, pero la Store sigue con ellas en segundo plano: para ver cómo van, pulsa «Abrir la Store».", false);
                break;
            default:
                SetResult($"No se ha podido hablar con la Store ({error.TrimEnd('.')}). Ábrela con «Abrir la Store» y pulsa «Obtener actualizaciones».", false);
                break;
        }
    }

    private void SetResult(string text, bool good)
    {
        void Apply()
        {
            Result = text;
            Succeeded = good;
            foreach (var name in new[] { nameof(Result), nameof(HasResult), nameof(Succeeded) }) Notify(name);
        }
        if (Application.Current.Dispatcher.CheckAccess()) Apply();
        else Application.Current.Dispatcher.Invoke(Apply);
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
