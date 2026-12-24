using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;

namespace Overhaul.Services.SelfUpdate;

public enum SelfUpdateStatus { NotChecked, Checking, UpToDate, Available, NoReleases, Offline, Failed }

/// <summary>
/// Las actualizaciones de Overhaul en Ajustes y en la barra de abajo. Al abrir se busca una versión nueva si hace más de
/// unas horas de la última vez (se recuerda en datos\ajustes.json); instalarla la descarga, la comprueba y
/// reinicia Overhaul con ella (ver SelfUpdater).
/// </summary>
public sealed partial class SelfUpdateState : INotifyPropertyChanged
{
    public static SelfUpdateState Current { get; } = new();

    /// <summary>Cada cuánto se vuelve a preguntar a GitHub al abrir Overhaul.</summary>
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(12);


    private bool _started;
    private SelfUpdateStatus _status;
    private AppRelease? _latest;
    private DateTime? _checked;
    private string _error = "";

    private SelfUpdateState()
    {
        Preferences.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Preferences.CheckForUpdates) && Preferences.Current.CheckForUpdates && IsDue) _ = CheckAsync();
        };
        NetworkStatus.Current.PropertyChanged += (_, e) =>
        {
            // Al volver la conexión, si la última vez no se pudo mirar.
            if (e.PropertyName == nameof(NetworkStatus.HasInternet) && NetworkStatus.Current.HasInternet && Status == SelfUpdateStatus.Offline)
            {
                _ = CheckAsync();
            }
        };
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskManager.IsIdle)) Notify(nameof(CanInstall));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string CurrentVersion => AppInfo.Version;

    public SelfUpdateStatus Status => _status;

    public bool IsChecking => Status == SelfUpdateStatus.Checking;
    public bool IsAvailable => Status == SelfUpdateStatus.Available && _latest is not null;
    public bool CanCheck => !IsChecking;

    /// <summary>Si todavía no se ha buscado nunca (el botón es «Buscar versiones nuevas»; después, «Buscar otra vez»).</summary>
    public bool NeedsCheck => Status == SelfUpdateStatus.NotChecked;
    public bool WasChecked => !NeedsCheck;

    /// <summary>Por qué este Overhaul no se puede actualizar solo (vacío si se puede).</summary>
    public string CannotUpdate { get; } = SelfUpdater.CannotUpdateReason() ?? "";

    public bool HasCannotUpdate => CannotUpdate.Length > 0;

    public bool CanInstall => IsAvailable && !HasCannotUpdate && TaskManager.Current.IsIdle;

    public string Title => Status switch
    {
        SelfUpdateStatus.Checking => "Buscando una versión nueva…",
        SelfUpdateStatus.UpToDate => "Overhaul está al día",
        SelfUpdateStatus.Available => $"Hay una versión nueva: {_latest?.Version}",
        SelfUpdateStatus.NoReleases => "Todavía no hay versiones publicadas",
        SelfUpdateStatus.Offline => "Sin internet",
        SelfUpdateStatus.Failed => "No se ha podido buscar una versión nueva",
        _ => "Sin comprobar",
    };

    public string Detail => Status switch
    {
        SelfUpdateStatus.Checking => "Preguntando a GitHub…",
        SelfUpdateStatus.UpToDate => $"Tienes la última versión. Comprobado {When(_checked)}.",
        SelfUpdateStatus.Available => (_latest?.Published is { } date ? $"Publicada el {date.ToString("d 'de' MMMM 'de' yyyy", MachineInfo.Spanish)}. " : "") +
                                      $"Tienes la {CurrentVersion}. Se descarga de GitHub, se comprueba su firma y Overhaul se reinicia con ella.",
        SelfUpdateStatus.NoReleases => "Cuando se publique una en GitHub, aparecerá aquí.",
        SelfUpdateStatus.Offline => "Se buscará cuando vuelva la conexión.",
        SelfUpdateStatus.Failed => $"{_error} Vuelve a probar en un rato.",
        _ => Preferences.Current.CheckForUpdates ? "" : "Pulsa «Buscar versiones nuevas» para ver si hay alguna.",
    };

    public bool HasDetail => Detail.Length > 0;

    /// <summary>Las notas de la versión nueva (lo que cambia), sin las marcas de Markdown con que se escriben en GitHub.</summary>
    public string Notes => IsAvailable ? PlainText(_latest!.Notes) : "";

    public bool HasNotes => Notes.Length > 0;

    /// <summary>La última versión publicada que se conoce (vacío si ninguna).</summary>
    public string LatestVersion => _latest?.Version ?? "";

    public string InstallText => IsAvailable ? $"Actualizar a la {_latest!.Version}" : "Actualizar";

    /// <summary>El aviso de la barra de abajo (vacío si no hay versión nueva).</summary>
    public string BarText => IsAvailable ? $"Nueva versión {_latest!.Version}" : "";

    /// <summary>Si esta sesión viene de actualizar: desde qué versión (vacío si no).</summary>
    public string UpdatedText => SelfUpdater.UpdatedFrom is { } from ? $"Actualizado desde la {from}" : "";

    public bool JustUpdated => UpdatedText.Length > 0;

    public string ReleasesPage => SelfUpdater.ReleasesPage;

    private bool IsDue => _checked is not { } last || DateTime.Now - last > CheckEvery || DateTime.Now < last;

    /// <summary>Se llama una vez, al abrir la ventana: enseña lo último que se supo y, si toca, vuelve a preguntar.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        SelfUpdater.LogResult();
        Load();
        if (Preferences.Current.CheckForUpdates && IsDue) _ = CheckSoonAsync();
        _ = CleanUpSoonAsync();
    }

    // Un momento después de abrir, para no competir con el arranque (y que se sepa si hay internet).
    private async Task CheckSoonAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(5));
        await CheckAsync();
    }

    private static async Task CleanUpSoonAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(15));
        await Task.Run(SelfUpdater.CleanUpLeftovers);
    }

    /// <summary>Pregunta a GitHub por la última versión.</summary>
    public async Task CheckAsync()
    {
        if (IsChecking) return;
        if (!NetworkStatus.Current.HasInternet)
        {
            Show(SelfUpdateStatus.Offline);
            return;
        }
        var known = _latest?.Version;
        Show(SelfUpdateStatus.Checking);
        try
        {
            var release = await SelfUpdater.LatestAsync(CancellationToken.None);
            _latest = release;
            _checked = DateTime.Now;
            Save();
            if (release is not null && SelfUpdater.IsNewer(release.Version))
            {
                if (known != release.Version) Log.Info($"Hay una versión nueva de Overhaul: la {release.Version} (tienes la {CurrentVersion}).");
                Show(SelfUpdateStatus.Available);
            }
            else
            {
                Show(release is null ? SelfUpdateStatus.NoReleases : SelfUpdateStatus.UpToDate);
            }
        }
        catch (Exception ex)
        {
            // Cualquier fallo (también uno inesperado, como una respuesta de GitHub con otra forma): nunca se queda en «Buscando…».
            Log.Debug($"No se ha podido buscar una versión nueva de Overhaul: {ex.Message}");
            _error = ex is TaskCanceledException ? "GitHub no ha contestado a tiempo." : ex.Message;
            Show(NetworkStatus.Current.HasInternet ? SelfUpdateStatus.Failed : SelfUpdateStatus.Offline);
        }
    }

    /// <summary>Descarga la versión nueva, la comprueba y, si todo va bien, cierra Overhaul para instalarla.</summary>
    public async Task InstallAsync()
    {
        if (!CanInstall || _latest is not { } release) return;
        string? downloaded = null;
        var outcome = await TaskManager.Current.RunAsync($"Actualizar Overhaul a la {release.Version}",
            async context => downloaded = await SelfUpdater.DownloadAsync(release, context));
        if (outcome != TaskOutcome.Completed || downloaded is null) return;
        TaskManager.Current.Freeze(); // Que no empiece nada (una comprobación de Inicio) entre medias.
        if (SelfUpdater.Install(downloaded)) Application.Current.Shutdown();
        else TaskManager.Current.Unfreeze();
    }

    // Cambia el estado y avisa también de lo que depende de la versión encontrada (aunque el estado sea el mismo).
    private void Show(SelfUpdateStatus status)
    {
        _status = status;
        Notify(nameof(Status), nameof(IsChecking), nameof(NeedsCheck), nameof(WasChecked), nameof(IsAvailable), nameof(CanInstall), nameof(CanCheck),
            nameof(Title), nameof(Detail),
            nameof(HasDetail), nameof(Notes), nameof(HasNotes), nameof(InstallText), nameof(BarText));
    }

    /// <summary>«## Novedades» → «Novedades», «- Algo» → «• Algo», sin negritas ni enlaces de Markdown.</summary>
    private static string PlainText(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n').Select(line =>
        {
            var text = line.TrimEnd().Replace("**", "").Replace("__", "").Replace("`", "");
            text = MarkdownLink().Replace(text, "$1");
            var trimmed = text.TrimStart();
            var indent = text[..^trimmed.Length];
            if (trimmed.StartsWith('#')) return trimmed.TrimStart('#').Trim();
            if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ")) return indent + "• " + trimmed[2..];
            return text;
        });
        return string.Join("\n", lines).Trim();
    }

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex MarkdownLink();

    private static string When(DateTime? moment)
    {
        if (moment is not { } at) return "hace un momento";
        var time = at.ToString("H:mm", MachineInfo.Spanish);
        return at.Date == DateTime.Today ? $"hoy a las {time}"
            : at.Date == DateTime.Today.AddDays(-1) ? $"ayer a las {time}"
            : $"el {at.ToString("d 'de' MMMM", MachineInfo.Spanish)}";
    }

    // ---- Lo último que se supo (datos\ajustes.json) ----

    private sealed record Saved(DateTime Checked, string? Version, string? Notes, DateTime? Published, string? Page, string? ExeUrl, long ExeSize,
        string? SignatureUrl, string? Signature = null);

    private void Load()
    {
        try
        {
            if (Settings.Read<Saved>(Settings.Updates) is not { } saved) return;
            _checked = saved.Checked;
            var signatureUrl = Uri.TryCreate(saved.SignatureUrl, UriKind.Absolute, out var url) ? url : null;
            _latest = saved.Version is not null &&
                      Uri.TryCreate(saved.Page, UriKind.Absolute, out var page) &&
                      Uri.TryCreate(saved.ExeUrl, UriKind.Absolute, out var exe) &&
                      (signatureUrl is not null || saved.Signature is not null)
                ? new AppRelease(saved.Version, SelfUpdater.WithoutSignature(saved.Notes ?? ""), saved.Published, page, exe, saved.ExeSize, signatureUrl,
                    saved.Signature)
                : null;
            Show(_latest is null ? SelfUpdateStatus.NoReleases
                : SelfUpdater.IsNewer(_latest.Version) ? SelfUpdateStatus.Available
                : SelfUpdateStatus.UpToDate);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido leer la última búsqueda de actualizaciones: {ex.Message}");
        }
    }

    private void Save()
    {
        try
        {
            var saved = new Saved(_checked ?? DateTime.Now, _latest?.Version, _latest?.Notes, _latest?.Published, _latest?.Page.AbsoluteUri,
                _latest?.ExeUrl.AbsoluteUri, _latest?.ExeSize ?? 0, _latest?.SignatureUrl?.AbsoluteUri, _latest?.Signature);
            Settings.Write(Settings.Updates, saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido guardar la última búsqueda de actualizaciones: {ex.Message}");
        }
    }

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
