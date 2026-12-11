using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using Overhaul.Services.Usb;

namespace Overhaul.Services.Maintenance;

public enum DiskCheckStatus { NotChecked, Checking, Clean, FixedOnline, NeedsRepair, Retry, Failed, Scheduled, CheckedAtBoot }

/// <summary>Un disco de la lista de Reparar discos y cómo está.</summary>
public sealed class DiskCheckItem(CheckableVolume volume) : INotifyPropertyChanged
{
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");
    private DiskCheckStatus _status;
    private string _message = "";
    private DateTime? _checkedAt;

    public event PropertyChangedEventHandler? PropertyChanged;

    public CheckableVolume Volume { get; private set; } = volume;

    public string Title => $"{Volume.Letter}:  {(Volume.Label.Length > 0 ? Volume.Label : Volume.IsSystem ? "Windows" : "Disco local")}";

    public string Details => $"{Volume.FileSystem} · {ByteSize.Capacity(Volume.Size)}" + (Volume.IsSystem ? " · el de Windows" : "");

    public DiskCheckStatus Status
    {
        get => _status;
        set
        {
            _status = value;
            Notify();
            foreach (var name in new[] { nameof(StatusText), nameof(IsChecking), nameof(NeedsRepair) }) Notify(name);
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
        ? $"{Message} (revisado el {date.ToString("d 'de' MMMM 'a las' HH:mm", Spanish)})"
        : Message;

    public bool IsChecking => Status == DiskCheckStatus.Checking;
    public bool NeedsRepair => Status == DiskCheckStatus.NeedsRepair;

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
        foreach (var name in new[] { nameof(Volume), nameof(Title), nameof(Details) }) Notify(name);
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Estado de Mantenimiento › Reparar discos: los discos, revisarlos (con el equipo en uso) y dejar marcados para reparar
/// al reiniciar los que tengan errores (Equipo › Estado del equipo solo enseña cómo están). Lo último de cada disco se guarda en datos\ajustes\revisar-discos.json: así, después del
/// reinicio, se sabe que ya se revisó al arrancar (y lo que apuntó Windows va al registro).
/// </summary>
public sealed class DiskCheckState : INotifyPropertyChanged
{
    public static DiskCheckState Current { get; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");
    private Dictionary<string, SavedVolume> _saved = new(StringComparer.OrdinalIgnoreCase);
    private bool _loading;

    private DiskCheckState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskManager.IsBusy)) NotifyActions();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<DiskCheckItem> Items { get; private set; } = [];
    public bool IsLoaded { get; private set; }

    public bool IsAdministrator { get; } = Elevation.IsAdministrator();
    public bool IsNotAdministrator => !IsAdministrator;
    public bool CanScan => IsAdministrator && Items.Count > 0 && TaskManager.Current.IsIdle;
    public bool CanRepair => IsAdministrator && TaskManager.Current.IsIdle;

    public bool RestartPending => Items.Any(i => i.Status == DiskCheckStatus.Scheduled);

    public string RestartText
    {
        get
        {
            var letters = Items.Where(i => i.Status == DiskCheckStatus.Scheduled).Select(i => $"{i.Volume.Letter}:").ToList();
            var which = letters.Count <= 1 ? string.Join("", letters) : string.Join(", ", letters.Take(letters.Count - 1)) + " y " + letters[^1];
            return $"Para que Windows revise y repare {which} antes de arrancar. Puede tardar unos minutos (más en discos duros grandes): " +
                   "no apagues el equipo mientras tanto.";
        }
    }

    public string SummaryText =>
        !IsLoaded ? "Mirando qué discos hay…"
        : Items.Count == 0 ? "No hay ningún disco NTFS que revisar."
        : Items.Any(i => i.NeedsRepair) ? "Hay discos con errores: repáralos al reiniciar el equipo."
        : $"{(Items.Count == 1 ? "1 disco" : $"{Items.Count} discos")} en este equipo.";

    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

    /// <summary>Por equipo: datos\equipos\&lt;ID&gt;\revisar-discos.json.</summary>
    private static string SavedFile =>
        Path.Combine(AppPaths.Machine(MachineInfo.GetMachineIdAsync().GetAwaiter().GetResult().Id), "revisar-discos.json");

    /// <summary>Mira qué discos hay y cómo los ve Windows (rápido y sin permisos). La primera vez, o siempre con force.</summary>
    public async Task LoadAsync(bool force = false)
    {
        if (_loading || (IsLoaded && !force)) return;
        _loading = true;
        try
        {
            var volumes = await Task.Run(DiskCheck.Volumes);
            if (!IsLoaded) _saved = await Task.Run(LoadSaved);
            var boot = await Task.Run(DiskCheck.BootTime);
            var items = new List<DiskCheckItem>();
            var unconfirmed = new List<DiskCheckItem>();
            var changed = false;
            foreach (var volume in volumes)
            {
                var item = Items.FirstOrDefault(i => i.Volume.Path.Equals(volume.Path, StringComparison.OrdinalIgnoreCase));
                if (item is not null)
                {
                    item.Update(volume);
                    items.Add(item);
                    continue;
                }
                item = new DiskCheckItem(volume);
                if (_saved.TryGetValue(volume.Path, out var saved))
                {
                    if (saved.ScheduledAt is { } scheduled && boot > scheduled)
                    {
                        // Se marcó para reparar y desde entonces se ha reiniciado: Windows lo ha revisado al arrancar.
                        var checks = await Task.Run(() => DiskCheck.BootChecksSince(scheduled));
                        LogBootChecks(checks);
                        var when = (checks.Count > 0 ? checks[^1].Time : boot.Value).ToString("d 'de' MMMM 'a las' HH:mm", Spanish);
                        saved = saved with
                        {
                            Status = checks.Count > 0 ? DiskCheckStatus.CheckedAtBoot : DiskCheckStatus.NotChecked, ScheduledAt = null, CheckedAt = null,
                            Message = checks.Count > 0
                                ? $"Windows lo revisó y reparó al arrancar el equipo el {when} (lo que apuntó está en el registro). Vuelve a revisarlo para comprobar que ya está bien."
                                : $"El equipo se ha reiniciado ({when}), pero Windows no ha dejado constancia de haberlo revisado. Vuelve a revisarlo para ver si sigue con errores.",
                        };
                        _saved[volume.Path] = saved;
                        changed = true;
                        if (checks.Count == 0) unconfirmed.Add(item);
                    }
                    item.Status = saved.Status;
                    item.Message = saved.Message;
                    item.CheckedAt = saved.CheckedAt;
                }
                // Lo que sabe Windows manda si no hay nada pendiente.
                if (item.Status is not (DiskCheckStatus.Scheduled or DiskCheckStatus.NeedsRepair))
                {
                    if (volume.Condition == VolumeCondition.RepairNeeded)
                    {
                        item.Status = DiskCheckStatus.NeedsRepair;
                        item.Message = "Windows ha visto errores en este disco: hay que repararlo al reiniciar.";
                        item.CheckedAt = null;
                    }
                    else if (item.Status == DiskCheckStatus.NotChecked)
                    {
                        item.Message = volume.Condition == VolumeCondition.ScanNeeded
                            ? "Windows recomienda revisarlo."
                            : "Windows no ha visto errores en este disco.";
                    }
                }
                items.Add(item);
            }
            Items = items;
            IsLoaded = true;
            if (changed)
            {
                SaveAll();
                RecordCheck(unconfirmed); // Después del reinicio para reparar: Inicio lo sabe sin abrir esta pestaña.
            }
            Log.Debug($"Reparar discos: {string.Join(", ", items.Select(i => $"{i.Volume.Letter}: {i.Volume.Condition}/{i.Status}"))}.");
        }
        finally
        {
            _loading = false;
            foreach (var name in new[] { nameof(Items), nameof(IsLoaded) }) Notify(name);
            NotifyActions();
        }
    }

    /// <summary>Revisa todos los discos, uno detrás de otro, con el equipo en uso.</summary>
    public async Task ScanAllAsync()
    {
        var items = Items.ToList();
        if (items.Count == 0) return;
        SetResult("", true);
        var before = items.ToDictionary(i => i, i => i.Status);

        var outcome = await TaskManager.Current.RunAsync(items.Count == 1 ? $"Revisar {items[0].Volume.Letter}:" : "Revisar los discos", async context =>
        {
            for (var i = 0; i < items.Count; i++)
            {
                // Cada disco se revisa de una vez (Windows no deja pararlo a medias); se puede cancelar entre uno y otro.
                context.Token.ThrowIfCancellationRequested();
                var item = items[i];
                if (item.Status == DiskCheckStatus.Scheduled) continue;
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
        });
        // El que se estaba revisando al cancelar o fallar vuelve a como estaba.
        foreach (var item in items.Where(i => i.Status == DiskCheckStatus.Checking)) item.Status = before[item];
        if (outcome == TaskOutcome.Rejected) return;

        var repair = items.Where(i => i.NeedsRepair).Select(i => $"{i.Volume.Letter}:").ToList();
        var failed = items.Where(i => i.Status is DiskCheckStatus.Failed or DiskCheckStatus.Retry).Select(i => $"{i.Volume.Letter}:").ToList();
        var (text, good) = outcome switch
        {
            TaskOutcome.Cancelled => ("Cancelado: no se han revisado todos los discos.", false),
            TaskOutcome.Failed => ("Algo ha fallado al revisar los discos; el motivo está en el registro.", false),
            _ when repair.Count > 0 => ($"{string.Join(", ", repair)} {(repair.Count == 1 ? "tiene" : "tienen")} errores: pulsa «Reparar al reiniciar».", false),
            _ when failed.Count > 0 => ($"No se ha podido revisar {string.Join(", ", failed)}: mira lo que pone en cada disco.", false),
            _ => (items.Count == 1 ? "Listo: el disco no tiene errores." : "Listo: ningún disco tiene errores.", true),
        };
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
        static string Letters(IEnumerable<DiskCheckItem> items) => string.Join(", ", items.Select(i => $"{i.Volume.Letter}:"));
        static string Pick(IReadOnlyCollection<DiskCheckItem> items, string one, string many) => items.Count == 1 ? one : many;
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
                $"{Letters(repair)} {Pick(repair, "tiene errores: hay que repararlo", "tienen errores: hay que repararlos")} al reiniciar.")
            : scheduled.Count > 0 ? (Checks.CheckStatus.Warning,
                $"{Letters(scheduled)} {Pick(scheduled, "se reparará", "se repararán")} al reiniciar el equipo.")
            : checkedAtBoot.Count > 0 ? (Checks.CheckStatus.Warning,
                $"Windows reparó {Letters(checkedAtBoot)} al arrancar: {Pick(checkedAtBoot, "vuelve a revisarlo", "vuelve a revisarlos")}.")
            : unconfirmed.Count > 0 ? (Checks.CheckStatus.Warning,
                $"El equipo se reinició, pero no consta que Windows revisara {Letters(unconfirmed)}: " +
                $"{Pick(unconfirmed, "vuelve a revisarlo", "vuelve a revisarlos")}.")
            : failed.Count > 0 ? (Checks.CheckStatus.Warning, $"No se ha podido revisar {Letters(failed)}.")
            : pending.Count > 0 ? (Checks.CheckStatus.Warning, $"Sin errores, pero falta revisar {Letters(pending)}.")
            : (Checks.CheckStatus.Good, items.Count == 1 ? "El disco no tiene errores." : "Ningún disco tiene errores.");
        Checks.CheckResults.Record(Checks.CheckResults.DiskCheck, status, summary);
    }

    /// <summary>Deja el disco marcado para que Windows lo repare al reiniciar.</summary>
    public async Task ScheduleRepairAsync(DiskCheckItem item)
    {
        var problem = "";
        var outcome = await TaskManager.Current.RunAsync($"Preparar la reparación de {item.Volume.Letter}:", context =>
        {
            context.Report("Marcando el disco para repararlo al reiniciar…");
            try
            {
                DiskCheck.ScheduleRepair(item.Volume.Letter);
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
            SetResult($"{item.Volume.Letter}: se reparará al reiniciar el equipo.", true);
            RecordCheck();
        }
        else
        {
            SetResult($"No se ha podido preparar la reparación de {item.Volume.Letter}: {problem}.", false);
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

    // ---- Lo último de cada disco, en datos\ajustes\revisar-discos.json (por la ruta del volumen, que no cambia con la letra) ----

    private sealed record SavedVolume(char Letter, DiskCheckStatus Status, string Message, DateTime? CheckedAt, DateTime? ScheduledAt);

    private void Save(DiskCheckItem item, DateTime? scheduledAt = null)
    {
        _saved[item.Volume.Path] = new SavedVolume(item.Volume.Letter, item.Status, item.Message, item.CheckedAt, scheduledAt);
        SaveAll();
    }

    private void SaveAll()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavedFile)!);
            File.WriteAllText(SavedFile, JsonSerializer.Serialize(_saved, Json), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar la revisión de los discos: {ex.Message}");
        }
    }

    private static Dictionary<string, SavedVolume> LoadSaved()
    {
        try
        {
            if (File.Exists(SavedFile) &&
                JsonSerializer.Deserialize<Dictionary<string, SavedVolume>>(File.ReadAllText(SavedFile), Json) is { } saved)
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
        foreach (var name in new[] { nameof(CanScan), nameof(CanRepair), nameof(RestartPending), nameof(RestartText), nameof(SummaryText) })
        {
            Notify(name);
        }
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
