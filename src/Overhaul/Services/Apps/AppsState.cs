using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace Overhaul.Services.Apps;

/// <summary>
/// Una app en la lista, con su casilla. IsSelected es lo que el usuario quiere tener (se guarda aunque ya esté
/// instalada, para que tras formatear vuelva a salir marcada); IsChecked es lo que muestra la casilla: una app ya
/// instalada no se puede marcar.
/// </summary>
public sealed class AppItem(CatalogApp app, Action selectionChanged, bool isSelected, bool isInstalled) : INotifyPropertyChanged
{
    private bool _isSelected = isSelected;
    private bool _isInstalled = isInstalled;
    private bool _isVisible = true;
    private ImageSource? _icon;
    private InstallResult? _result;

    public event PropertyChangedEventHandler? PropertyChanged;

    public CatalogApp App { get; } = app;
    public string Name => App.Name;
    public string SourceText => App.SourceName;
    public string Status => App.Status;
    public bool HasStatus => App.Status.Length > 0;

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (Set(ref _icon, value)) Notify(nameof(HasNoIcon));
        }
    }

    public bool HasNoIcon => Icon is null;

    /// <summary>Para el Narrador: el nombre y lo que dice la tarjeta debajo («Firefox, Ninite, instalada»).</summary>
    public string SpokenName
    {
        get
        {
            var parts = new List<string> { Name, SourceText };
            if (HasStatus) parts.Add(Status);
            if (IsInstalled) parts.Add("instalada");
            if (HasResult) parts.Add(ResultText[2..]); // Sin el ✓, ✗ o ⚠ del principio, que el Narrador lee como símbolo.
            return string.Join(", ", parts);
        }
    }

    public string Tooltip
    {
        get
        {
            // El nombre va primero: en la tarjeta se corta si es largo («Intel Driver & Support Assista…»).
            var lines = new List<string> { Name };
            if (IsInstalled) lines.Add("Ya está instalada en este equipo.");
            if (App.Description.Length > 0) lines.Add(App.Description);
            if (App.Version.Length > 0) lines.Add($"Versión {App.Version}.");
            if (!IsInstalled)
            {
                lines.Add(App.InstallNote.Length > 0 ? App.InstallNote : App.Source switch
                {
                    AppSource.ArtCraft => "Se instala sola, sin preguntas (ArtCraft).",
                    AppSource.GitHub => "Se instala sola, sin preguntas, con su instalador oficial de GitHub.",
                    AppSource.Winget => "Se instala sola, sin preguntas, con winget (el instalador de apps de Windows).",
                    AppSource.Store => "Se instala sola, sin preguntas, desde la Microsoft Store.",
                    AppSource.Official => "Se descarga de la web de su fabricante y se instala sola.",
                    _ => "Se instala con Ninite, que abre su propia ventana.",
                });
            }
            if (_result is { } result) lines.Add($"Última instalación: {result.Detail.TrimEnd('.')}.");
            return string.Join("\n", lines);
        }
    }

    // ---- Resultado de la última instalación ----

    /// <summary>Cómo ha ido la última instalación de esta app (desde que se abrió Overhaul), o null.</summary>
    public InstallResult? Result
    {
        get => _result;
        set
        {
            if (!Set(ref _result, value)) return;
            Notify(nameof(HasResult));
            Notify(nameof(ResultText));
            Notify(nameof(ResultKind));
            Notify(nameof(Tooltip));
            Notify(nameof(SpokenName));
        }
    }

    public bool HasResult => _result is not null;

    public string ResultText => _result?.Outcome switch
    {
        InstallOutcome.Installed => "✓ Instalada ahora",
        InstallOutcome.AlreadyInstalled => "✓ Ya estaba instalada",
        InstallOutcome.Opened => "⚠ Termina en su ventana",
        InstallOutcome.NotDetected => "⚠ No aparece instalada",
        InstallOutcome.Failed => "✗ No se ha podido instalar",
        _ => "",
    };

    /// <summary>Para el color del resultado: Good, Caution o Bad.</summary>
    public string ResultKind => _result?.Outcome switch
    {
        InstallOutcome.Installed or InstallOutcome.AlreadyInstalled => "Good",
        InstallOutcome.Failed => "Bad",
        _ => "Caution",
    };

    // ---- Selección ----

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!Set(ref _isSelected, value)) return;
            Notify(nameof(IsChecked));
            selectionChanged();
        }
    }

    public bool IsChecked
    {
        get => IsSelected && !IsInstalled;
        set
        {
            if (!IsInstalled) IsSelected = value;
        }
    }

    public bool CanSelect => !IsInstalled;

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (!Set(ref _isInstalled, value)) return;
            Notify(nameof(IsChecked));
            Notify(nameof(CanSelect));
            Notify(nameof(Tooltip));
            Notify(nameof(SpokenName));
        }
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => Set(ref _isVisible, value);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(name);
        return true;
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class AppGroup(string name, IReadOnlyList<AppItem> items) : INotifyPropertyChanged
{
    private bool _isVisible = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; } = name;
    public IReadOnlyList<AppItem> Items { get; } = items;

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
        }
    }
}

/// <summary>
/// Estado de la sección Apps: catálogo por categorías, selección (que se recuerda en datos\ajustes\apps.json,
/// así que tras formatear basta con pulsar Instalar) e instalación.
/// </summary>
public sealed class AppsState : INotifyPropertyChanged
{
    public static AppsState Current { get; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object SaveLock = new();

    private List<AppItem> _items = [];
    private string _search = "";
    private bool _batch;
    private bool _refreshing;
    private int _saveVersion;

    /// <summary>
    /// Apps elegidas que no salen en este equipo (las de otra gráfica, una que Ninite ha dejado de ofrecer un tiempo…):
    /// se guardan igual, para que vuelvan a salir marcadas en el equipo donde sí aparecen.
    /// </summary>
    private HashSet<string> _elsewhere = [];

    private AppsState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.IsIdleAndOnline)) Notify(nameof(CanInstall));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<AppGroup> Groups { get; private set; } = [];
    public bool IsLoading { get; private set; }
    public bool IsLoaded => Groups.Count > 0;
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;
    /// <summary>Apps marcadas que se van a instalar (las ya instaladas no cuentan).</summary>
    public int SelectedCount => _items.Count(i => i.IsChecked);
    public bool CanInstall => SelectedCount > 0 && TaskManager.Current.IsIdleAndOnline && !IsLoading;
    public bool CanClear => SelectedCount > 0;

    public string SelectionText => SelectedCount switch
    {
        0 => "Ninguna app seleccionada.",
        1 => "1 app seleccionada.",
        var n => $"{n} apps seleccionadas.",
    };

    public string InstallText => SelectedCount > 0 ? $"Instalar {SelectedCount}" : "Instalar";

    public string Search
    {
        get => _search;
        set
        {
            value ??= "";
            if (_search == value) return;
            _search = value;
            ApplySearch();
            Notify();
            Notify(nameof(HasNoResults));
            Notify(nameof(NoResultsText));
        }
    }

    /// <summary>Se está buscando y no sale ninguna app.</summary>
    public bool HasNoResults => IsLoaded && _search.Trim().Length > 0 && !Groups.Any(g => g.IsVisible);

    public string NoResultsText => $"Ninguna app coincide con «{_search.Trim()}». Prueba con otra palabra o con el nombre de una categoría.";

    private static string SelectionFile => Path.Combine(AppPaths.Config, "apps.json");

    /// <summary>
    /// Carga el catálogo la primera vez que se abre la sección (o siempre, con force). Las veces siguientes solo vuelve a
    /// mirar qué está instalado: se ha podido instalar o quitar algo desde otro sitio.
    /// </summary>
    public async Task LoadAsync(bool force = false)
    {
        if (IsLoading) return;
        if (IsLoaded && !force)
        {
            await RefreshInstalledAsync();
            return;
        }
        IsLoading = true;
        Error = "";
        NotifyAll();
        try
        {
            // Fuera del hilo de la ventana y a la vez: el catálogo (lee ninite.com y getartcraft.com), lo instalado y la selección.
            var (groups, elsewhere) = await Task.Run(async () =>
            {
                var catalogTask = AppCatalog.LoadAsync(CancellationToken.None);
                var installedTask = Task.Run(InstalledPrograms.Read);
                var selected = LoadSelection();
                var catalog = await catalogTask;
                var installed = await installedTask;
                var groups = catalog.Select(c => new AppGroup(c.Name, c.Apps.Select(a =>
                    new AppItem(a, SelectionChanged, selected.Contains(a.Id), InstalledPrograms.IsInstalled(a, installed))).ToList())).ToList();
                var shown = groups.SelectMany(g => g.Items).Select(i => i.App.Id).ToHashSet();
                return (groups, selected.Where(id => !shown.Contains(id)).ToHashSet());
            });

            _elsewhere = elsewhere;
            _items = groups.SelectMany(g => g.Items).ToList();
            Groups = groups;
            ApplySearch();
            Log.Debug($"Catálogo de apps: {_items.Count} apps en {groups.Count} categorías, {_items.Count(i => i.IsInstalled)} ya instaladas" +
                      (elsewhere.Count > 0 ? $"; {elsewhere.Count} elegidas que no salen en este equipo se siguen recordando." : "."));
            _ = LoadIconsAsync(_items);
        }
        catch (Exception ex)
        {
            Error = $"No se ha podido cargar el catálogo de apps: {ex.Message}";
            Log.Error(Error.TrimEnd('.'), ex);
        }
        finally
        {
            IsLoading = false;
            NotifyAll();
        }
    }

    /// <summary>Quita las casillas marcadas. Las apps ya instaladas que se recuerdan para después de formatear se quedan.</summary>
    public void ClearSelection()
    {
        _batch = true;
        foreach (var item in _items.Where(i => i.IsChecked)) item.IsSelected = false;
        _batch = false;
        SelectionChanged();
    }

    public async Task InstallAsync()
    {
        var chosen = _items.Where(i => i.IsChecked).ToList();
        if (chosen.Count == 0) return;
        foreach (var item in _items) item.Result = null;

        // El resultado de cada app sale en su tarjeta en cuanto se sabe (también si luego se cancela el resto).
        var byId = chosen.ToDictionary(i => i.App.Id);
        var dispatcher = Application.Current.Dispatcher;
        var apps = chosen.Select(i => i.App).ToList();
        await TaskManager.Current.RunOnlineAsync($"Instalar {(apps.Count == 1 ? apps[0].Name : $"{apps.Count} apps")}",
            context => AppInstaller.InstallAsync(apps, context,
                result => dispatcher.BeginInvoke(() =>
                {
                    if (byId.TryGetValue(result.App.Id, out var item)) item.Result = result;
                })));

        // Volver a mirar qué hay instalado, haya terminado bien o no: lo instalado queda bloqueado.
        await RefreshInstalledAsync();
    }

    /// <summary>Vuelve a mirar qué apps están instaladas (en segundo plano) y bloquea o desbloquea sus casillas.</summary>
    private async Task RefreshInstalledAsync()
    {
        if (_refreshing || _items.Count == 0) return;
        _refreshing = true;
        try
        {
            var items = _items;
            var installed = await Task.Run(() =>
            {
                var programs = InstalledPrograms.Read();
                return items.Select(i => InstalledPrograms.IsInstalled(i.App, programs)).ToList();
            });
            for (var i = 0; i < items.Count; i++) items[i].IsInstalled = installed[i];
            NotifySelection();
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido volver a mirar qué apps están instaladas: {ex.Message}");
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Carga los logos en segundo plano (de la carpeta datos\descargas\iconos o de internet la primera vez).</summary>
    private static Task LoadIconsAsync(IReadOnlyList<AppItem> items) => Task.Run(async () =>
    {
        try
        {
            var dispatcher = Application.Current.Dispatcher;
            using var gate = new SemaphoreSlim(6);
            await Task.WhenAll(items.Select(async item =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (await AppIcons.GetAsync(item.App, CancellationToken.None).ConfigureAwait(false) is { } icon)
                    {
                        await dispatcher.InvokeAsync(() => item.Icon = icon);
                    }
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"No se han podido cargar todos los logos de las apps: {ex.Message}");
        }
    });

    private void SelectionChanged()
    {
        if (_batch) return;
        NotifySelection();
        SaveSelection();
    }

    private void NotifySelection()
    {
        Notify(nameof(SelectedCount));
        Notify(nameof(SelectionText));
        Notify(nameof(InstallText));
        Notify(nameof(CanInstall));
        Notify(nameof(CanClear));
    }

    // ---- Buscador ----

    /// <summary>Por el nombre, la descripción, el origen o la categoría, sin distinguir mayúsculas ni tildes («camara» encuentra «cámara»).</summary>
    private void ApplySearch()
    {
        var text = _search.Trim();
        foreach (var group in Groups)
        {
            var groupMatches = text.Length > 0 && Matches(group.Name, text);
            foreach (var item in group.Items)
            {
                item.IsVisible = text.Length == 0 || groupMatches || Matches(item.Name, text) ||
                                 Matches(item.App.Description, text) || Matches(item.SourceText, text);
            }
            group.IsVisible = group.Items.Any(i => i.IsVisible);
        }
    }

    private static bool Matches(string text, string search) =>
        MachineInfo.Spanish.CompareInfo.IndexOf(text, search, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    // ---- Selección guardada en datos\ajustes\apps.json ----

    private sealed record SavedSelection(List<string>? Selected);

    private static HashSet<string> LoadSelection()
    {
        try
        {
            if (!File.Exists(SelectionFile)) return [];
            var saved = JsonSerializer.Deserialize<SavedSelection>(File.ReadAllText(SelectionFile), Json);
            return saved?.Selected?.ToHashSet() ?? [];
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido leer la selección de apps guardada: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Guarda la selección en segundo plano (desde un USB lento, escribir con cada clic se notaría). Si se encadenan
    /// varios clics, solo se escribe la última; se escribe a un archivo aparte y se cambia al final, para no dejarlo a medias.
    /// </summary>
    private void SaveSelection()
    {
        var ids = _items.Where(i => i.IsSelected).Select(i => i.App.Id).Concat(_elsewhere.Order()).ToList();
        var version = Interlocked.Increment(ref _saveVersion);
        _ = Task.Run(() =>
        {
            lock (SaveLock)
            {
                if (version != Volatile.Read(ref _saveVersion)) return;
                try
                {
                    AppPaths.Ensure(AppPaths.Config);
                    var partial = SelectionFile + ".part";
                    File.WriteAllText(partial, JsonSerializer.Serialize(new SavedSelection(ids), Json), new UTF8Encoding(false));
                    File.Move(partial, SelectionFile, overwrite: true);
                }
                catch (Exception ex)
                {
                    Log.Debug($"No se ha podido guardar la selección de apps: {ex.Message}");
                }
            }
        });
    }

    private void NotifyAll()
    {
        foreach (var name in new[] { nameof(Groups), nameof(IsLoading), nameof(IsLoaded), nameof(Error), nameof(HasError),
                     nameof(SelectedCount), nameof(SelectionText), nameof(InstallText), nameof(CanInstall), nameof(CanClear),
                     nameof(HasNoResults), nameof(NoResultsText) })
        {
            Notify(name);
        }
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
