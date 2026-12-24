using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace Overhaul.Services.Maintenance;

public enum DiskCheckStatus { NotChecked, Checking, Clean, FixedOnline, NeedsRepair, Retry, Failed, Scheduled, CheckedAtBoot }

/// <summary>Un disco de la lista de Reparar discos y cómo está.</summary>
public sealed class DiskCheckItem(CheckableVolume volume) : INotifyPropertyChanged
{
    private DiskCheckStatus _status;
    private string _message = "";
    private DateTime? _checkedAt;

    public event PropertyChangedEventHandler? PropertyChanged;

    public CheckableVolume Volume { get; private set; } = volume;

    public string Title => $"{Volume.Letter}:  {(Volume.Label.Length > 0 ? Volume.Label : Volume.IsSystem ? "Windows" : "Disco local")}";

    public string Details => $"{Volume.FileSystem} · {ByteSize.Capacity(Volume.Size)}" + (Volume.IsSystem ? " · el de Windows" : "");

    /// <summary>Los botones de cada disco, para el Narrador: «Revisar» solo no dice cuál.</summary>
    public string ScanName => $"Revisar {Volume.Letter}:";
    public string RepairName => $"Reparar {Volume.Letter}: al reiniciar";

    public DiskCheckStatus Status
    {
        get => _status;
        set
        {
            _status = value;
            Notify();
            foreach (var name in new[] { nameof(StatusText), nameof(IsChecking), nameof(NeedsRepair), nameof(IsScannable), nameof(MessageText) }) Notify(name);
        }
    }

    public string Message
    {
        get => _message;
        set
        {
            _message = value;
            Notify();
            Notify(nameof(MessageText));
        }
    }

    public DateTime? CheckedAt
    {
        get => _checkedAt;
        set
        {
            _checkedAt = value;
            Notify();
            Notify(nameof(MessageText));
        }
    }

    /// <summary>Lo que ha dicho la última revisión, con cuándo fue.</summary>
    public string MessageText => CheckedAt is { } date && Status is not (DiskCheckStatus.Checking or DiskCheckStatus.Scheduled or DiskCheckStatus.CheckedAtBoot)
        ? $"{Message.TrimEnd('.')} (revisado el {date.ToString(DiskCheckState.DateFormat, MachineInfo.Spanish)})."
        : Message;

    public bool IsChecking => Status == DiskCheckStatus.Checking;
    public bool NeedsRepair => Status == DiskCheckStatus.NeedsRepair;

    /// <summary>Se puede revisar solo: no se está revisando ni está marcado para reparar al reiniciar.</summary>
    public bool IsScannable => Status is not (DiskCheckStatus.Checking or DiskCheckStatus.Scheduled);

    public string StatusText => Status switch
    {
        DiskCheckStatus.Checking => "Revisando…",
        DiskCheckStatus.Clean => "Sin errores",
        DiskCheckStatus.FixedOnline => "Corregido",
        DiskCheckStatus.NeedsRepair => "Hay que repararlo",
        DiskCheckStatus.Retry => "Sin terminar",
        DiskCheckStatus.Failed => "No se ha podido revisar",
        DiskCheckStatus.Scheduled => "Se reparará al reiniciar",
        DiskCheckStatus.CheckedAtBoot => "Revisado al arrancar",
        _ => "Sin revisar",
    };

    internal void Update(CheckableVolume volume)
    {
        Volume = volume;
        foreach (var name in new[] { nameof(Volume), nameof(Title), nameof(Details), nameof(ScanName), nameof(RepairName) }) Notify(name);
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Estado de Mantenimiento › Reparar discos: los discos, revisarlos (con el equipo en uso) y dejar marcados para reparar
/// al reiniciar los que tengan errores (Equipo › Estado del equipo solo enseña cómo están). Lo último de cada disco se
/// guarda en el equipo.json de este equipo: así, después del reinicio, se sabe que ya se revisó al arrancar (y lo que
/// apuntó Windows va al registro). Al abrir la pestaña solo se lee lo guardado; a Windows se le pregunta al revisar (o
/// desde Inicio).
/// </summary>
public sealed class DiskCheckState : INotifyPropertyChanged
{
    public static DiskCheckState Current { get; } = new();

    internal const string DateFormat = "d 'de' MMMM 'a las' HH:mm";

    /// <summary>El estado se guarda como texto: si cambia el orden de DiskCheckStatus, lo guardado sigue valiendo.</summary>
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private Dictionary<string, SavedVolume> _saved = new(StringComparer.OrdinalIgnoreCase);
    private bool _savedRead;
    private string? _machineId;
    private bool _loading;
    private bool _scanning;

    /// <summary>Los discos marcados para reparar según lo guardado, mientras no se ha mirado qué discos hay.</summary>
    private List<char> _savedScheduled = [];

    private DiskCheckState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.RunningLanes)) NotifyActions();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<DiskCheckItem> Items { get; private set; } = [];
    public bool IsLoaded { get; private set; }

    public bool IsAdministrator { get; } = Elevation.IsAdministrator();
    public bool IsNotAdministrator => !IsAdministrator;

    /// <summary>
    /// Revisar siempre vuelve a mirar qué discos hay, así que no hace falta tenerlos ya. Puede ir a la vez que otras
    /// comprobaciones de Inicio que no carguen el disco (ver CheckLanes).
    /// </summary>
    public bool CanScan => IsAdministrator && !_loading && !_scanning && TaskManager.Current.CanStart(Checks.CheckLanes.DiskCheck);

    /// <summary>Si se están revisando los discos (desde esta pestaña o desde Inicio).</summary>
    public bool IsScanning => _scanning;

    public bool CanRepair => IsAdministrator && TaskManager.Current.IsIdle;

    private List<char> ScheduledLetters =>
        IsLoaded ? Items.Where(i => i.Status == DiskCheckStatus.Scheduled).Select(i => i.Volume.Letter).ToList() : _savedScheduled;

    public bool RestartPending => ScheduledLetters.Count > 0;

    public string RestartText =>
        $"Para que Windows revise y repare {Join(ScheduledLetters)} antes de arrancar. Puede tardar unos minutos (más en discos " +
        "duros grandes): no apagues el equipo mientras tanto.";

    /// <summary>La línea de estado bajo el título. Sin mirar los discos, vacía: lo que hay que hacer sale al final del texto.</summary>
    public string SummaryText =>
        !IsLoaded ? (_loading ? "Mirando qué discos hay…" : "")
        : Items.Count == 0 ? "No hay ningún disco que revisar (los USB y las tarjetas no salen)."
        : Items.Any(i => i.NeedsRepair) ? "Algún disco tiene errores: pulsa «Reparar al reiniciar»."
        : $"{MachineInfo.Plural(Items.Count, "disco", "discos")} en este equipo.";

    public bool HasSummaryText => SummaryText.Length > 0;

    /// <summary>«Pulsa «Revisar todos»…», al final del texto, mientras no se han mirado los discos.</summary>
    public bool ShowHint => !IsLoaded && !_loading;

    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

    /// <summary>
    /// Al abrir la pestaña: solo lee lo guardado (sin preguntar nada a Windows), para avisar si hay discos marcados para
    /// reparar al reiniciar aunque todavía no se haya mirado qué discos hay.
    /// </summary>
    public async Task ShowSavedAsync()
    {
        if (IsLoaded || _loading) return;
        await ReadSavedAsync();
        if (IsLoaded) return;
        // Lo marcado antes del último arranque ya se revisó al arrancar (se confirma al mirar los discos). El arranque se
        // calcula con el contador del sistema para no preguntar a Windows.
        var boot = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        _savedScheduled = _saved.Values
            .Where(s => s.Status == DiskCheckStatus.Scheduled && s.ScheduledAt > boot)
            .Select(s => s.Letter)
            .Distinct()
            .Order()
            .ToList();
        NotifyActions();
    }

    /// <summary>
    /// Mira qué discos hay y cómo los ve Windows (rápido y sin permisos). La primera vez, o siempre con force. Devuelve
    /// false si Windows no ha dicho qué discos hay (entonces la lista se queda como estaba).
    /// </summary>
    public async Task<bool> LoadAsync(bool force = false)
    {
        while (_loading) await Task.Delay(100); // Inicio puede estar mirándolos a la vez.
        if (IsLoaded && !force) return true;
        _loading = true;
        NotifyActions();
        try
        {
            var volumes = await Task.Run(DiskCheck.Volumes);
            if (volumes is null)
            {
                Log.Warning("Reparar discos: Windows no ha dicho qué discos hay.");
                SetResult("No se ha podido ver qué discos hay: vuelve a intentarlo.", false);
                return false;
            }
            await ReadSavedAsync();
            var boot = await Task.Run(DiskCheck.BootTime);

            // Lo que apuntó Windows al revisar los discos al arrancar, desde el primero que se marcó: se lee una sola vez.
            var since = _saved.Values.Select(s => s.ScheduledAt).Where(t => t is not null && boot > t).Min();
            List<(DateTime Time, string Text)> bootChecks = since is { } from ? await Task.Run(() => DiskCheck.BootChecksSince(from)) : [];
            if (since is not null) LogBootChecks(bootChecks);

            var items = new List<DiskCheckItem>();
            var unconfirmed = new List<DiskCheckItem>();
            var changed = false;
            foreach (var volume in volumes)
            {
                var item = Items.FirstOrDefault(i => i.Volume.Path.Equals(volume.Path, StringComparison.OrdinalIgnoreCase));
                if (item is not null)
                {
                    item.Update(volume);
                }
                else
                {
                    item = new DiskCheckItem(volume);
                    if (_saved.TryGetValue(volume.Path, out var saved))
                    {
                        var updated = AfterRestart(saved, volume, boot, bootChecks);
                        if (updated != saved)
                        {
                            if (updated.Status == DiskCheckStatus.NotChecked && saved.Status == DiskCheckStatus.Scheduled) unconfirmed.Add(item);
                            _saved[volume.Path] = saved = updated;
                            changed = true;
                        }
                        item.Status = saved.Status;
                        item.Message = saved.Message;
                        item.CheckedAt = saved.CheckedAt;
                    }
                }

                // Lo que sabe Windows manda si no hay nada pendiente.
                if (item.Status is not (DiskCheckStatus.Scheduled or DiskCheckStatus.NeedsRepair))
                {
                    if (volume.Condition == VolumeCondition.RepairNeeded)
                    {
                        item.Status = DiskCheckStatus.NeedsRepair;
                        item.Message = "Windows ha visto errores en este disco: hay que repararlo al reiniciar.";
                        item.CheckedAt = null;
                        _saved[volume.Path] = ToSaved(item);
                        changed = true;
                    }
                    else if (item.Status == DiskCheckStatus.NotChecked && item.Message.Length == 0)
                    {
                        item.Message = volume.Condition == VolumeCondition.ScanNeeded
                            ? "Windows recomienda revisarlo."
                            : "Windows no ha visto errores en este disco.";
                    }
                }
                items.Add(item);
            }

            // Lo guardado de discos que ya no están (o que ahora no salen, como los USB) se olvida.
            foreach (var gone in _saved.Keys.Where(path => !volumes.Any(v => v.Path.Equals(path, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                _saved.Remove(gone);
                changed = true;
            }

            Items = items;
            IsLoaded = true;
            _savedScheduled = [];
            if (changed)
            {
                SaveAll();
                RecordCheck(unconfirmed); // Inicio lo sabe sin abrir esta pestaña.
            }
            Log.Debug($"Reparar discos: {string.Join(", ", items.Select(i => $"{i.Volume.Letter}: {i.Volume.Condition}/{i.Status}"))}.");
            return true;
        }
        finally
        {
            _loading = false;
            foreach (var name in new[] { nameof(Items), nameof(IsLoaded) }) Notify(name);
            NotifyActions();
        }
    }

    /// <summary>
    /// Lo guardado de un disco, puesto al día si se ha reiniciado desde entonces:
    ///  · Marcado para reparar: Windows lo ha revisado al arrancar (si lo apuntó para esa unidad) o no consta.
    ///  · Con errores: si Windows ya no los ve, se han arreglado por otro lado; hay que volver a revisarlo.
    /// </summary>
    private static SavedVolume AfterRestart(SavedVolume saved, CheckableVolume volume, DateTime? boot, List<(DateTime Time, string Text)> bootChecks)
    {
        if (boot is not { } booted) return saved;
        if (saved.ScheduledAt is { } scheduled && booted > scheduled)
        {
            var mine = bootChecks.Where(c => c.Time >= scheduled && DiskCheck.IsAbout(c.Text, volume.Letter)).ToList();
            var when = (mine.Count > 0 ? mine[^1].Time : booted).ToString(DateFormat, MachineInfo.Spanish);
            return saved with
            {
                Letter = volume.Letter,
                Status = mine.Count > 0 ? DiskCheckStatus.CheckedAtBoot : DiskCheckStatus.NotChecked,
                ScheduledAt = null,
                CheckedAt = null,
                Message = mine.Count > 0
                    ? $"Windows lo revisó y reparó al arrancar el equipo el {when} (lo que apuntó está en el registro). Vuelve a revisarlo para comprobar que ya está bien."
                    : $"El equipo se ha reiniciado ({when}), pero Windows no ha dejado constancia de haberlo revisado. Vuelve a revisarlo para ver si sigue con errores.",
            };
        }
        if (saved.Status == DiskCheckStatus.NeedsRepair && (saved.CheckedAt ?? DateTime.MinValue) < booted && volume.Condition == VolumeCondition.Ok)
        {
            return saved with
            {
                Letter = volume.Letter,
                Status = DiskCheckStatus.NotChecked,
                CheckedAt = null,
                Message = "Tenía errores, pero desde entonces se ha reiniciado el equipo y Windows ya no los ve. Vuelve a revisarlo para comprobarlo.",
            };
        }
        return saved;
    }

    /// <summary>
    /// Revisa todos los discos, o solo uno, con el equipo en uso. La lista se vuelve a leer dentro de la tarea: así no
    /// puede empezar otra entre medias.
    /// </summary>
    public async Task ScanAsync(DiskCheckItem? only = null)
    {
        // Antes de tocar nada: si ya se está revisando, o choca con otra tarea, no se empieza (y no se borra lo que hay).
        // Que se estén mirando los discos (al abrir Inicio) no impide empezar: la revisión los vuelve a mirar y espera.
        if (!IsAdministrator || _scanning || !TaskManager.Current.CanStart(Checks.CheckLanes.DiskCheck)) return;
        _scanning = true;
        try
        {
            await ScanCoreAsync(only);
        }
        finally
        {
            _scanning = false;
            NotifyActions();
        }
    }

    private async Task ScanCoreAsync(DiskCheckItem? only)
    {
        SetResult("", true);
        var dispatcher = Application.Current.Dispatcher;
        var loaded = true;
        List<DiskCheckItem> items = [];
        List<DiskCheckItem> skipped = [];

        var outcome = await TaskManager.Current.RunAsync(only is null ? "Revisar los discos" : $"Revisar {only.Volume.Letter}:", async context =>
        {
            context.Report("Mirando qué discos hay…");
            loaded = await dispatcher.InvokeAsync(() => LoadAsync(force: true)).Task.Unwrap();
            if (!loaded) return;
            var chosen = Items.Where(i => only is null || i.Volume.Path.Equals(only.Volume.Path, StringComparison.OrdinalIgnoreCase)).ToList();
            skipped = chosen.Where(i => i.Status == DiskCheckStatus.Scheduled).ToList();
            items = chosen.Except(skipped).ToList();

            // Cada disco se revisa de una vez (Windows no deja pararlo a medias); se puede cancelar entre uno y otro.
            DiskCheckItem? current = null;
            using var cancelled = context.Token.Register(() => dispatcher.BeginInvoke(() =>
            {
                if (current is { } item)
                {
                    SetResult($"Terminando de revisar {item.Volume.Letter}: (Windows no deja pararlo a medias); se cancela al acabar.", false);
                }
            }));
            for (var i = 0; i < items.Count; i++)
            {
                context.Token.ThrowIfCancellationRequested();
                var item = current = items[i];
                context.Report($"Revisando {item.Volume.Letter}: ({i + 1} de {items.Count})…", 100.0 * i / items.Count);
                item.Status = DiskCheckStatus.Checking;
                ScanResult result;
                try
                {
                    result = await Task.Run(() => DiskCheck.Scan(item.Volume));
                }
                catch (Exception ex)
                {
                    result = new ScanResult(ScanOutcome.Failed, $"No se ha podido revisar: {ex.Message.TrimEnd('.')}.");
                }
                item.Status = result.Outcome switch
                {
                    ScanOutcome.Clean => DiskCheckStatus.Clean,
                    ScanOutcome.FixedOnline => DiskCheckStatus.FixedOnline,
                    ScanOutcome.NeedsRepair => DiskCheckStatus.NeedsRepair,
                    ScanOutcome.Retry => DiskCheckStatus.Retry,
                    _ => DiskCheckStatus.Failed,
                };
                item.Message = result.Message;
                item.CheckedAt = DateTime.Now;
                Save(item);
                var line = $"Revisar {item.Volume.Letter}: {result.Message}";
                if (result.Outcome is ScanOutcome.Clean or ScanOutcome.FixedOnline) Log.Info(line);
                else Log.Warning(line);
            }
            current = null;
        }, lane: Checks.CheckLanes.DiskCheck);

        if (outcome == TaskOutcome.Rejected)
        {
            SetResult("No se ha podido revisar: hay otra tarea en marcha.", false);
            return;
        }
        if (!loaded) return; // LoadAsync ya ha dicho qué ha pasado.

        var repair = items.Where(i => i.NeedsRepair).ToList();
        var failed = items.Where(i => i.Status is DiskCheckStatus.Failed or DiskCheckStatus.Retry).ToList();
        var waiting = skipped.Count > 0
            ? $"{Join(skipped)} {Pick(skipped, "se reparará", "se repararán")} al reiniciar, así que no se ha revisado ahora."
            : "";
        var (text, good) = outcome switch
        {
            TaskOutcome.Cancelled => ("Cancelado: no se han revisado todos los discos.", false),
            TaskOutcome.Failed => ("Algo ha fallado al revisar los discos; el motivo está en el registro.", false),
            _ when items.Count == 0 && skipped.Count > 0 => ($"No hay nada que revisar: {waiting}", false),
            _ when items.Count == 0 => ("No hay ningún disco que revisar.", false),
            _ when repair.Count > 0 => ($"{Join(repair)} {Pick(repair, "tiene", "tienen")} errores: pulsa «Reparar al reiniciar».", false),
            _ when failed.Count > 0 => ($"No se ha podido revisar {Join(failed)}; mira lo que pone en cada disco.", false),
            _ => (items.Count == 1 ? $"Listo: {items[0].Volume.Letter}: no tiene errores." : "Listo: ningún disco tiene errores.", true),
        };
        if (waiting.Length > 0 && items.Count > 0 && outcome == TaskOutcome.Completed) text += " " + waiting;
        SetResult(text, good);
        NotifyActions();
        RecordCheck();
    }

    /// <summary>
    /// Apunta para Inicio cómo están los discos (si se ha revisado alguno). unconfirmed: los que se marcaron para reparar
    /// y, tras reiniciar, Windows no ha dejado constancia de revisar (vuelven a «sin revisar», pero Inicio tiene que saberlo).
    /// </summary>
    private void RecordCheck(IReadOnlyList<DiskCheckItem>? unconfirmed = null)
    {
        var items = Items;
        unconfirmed ??= [];
        if (items.Count == 0 || (items.All(i => i.Status == DiskCheckStatus.NotChecked) && unconfirmed.Count == 0)) return;
        var repair = items.Where(i => i.NeedsRepair).ToList();
        var scheduled = items.Where(i => i.Status == DiskCheckStatus.Scheduled).ToList();
        var checkedAtBoot = items.Where(i => i.Status == DiskCheckStatus.CheckedAtBoot).ToList();
        var failed = items.Where(i => i.Status is DiskCheckStatus.Failed or DiskCheckStatus.Retry).ToList();
        var pending = items.Where(i => i.Status == DiskCheckStatus.NotChecked && !unconfirmed.Contains(i)).ToList();
        var (status, summary) =
            repair.Count > 0 ? (Checks.CheckStatus.Bad,
                $"{Join(repair)} {Pick(repair, "tiene errores: hay que repararlo", "tienen errores: hay que repararlos")} al reiniciar.")
            : scheduled.Count > 0 ? (Checks.CheckStatus.Warning,
                $"{Join(scheduled)} {Pick(scheduled, "se reparará", "se repararán")} al reiniciar el equipo.")
            : checkedAtBoot.Count > 0 ? (Checks.CheckStatus.Warning,
                $"Windows reparó {Join(checkedAtBoot)} al arrancar, así que conviene {Pick(checkedAtBoot, "volver a revisarlo", "volver a revisarlos")}.")
            : unconfirmed.Count > 0 ? (Checks.CheckStatus.Warning,
                $"El equipo se reinició, pero no consta que Windows revisara {Join(unconfirmed)}, así que conviene " +
                $"{Pick(unconfirmed, "volver a revisarlo", "volver a revisarlos")}.")
            : failed.Count > 0 ? (Checks.CheckStatus.Warning, $"No se ha podido revisar {Join(failed)}.")
            : pending.Count > 0 ? (Checks.CheckStatus.Warning, $"Sin errores, pero falta revisar {Join(pending)}.")
            : (Checks.CheckStatus.Good, items.Count == 1 ? "El disco no tiene errores." : "Ningún disco tiene errores.");
        Checks.CheckResults.Record(Checks.CheckResults.DiskCheck, status, summary);
    }

    /// <summary>
    /// Deja el disco marcado para que Windows lo repare al reiniciar. La letra se vuelve a mirar justo antes (por la ruta
    /// del volumen, que no cambia), por si ha cambiado desde que se leyó la lista.
    /// </summary>
    public async Task ScheduleRepairAsync(DiskCheckItem item)
    {
        var problem = "";
        var letter = item.Volume.Letter;
        var outcome = await TaskManager.Current.RunAsync($"Preparar la reparación de {item.Volume.Letter}:", context =>
        {
            context.Report("Marcando el disco para repararlo al reiniciar…");
            try
            {
                letter = DiskCheck.CurrentLetter(item.Volume.Path)
                         ?? throw new InvalidOperationException("el disco ya no está o no tiene letra; vuelve a revisarlo");
                DiskCheck.ScheduleRepair(letter);
            }
            catch (Exception ex)
            {
                problem = ex.Message.TrimEnd('.');
                throw;
            }
            return Task.CompletedTask;
        }, cancellable: false);
        if (outcome == TaskOutcome.Rejected) return;
        if (outcome == TaskOutcome.Completed)
        {
            item.Status = DiskCheckStatus.Scheduled;
            item.Message = "Windows lo revisará y reparará la próxima vez que reinicies el equipo, antes de arrancar.";
            Save(item, scheduledAt: DateTime.Now);
            SetResult($"{letter}: se reparará al reiniciar el equipo.", true);
            if (letter != item.Volume.Letter) await LoadAsync(force: true); // Ha cambiado de letra: la lista, al día.
            RecordCheck();
        }
        else
        {
            SetResult($"No se ha podido preparar la reparación de {item.Volume.Letter}: ({problem}).", false);
        }
        NotifyActions();
    }

    private static void LogBootChecks(List<(DateTime Time, string Text)> checks)
    {
        if (checks.Count == 0)
        {
            Log.Info("Reparar discos: desde el reinicio no hay ninguna revisión de los discos al arrancar en el registro de Windows.");
            return;
        }
        foreach (var (time, text) in checks)
        {
            Log.Info($"Revisión de los discos al arrancar ({time:dd/MM/yyyy HH:mm}):\n{text}");
        }
    }

    /// <summary>«C:», «C: y D:», «C:, D: y E:».</summary>
    private static string Join(IEnumerable<char> letters)
    {
        var list = letters.Select(l => $"{l}:").ToList();
        return list.Count <= 1 ? string.Join("", list) : string.Join(", ", list.Take(list.Count - 1)) + " y " + list[^1];
    }

    private static string Join(IEnumerable<DiskCheckItem> items) => Join(items.Select(i => i.Volume.Letter));

    private static string Pick(IReadOnlyCollection<DiskCheckItem> items, string one, string many) => items.Count == 1 ? one : many;

    /// <summary>Solo desde el hilo de la ventana.</summary>
    private void SetResult(string text, bool good)
    {
        Result = text;
        Succeeded = good;
        foreach (var name in new[] { nameof(Result), nameof(HasResult), nameof(Succeeded) }) Notify(name);
    }

    // ---- Lo último de cada disco, en el equipo.json de este equipo (por la ruta del volumen, que no cambia con la letra) ----

    /// <summary>Letter: la que tenía al guardarlo (para avisar del reinicio pendiente sin mirar qué discos hay).</summary>
    private sealed record SavedVolume(char Letter, DiskCheckStatus Status, string Message, DateTime? CheckedAt, DateTime? ScheduledAt);

    private static SavedVolume ToSaved(DiskCheckItem item, DateTime? scheduledAt = null) =>
        new(item.Volume.Letter, item.Status, item.Message, item.CheckedAt, scheduledAt);

    private void Save(DiskCheckItem item, DateTime? scheduledAt = null)
    {
        _saved[item.Volume.Path] = ToSaved(item, scheduledAt);
        SaveAll();
    }

    private void SaveAll()
    {
        if (_machineId is not { } id) return; // Todavía no se ha leído lo guardado: no se pisa.
        try
        {
            MachineData.Write(id, MachineData.DiskCheck, _saved, Json);
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar la revisión de los discos: {ex.Message}");
        }
    }

    /// <summary>Lee lo guardado de este equipo (una vez por sesión; después manda lo que hay en memoria).</summary>
    private async Task ReadSavedAsync()
    {
        if (_savedRead) return;
        var id = (await MachineInfo.GetMachineIdAsync()).Id;
        var saved = await Task.Run(() => LoadSaved(id));
        if (_savedRead) return;
        _machineId = id;
        _saved = saved;
        _savedRead = true;
    }

    private static Dictionary<string, SavedVolume> LoadSaved(string machineId)
    {
        try
        {
            if (MachineData.Read<Dictionary<string, SavedVolume>>(machineId, MachineData.DiskCheck, Json) is { } saved)
            {
                return new Dictionary<string, SavedVolume>(saved, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido leer la revisión de los discos: {ex.Message}");
        }
        return new Dictionary<string, SavedVolume>(StringComparer.OrdinalIgnoreCase);
    }

    private void NotifyActions()
    {
        foreach (var name in new[] { nameof(CanScan), nameof(CanRepair), nameof(RestartPending), nameof(RestartText), nameof(SummaryText),
                     nameof(HasSummaryText), nameof(ShowHint) })
        {
            Notify(name);
        }
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
