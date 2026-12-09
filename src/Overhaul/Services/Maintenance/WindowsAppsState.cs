using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Overhaul.Services.Maintenance;

/// <summary>Una app de serie que hay en el equipo, con su casilla («quitarla»).</summary>
public sealed class WindowsAppItem(WindowsApp app, IReadOnlyList<FoundPackage> packages, bool isChecked, Action<WindowsAppItem> changed)
    : INotifyPropertyChanged
{
    private bool _isChecked = isChecked;

    public event PropertyChangedEventHandler? PropertyChanged;

    public WindowsApp App { get; } = app;
    public IReadOnlyList<FoundPackage> Packages { get; } = packages;
    public string Name => App.Name;
    public string Description => App.Description;

    /// <summary>Solo está preparada para los usuarios nuevos: nadie la tiene instalada todavía.</summary>
    public bool OnlyProvisioned => Packages.All(p => !p.Installed);

    public string Tooltip => "Paquetes: " + string.Join(", ", Packages.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase));

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            changed(this);
        }
    }
}

public sealed record WindowsAppGroup(string Name, string Description, IReadOnlyList<WindowsAppItem> Items);

/// <summary>
/// Estado de Mantenimiento › Apps de Windows: qué apps de serie hay en el equipo, cuáles quitar (lo que se marca o
/// desmarca se recuerda en datos\ajustes\apps-de-windows.json para la próxima vez, también tras formatear) y quitarlas.
/// </summary>
public sealed class WindowsAppsState : INotifyPropertyChanged
{
    public static WindowsAppsState Current { get; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private List<WindowsAppItem> _items = [];
    private Dictionary<string, bool>? _choices;
    private bool _scanning;
    private bool _batch;

    private WindowsAppsState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskManager.IsBusy)) NotifySelection();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<WindowsAppGroup> Groups { get; private set; } = [];
    public bool IsScanning { get; private set; }
    public bool IsScanned { get; private set; }
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;

    public bool IsAdministrator { get; } = Elevation.IsAdministrator();
    public bool IsNotAdministrator => !IsAdministrator;

    public int SelectedCount => _items.Count(i => i.IsChecked);
    public bool CanRemove => SelectedCount > 0 && !IsScanning && TaskManager.Current.IsIdle;
    public bool CanChangeSelection => _items.Count > 0 && TaskManager.Current.IsIdle;
    public string RemoveText => SelectedCount > 0 ? $"Quitar {SelectedCount}" : "Quitar";
    public IReadOnlyList<string> SelectedNames => _items.Where(i => i.IsChecked).Select(i => i.Name).ToList();

    public string SummaryText =>
        HasError && !IsScanning ? "No se ha podido mirar qué apps hay en este equipo."
        : !IsScanned ? "Mirando qué apps de serie hay en este equipo…"
        : _items.Count == 0 ? "No queda ninguna de las apps de serie que Overhaul sabe quitar."
        : $"{Plural(_items.Count, "app de serie", "apps de serie")} en este equipo; {Plural(SelectedCount, "marcada", "marcadas")} para quitar.";

    // ---- Apps sugeridas ----

    public bool SuggestionsBlocked { get; private set; }
    public bool SuggestionsAllowed => !SuggestionsBlocked;
    public bool CanBlockSuggestions => SuggestionsAllowed && TaskManager.Current.IsIdle;

    public string SuggestionsText => SuggestionsBlocked
        ? "Windows no instalará por su cuenta juegos ni apps de publicidad."
        : "Windows puede instalar por su cuenta juegos y apps de publicidad (Candy Crush, TikTok…). Al quitar apps también se le impide.";

    // ---- Resultado de lo último que se ha hecho ----

    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

    private static string ChoicesFile => Path.Combine(AppPaths.Config, "apps-de-windows.json");

    /// <summary>Mira qué apps de serie hay en el equipo (la primera vez que se abre la sección, o siempre con force).</summary>
    public async Task ScanAsync(bool force = false)
    {
        RefreshSuggestions();
        if (_scanning || (IsScanned && !force)) return;
        _scanning = true;
        IsScanning = true;
        Error = "";
        NotifyAll();
        try
        {
            var administrator = IsAdministrator;
            var found = await Task.Run(() => WindowsApps.Find(administrator));
            _choices ??= await Task.Run(LoadChoices);

            var groups = new List<WindowsAppGroup>();
            foreach (var category in WindowsAppCatalog.Categories)
            {
                var items = category.Apps
                    .Where(app => found.ContainsKey(app.Id))
                    .Select(app => new WindowsAppItem(app, found[app.Id], _choices.TryGetValue(app.Id, out var remove) ? remove : app.Recommended,
                        ItemChanged))
                    .ToList();
                if (items.Count > 0) groups.Add(new WindowsAppGroup(category.Name, category.Description, items));
            }
            Groups = groups;
            _items = groups.SelectMany(g => g.Items).ToList();
            IsScanned = true;
            Log.Debug($"Apps de Windows: {_items.Count} de la lista en este equipo ({string.Join(", ", _items.Select(i => i.Name))}).");
        }
        catch (Exception ex)
        {
            Error = $"No se ha podido mirar qué apps hay instaladas: {ex.Message.TrimEnd('.')}.";
            Log.Error(Error.TrimEnd('.'), ex);
        }
        finally
        {
            _scanning = false;
            IsScanning = false;
            NotifyAll();
        }
    }

    /// <summary>Marca las recomendadas y desmarca las demás.</summary>
    public void SelectRecommended() => Batch(() =>
    {
        foreach (var item in _items) item.IsChecked = item.App.Recommended;
    });

    public void SelectNone() => Batch(() =>
    {
        foreach (var item in _items) item.IsChecked = false;
    });

    /// <summary>Cambia varias casillas y guarda una sola vez.</summary>
    private void Batch(Action change)
    {
        _batch = true;
        try
        {
            change();
        }
        finally
        {
            _batch = false;
        }
        SaveChoices();
        NotifySelection();
    }

    /// <summary>Quita las apps marcadas y, de paso, impide que Windows instale apps sugeridas.</summary>
    public async Task RemoveAsync()
    {
        var items = _items.Where(i => i.IsChecked).ToList();
        if (items.Count == 0) return;
        var administrator = IsAdministrator;
        var removed = new List<string>();
        var failed = new List<string>();
        var warnings = new List<string>();
        SetResult("", true);

        var outcome = await TaskManager.Current.RunAsync(items.Count == 1 ? $"Quitar {items[0].Name}" : $"Quitar {items.Count} apps de Windows",
            async context =>
            {
                for (var i = 0; i < items.Count; i++)
                {
                    context.Token.ThrowIfCancellationRequested();
                    var item = items[i];
                    context.Report($"Quitando {item.Name} ({i + 1} de {items.Count})…", 100.0 * i / (items.Count + 1));
                    var problems = await WindowsApps.RemoveAsync(item.App, item.Packages, administrator);
                    if (problems.Count == 0)
                    {
                        removed.Add(item.Name);
                        Log.Info($"Quitada: {item.Name}.");
                    }
                    else
                    {
                        failed.Add(item.Name);
                        Log.Warning($"No se ha podido quitar {item.Name}: {string.Join("; ", problems)}.");
                    }
                }

                context.Report("Impidiendo que Windows instale apps por su cuenta…", 100.0 * items.Count / (items.Count + 1));
                warnings = WindowsApps.BlockSuggestions(administrator);
                foreach (var warning in warnings) Log.Warning($"Apps sugeridas, {warning}.");
            });

        if (outcome == TaskOutcome.Rejected) return;
        await ScanAsync(force: true);

        var text = outcome switch
        {
            TaskOutcome.Cancelled => $"Cancelado: {Plural(removed.Count, "app quitada", "apps quitadas")} de {items.Count}.",
            TaskOutcome.Failed => $"Algo ha fallado después de quitar {Plural(removed.Count, "app", "apps")} de {items.Count}; el motivo está en el registro.",
            _ when failed.Count > 0 => $"{Plural(removed.Count, "app quitada", "apps quitadas")} de {items.Count}. No se ha podido quitar: " +
                                       $"{string.Join(", ", failed)} (el motivo está en el registro).",
            _ => removed.Count == 1 ? "App quitada." : $"{removed.Count} apps quitadas.",
        };
        if (outcome == TaskOutcome.Completed && removed.Count > 0)
        {
            text += administrator
                ? " No volverán con las actualizaciones de Windows ni en los usuarios nuevos."
                : " Sin permisos de administrador solo se han quitado para tu usuario: podrían volver.";
        }
        SetResult(text, outcome == TaskOutcome.Completed && failed.Count == 0 && warnings.Count == 0);
        if (outcome == TaskOutcome.Completed && failed.Count == 0) Log.Success($"Apps de Windows: {text}");
    }

    /// <summary>Solo impide que Windows instale apps sugeridas (sin quitar ninguna).</summary>
    public async Task BlockSuggestionsAsync()
    {
        var administrator = IsAdministrator;
        var problems = new List<string>();
        var outcome = await TaskManager.Current.RunAsync("Impedir que Windows instale apps por su cuenta", context =>
        {
            context.Report("Cambiando la configuración de Windows…");
            problems = WindowsApps.BlockSuggestions(administrator);
            foreach (var problem in problems) Log.Warning($"Apps sugeridas, {problem}.");
            return Task.CompletedTask;
        }, cancellable: false);
        RefreshSuggestions();
        if (outcome == TaskOutcome.Rejected) return;
        SetResult(problems.Count == 0 && SuggestionsBlocked
            ? "Listo: Windows ya no instalará juegos ni apps de publicidad por su cuenta."
            : "No se ha podido cambiar del todo; el motivo está en el registro.", problems.Count == 0 && SuggestionsBlocked);
    }

    private void RefreshSuggestions()
    {
        SuggestionsBlocked = WindowsApps.SuggestionsBlocked();
        foreach (var name in new[] { nameof(SuggestionsBlocked), nameof(SuggestionsAllowed), nameof(CanBlockSuggestions), nameof(SuggestionsText) })
        {
            Notify(name);
        }
    }

    private void ItemChanged(WindowsAppItem item)
    {
        if (_choices is null) return;
        _choices[item.App.Id] = item.IsChecked;
        if (_batch) return;
        SaveChoices();
        NotifySelection();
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

    // ---- Lo marcado y desmarcado, en datos\ajustes\apps-de-windows.json ----

    /// <summary>Las apps que se han marcado para quitar y las que se han desmarcado para dejar (las demás, como recomiende la lista).</summary>
    private sealed record SavedChoices(List<string> Remove, List<string> Keep);

    private static Dictionary<string, bool> LoadChoices()
    {
        var choices = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(ChoicesFile)) return choices;
            var saved = JsonSerializer.Deserialize<SavedChoices>(File.ReadAllText(ChoicesFile), Json);
            foreach (var id in saved?.Remove ?? []) choices[id] = true;
            foreach (var id in saved?.Keep ?? []) choices[id] = false;
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido leer qué apps de Windows quitar: {ex.Message}");
        }
        return choices;
    }

    private void SaveChoices()
    {
        if (_choices is null) return;
        try
        {
            AppPaths.Ensure(AppPaths.Config);
            var saved = new SavedChoices(
                _choices.Where(c => c.Value).Select(c => c.Key).Order(StringComparer.Ordinal).ToList(),
                _choices.Where(c => !c.Value).Select(c => c.Key).Order(StringComparer.Ordinal).ToList());
            File.WriteAllText(ChoicesFile, JsonSerializer.Serialize(saved, Json), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar qué apps de Windows quitar: {ex.Message}");
        }
    }

    private static string Plural(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";

    private void NotifySelection()
    {
        foreach (var name in new[] { nameof(SelectedCount), nameof(CanRemove), nameof(CanChangeSelection), nameof(RemoveText),
                     nameof(SummaryText), nameof(CanBlockSuggestions) })
        {
            Notify(name);
        }
    }

    private void NotifyAll()
    {
        foreach (var name in new[] { nameof(Groups), nameof(IsScanning), nameof(IsScanned), nameof(Error), nameof(HasError) }) Notify(name);
        NotifySelection();
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
