using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Overhaul.Services.Maintenance;

/// <summary>
/// Una app de serie que hay en el equipo, con su casilla («quitarla»). Normalmente es una app de la lista; en las que van
/// por el principio del nombre (los juegos de King…), cada juego que hay sale aparte, con su nombre y su propio Id
/// («king/king.com.CandyCrushSaga»).
/// </summary>
public sealed class WindowsAppItem(string id, WindowsApp app, string name, string description, IReadOnlyList<FoundPackage> packages,
    bool isChecked, Action<WindowsAppItem> changed) : INotifyPropertyChanged
{
    private bool _isChecked = isChecked;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; } = id;
    public WindowsApp App { get; } = app;
    public IReadOnlyList<FoundPackage> Packages { get; } = packages;
    public string Name { get; } = name;
    public string Description { get; } = description;

    /// <summary>Solo está preparada para los usuarios nuevos: nadie la tiene instalada todavía.</summary>
    public bool OnlyProvisioned => Packages.All(p => !p.Installed);

    private string PackageNames => string.Join(", ", Packages.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase));

    public string Tooltip => "Paquetes: " + PackageNames;

    /// <summary>Lo que el Narrador lee después del nombre: la descripción, el aviso y los paquetes.</summary>
    public string SpokenHelp => string.Join(" ", new[]
    {
        Description,
        OnlyProvisioned ? "Ya no la tiene nadie, pero Windows la sigue preparando para cada usuario nuevo." : "",
        $"Paquetes: {PackageNames}.",
    }.Where(part => part.Length > 0));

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
/// desmarca se recuerda en datos\ajustes.json para la próxima vez, también tras formatear) y quitarlas.
/// </summary>
public sealed class WindowsAppsState : INotifyPropertyChanged
{
    public static WindowsAppsState Current { get; } = new();

    private List<WindowsAppItem> _items = [];
    private Dictionary<string, bool>? _choices;
    private bool _scanning;
    private bool _batch;
    private Task _saving = Task.CompletedTask;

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
    public bool CanRescan => !IsScanning && TaskManager.Current.IsIdle;

    /// <summary>Sin buscar todavía: arriba sale «Buscar apps» (en acento); después, «Buscar otra vez» y «Quitar».</summary>
    public bool NeedsScan => !IsScanned;

    /// <summary>«Pulsa «Buscar apps»…», al final del texto, mientras no se ha buscado (ni se está buscando).</summary>
    public bool ShowHint => !IsScanned && !IsScanning && !HasError;

    public string RemoveText => SelectedCount > 0 ? $"Quitar {SelectedCount}" : "Quitar";

    /// <summary>El botón Quitar, para el Narrador: «Quitar 4» solo no dice qué quita.</summary>
    public string RemoveSpokenText => SelectedCount switch
    {
        0 => "Quitar las apps marcadas",
        1 => "Quitar la app marcada",
        _ => $"Quitar las {SelectedCount} apps marcadas",
    };

    public IReadOnlyList<string> SelectedNames => _items.Where(i => i.IsChecked).Select(i => i.Name).ToList();

    /// <summary>
    /// La línea de estado bajo el título. Vacía mientras no se ha buscado: lo que hay que hacer sale al final del texto
    /// («Pulsa «Buscar apps»…») y, mientras busca, la barra de «Mirando qué apps hay instaladas…».
    /// </summary>
    public string SummaryText =>
        HasError && !IsScanning ? "No se ha podido mirar qué apps hay en este equipo."
        : !IsScanned ? ""
        : _items.Count == 0 ? "No queda ninguna de las apps de serie que Overhaul sabe quitar."
        : $"{MachineInfo.Plural(_items.Count, "app de serie", "apps de serie")} en este equipo; {MachineInfo.Plural(SelectedCount, "marcada", "marcadas")} para quitar.";

    public bool HasSummaryText => SummaryText.Length > 0;

    // ---- Apps sugeridas ----

    private bool _suggestionsUser;
    private bool _suggestionsMachine;

    /// <summary>
    /// Impedido del todo: en el usuario actual y, con permisos de administrador, también para el equipo y los usuarios
    /// nuevos. Si se hizo sin permisos y ahora los hay, falta esa parte y el botón vuelve a salir.
    /// </summary>
    public bool SuggestionsBlocked => _suggestionsUser && (!IsAdministrator || _suggestionsMachine);
    public bool SuggestionsAllowed => !SuggestionsBlocked;
    public bool CanBlockSuggestions => SuggestionsAllowed && TaskManager.Current.IsIdle;

    public string SuggestionsText =>
        SuggestionsBlocked
            ? IsAdministrator
                ? "Desactivado que Windows instale por su cuenta juegos y apps de publicidad, en tu usuario y en los usuarios nuevos."
                : "Desactivado que Windows instale por su cuenta juegos y apps de publicidad en tu usuario."
        : _suggestionsUser
            ? "En tu usuario ya está desactivado que Windows instale juegos y apps de publicidad, pero falta en los usuarios nuevos."
            : "Windows puede instalar por su cuenta juegos y apps de publicidad (Candy Crush, TikTok…). Al quitar apps también se le impide.";

    // ---- Resultado de lo último que se ha hecho ----

    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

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
                    .SelectMany(app => NewItems(app, found[app.Id]))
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
            // Sin la lista de ahora, no se deja quitar lo de la anterior.
            Groups = [];
            _items = [];
            IsScanned = false;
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

    /// <summary>
    /// Las casillas de una app: una sola o, si va por el principio del nombre, una por cada juego que hay. Cada una sale
    /// como se dejó la última vez; si no, como se dejó la app entera (las selecciones de antes) o como la recomienda la lista.
    /// </summary>
    private IEnumerable<WindowsAppItem> NewItems(WindowsApp app, List<FoundPackage> packages)
    {
        bool Checked(string id) =>
            _choices!.TryGetValue(id, out var remove) ? remove
            : _choices.TryGetValue(app.Id, out var removeApp) ? removeApp
            : app.Recommended;

        if (!app.ByPrefix)
        {
            yield return new WindowsAppItem(app.Id, app, app.Name, app.Description, packages, Checked(app.Id), ItemChanged);
            yield break;
        }
        foreach (var game in packages.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.First().DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var id = $"{app.Id}/{game.Key}";
            var name = game.First().DisplayName;
            if (name.Equals(game.Key, StringComparison.OrdinalIgnoreCase)) name = Readable(app, game.Key);
            yield return new WindowsAppItem(id, app, name, app.EachDescription ?? app.Description, game.ToList(), Checked(id), ItemChanged);
        }
    }

    /// <summary>
    /// Un nombre de paquete legible, para cuando Windows no da el de la app: sin el principio común («king.com.») y con
    /// espacios («BubbleWitch3Saga» → «Bubble Witch 3 Saga»).
    /// </summary>
    private static string Readable(WindowsApp app, string packageName)
    {
        var prefix = app.Packages.Select(p => p[..^1]).FirstOrDefault(p => packageName.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ?? "";
        var text = packageName[prefix.Length..];
        var words = System.Text.RegularExpressions.Regex.Replace(text, @"(?<=[a-z])(?=[A-Z0-9])|(?<=[0-9])(?=[A-Za-z])|[._-]+", " ").Trim();
        return words.Length > 0 ? words : packageName;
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
        var onlyForYou = new List<string>();
        var withWarnings = new List<string>();
        var failed = new List<string>();
        var suggestionProblems = new List<string>();
        SetResult("", true);

        var outcome = await TaskManager.Current.RunAsync(items.Count == 1 ? $"Quitar {items[0].Name}" : $"Quitar {items.Count} apps de Windows",
            async context =>
            {
                for (var i = 0; i < items.Count; i++)
                {
                    context.Token.ThrowIfCancellationRequested();
                    var item = items[i];
                    context.Report($"Quitando {item.Name} ({i + 1} de {items.Count})…", 100.0 * i / (items.Count + 1));
                    var result = await WindowsApps.RemoveAsync(item.App, item.Packages, administrator, context.Token);
                    switch (result.Outcome)
                    {
                        case RemovalOutcome.Failed:
                            failed.Add(item.Name);
                            Log.Warning($"No se ha podido quitar {item.Name}: {string.Join("; ", result.Errors)}.");
                            break;
                        case RemovalOutcome.OnlyForYou:
                            onlyForYou.Add(item.Name);
                            Log.Warning($"{item.Name}: {string.Join("; ", result.Warnings)}.");
                            break;
                        case RemovalOutcome.Removed when result.Warnings.Count > 0:
                            withWarnings.Add(item.Name);
                            Log.Warning($"{item.Name}: quitada, pero {string.Join("; ", result.Warnings)}.");
                            break;
                        default:
                            removed.Add(item.Name);
                            Log.Info($"Quitada: {item.Name}.");
                            break;
                    }
                }

                context.Report("Impidiendo que Windows instale apps por su cuenta…", 100.0 * items.Count / (items.Count + 1));
                suggestionProblems = await WindowsApps.BlockSuggestionsAsync(administrator);
                foreach (var problem in suggestionProblems) Log.Warning($"Apps sugeridas, {problem}.");
            });

        if (outcome == TaskOutcome.Rejected) return;
        await ScanAsync(force: true);

        var done = removed.Count + onlyForYou.Count + withWarnings.Count;
        string text;
        if (outcome == TaskOutcome.Cancelled)
        {
            text = $"Cancelado: {MachineInfo.Plural(done, "app quitada", "apps quitadas")} de {items.Count}.";
        }
        else if (outcome == TaskOutcome.Failed)
        {
            text = $"Algo ha fallado después de quitar {MachineInfo.Plural(done, "app", "apps")} de {items.Count}; el motivo está en el registro.";
        }
        else
        {
            text = failed.Count == 0 && done == 1 ? "App quitada."
                : failed.Count == 0 ? $"{done} apps quitadas."
                : $"{MachineInfo.Plural(done, "app quitada", "apps quitadas")} de {items.Count}.";
            if (done > 0 && !administrator)
            {
                text += " Sin permisos de administrador solo se han quitado para tu usuario: podrían volver.";
            }
            else if (done > 0 && onlyForYou.Count == 0 && withWarnings.Count == 0)
            {
                text += " No volverán con las actualizaciones de Windows ni en los usuarios nuevos.";
            }
            if (onlyForYou.Count > 0) text += $" Solo para tu usuario (los demás la siguen teniendo): {string.Join(", ", onlyForYou)}.";
            if (withWarnings.Count > 0) text += $" Podrían volver: {string.Join(", ", withWarnings)} (el motivo está en el registro).";
            if (failed.Count > 0) text += $" No se ha podido quitar: {string.Join(", ", failed)} (el motivo está en el registro).";
            if (suggestionProblems.Count > 0)
            {
                text += " No se ha podido impedir del todo que Windows instale apps por su cuenta (el motivo está en el registro).";
            }
        }
        var clean = outcome == TaskOutcome.Completed && failed.Count == 0 && onlyForYou.Count == 0 && withWarnings.Count == 0 &&
                    suggestionProblems.Count == 0;
        SetResult(text, clean);
        Log.Info($"Apps de Windows: {text}");
    }

    /// <summary>Solo impide que Windows instale apps sugeridas (sin quitar ninguna).</summary>
    public async Task BlockSuggestionsAsync()
    {
        var administrator = IsAdministrator;
        var problems = new List<string>();
        var outcome = await TaskManager.Current.RunAsync("Impedir que Windows instale apps por su cuenta", async context =>
        {
            context.Report("Cambiando la configuración de Windows…");
            problems = await WindowsApps.BlockSuggestionsAsync(administrator);
            foreach (var problem in problems) Log.Warning($"Apps sugeridas, {problem}.");
        }, cancellable: false);
        RefreshSuggestions();
        if (outcome == TaskOutcome.Rejected) return;
        var good = problems.Count == 0 && SuggestionsBlocked;
        SetResult(good
            ? administrator
                ? "Listo: Windows ya no instalará juegos ni apps de publicidad por su cuenta, en tu usuario ni en los usuarios nuevos."
                : "Listo: Windows ya no instalará juegos ni apps de publicidad por su cuenta en tu usuario."
            : "No se ha podido cambiar del todo; el motivo está en el registro.", good);
    }

    private void RefreshSuggestions()
    {
        (_suggestionsUser, _suggestionsMachine) = WindowsApps.SuggestionsBlocked();
        foreach (var name in new[] { nameof(SuggestionsBlocked), nameof(SuggestionsAllowed), nameof(CanBlockSuggestions), nameof(SuggestionsText) })
        {
            Notify(name);
        }
    }

    private void ItemChanged(WindowsAppItem item)
    {
        if (_choices is null) return;
        _choices[item.Id] = item.IsChecked;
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

    // ---- Lo marcado y desmarcado, en datos\ajustes.json ----

    /// <summary>
    /// Las apps que se han marcado para quitar y las que se han desmarcado para dejar (las demás, como recomiende la
    /// lista). Los juegos que salen aparte van con su propio Id («king/king.com.CandyCrushSaga»).
    /// </summary>
    private sealed record SavedChoices(List<string> Remove, List<string> Keep);

    private static Dictionary<string, bool> LoadChoices()
    {
        var choices = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var saved = Settings.Read<SavedChoices>(Settings.WindowsApps);
            foreach (var id in saved?.Remove ?? []) choices[id] = true;
            foreach (var id in saved?.Keep ?? []) choices[id] = false;
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido leer qué apps de Windows quitar: {ex.Message}");
        }
        return choices;
    }

    /// <summary>
    /// Guarda lo marcado sin hacer esperar a la ventana (el USB puede ser lento): se copia ahora y se escribe después, en
    /// orden, para que un guardado antiguo no pise uno nuevo.
    /// </summary>
    private void SaveChoices()
    {
        if (_choices is null) return;
        var saved = new SavedChoices(
            _choices.Where(c => c.Value).Select(c => c.Key).Order(StringComparer.Ordinal).ToList(),
            _choices.Where(c => !c.Value).Select(c => c.Key).Order(StringComparer.Ordinal).ToList());
        _saving = _saving.ContinueWith(_ =>
        {
            try
            {
                Settings.Write(Settings.WindowsApps, saved);
            }
            catch (Exception ex)
            {
                Log.Debug($"No se ha podido guardar qué apps de Windows quitar: {ex.Message}");
            }
        }, TaskScheduler.Default);
    }

    private void NotifySelection()
    {
        foreach (var name in new[] { nameof(SelectedCount), nameof(CanRemove), nameof(CanChangeSelection), nameof(CanRescan), nameof(RemoveText),
                     nameof(RemoveSpokenText), nameof(SummaryText), nameof(HasSummaryText), nameof(CanBlockSuggestions) })
        {
            Notify(name);
        }
    }

    private void NotifyAll()
    {
        foreach (var name in new[] { nameof(Groups), nameof(IsScanning), nameof(IsScanned), nameof(Error), nameof(HasError), nameof(NeedsScan),
                     nameof(ShowHint) })
        {
            Notify(name);
        }
        NotifySelection();
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
