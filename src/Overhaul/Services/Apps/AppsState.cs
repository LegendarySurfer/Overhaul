using System.ComponentModel;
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
public sealed class AppItem(CatalogApp app, Action selectionChanged) : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _isInstalled;
    private bool _isVisible = true;
    private ImageSource? _icon;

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

    public string Tooltip
    {
        get
        {
            var lines = new List<string>();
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
            return string.Join("\n", lines);
        }
    }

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
    private List<AppItem> _items = [];
    private string _search = "";
    private bool _loading;
    private bool _restoring;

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
            _search = value ?? "";
            ApplySearch();
            Notify();
        }
    }

    private static string SelectionFile => Path.Combine(AppPaths.Config, "apps.json");

    /// <summary>Carga el catálogo la primera vez que se abre la sección (o siempre, con force).</summary>
    public async Task LoadAsync(bool force = false)
    {
        if (_loading || (IsLoaded && !force)) return;
        _loading = true;
        IsLoading = true;
        Error = "";
        NotifyAll();
        try
        {
            var catalog = await AppCatalog.LoadAsync(CancellationToken.None);
            var installed = await Task.Run(InstalledPrograms.Read);
            var selected = await Task.Run(LoadSelection);

            _restoring = true;
            var groups = catalog.Select(c => new AppGroup(c.Name, c.Apps.Select(a => new AppItem(a, SelectionChanged)
            {
                IsInstalled = InstalledPrograms.IsInstalled(a, installed),
                IsSelected = selected.Contains(a.Id),
            }).ToList())).ToList();
            _restoring = false;

            _items = groups.SelectMany(g => g.Items).ToList();
            Groups = groups;
            ApplySearch();
            Log.Debug($"Catálogo de apps: {_items.Count} apps en {groups.Count} categorías, {_items.Count(i => i.IsInstalled)} ya instaladas.");
            _ = LoadIconsAsync(_items);
        }
        catch (Exception ex)
        {
            _restoring = false;
            Error = $"No se ha podido cargar el catálogo de apps: {ex.Message}";
            Log.Error(Error.TrimEnd('.'), ex);
        }
        finally
        {
            _loading = false;
            IsLoading = false;
            NotifyAll();
        }
    }

    public void ClearSelection()
    {
        _restoring = true;
        foreach (var item in _items) item.IsSelected = false;
        _restoring = false;
        SelectionChanged();
    }

    public async Task InstallAsync()
    {
        var apps = _items.Where(i => i.IsChecked).Select(i => i.App).ToList();
        if (apps.Count == 0) return;

        await TaskManager.Current.RunOnlineAsync($"Instalar {(apps.Count == 1 ? apps[0].Name : $"{apps.Count} apps")}",
            async context => await AppInstaller.InstallAsync(apps, context));

        // Volver a mirar qué hay instalado, haya terminado bien o no: lo instalado queda bloqueado.
        var installed = await Task.Run(InstalledPrograms.Read);
        foreach (var item in _items) item.IsInstalled = InstalledPrograms.IsInstalled(item.App, installed);
        NotifySelection();
    }

    /// <summary>Carga los logos en segundo plano (de la carpeta datos\descargas\iconos o de internet la primera vez).</summary>
    private static Task LoadIconsAsync(IReadOnlyList<AppItem> items) => Task.Run(async () =>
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
    });

    private void SelectionChanged()
    {
        if (_restoring) return;
        NotifySelection();
        SaveSelection();
    }

    private void NotifySelection()
    {
        Notify(nameof(SelectedCount));
        Notify(nameof(SelectionText));
        Notify(nameof(InstallText));
        Notify(nameof(CanInstall));
    }

    private void ApplySearch()
    {
        var text = _search.Trim();
        foreach (var group in Groups)
        {
            foreach (var item in group.Items)
            {
                item.IsVisible = text.Length == 0 ||
                                 item.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
                                 item.App.Description.Contains(text, StringComparison.CurrentCultureIgnoreCase);
            }
            group.IsVisible = group.Items.Any(i => i.IsVisible);
        }
    }

    // ---- Selección guardada en datos\ajustes\apps.json ----

    private sealed record SavedSelection(List<string> Selected);

    private static HashSet<string> LoadSelection()
    {
        try
        {
            if (!File.Exists(SelectionFile)) return [];
            var saved = JsonSerializer.Deserialize<SavedSelection>(File.ReadAllText(SelectionFile), Json);
            return saved?.Selected.ToHashSet() ?? [];
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido leer la selección de apps guardada: {ex.Message}");
            return [];
        }
    }

    private void SaveSelection()
    {
        try
        {
            AppPaths.Ensure(AppPaths.Config);
            var saved = new SavedSelection(_items.Where(i => i.IsSelected).Select(i => i.App.Id).ToList());
            File.WriteAllText(SelectionFile, JsonSerializer.Serialize(saved, Json), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar la selección de apps: {ex.Message}");
        }
    }

    private void NotifyAll()
    {
        foreach (var name in new[] { nameof(Groups), nameof(IsLoading), nameof(IsLoaded), nameof(Error), nameof(HasError),
                     nameof(SelectedCount), nameof(SelectionText), nameof(InstallText), nameof(CanInstall) })
        {
            Notify(name);
        }
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
