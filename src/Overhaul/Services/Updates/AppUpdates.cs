using System.Text.RegularExpressions;
using Overhaul.Services.Apps;

namespace Overhaul.Services.Updates;

public enum AppUpdateKind { Winget, WingetExplicit, Catalog }

/// <summary>Una app con versión nueva: de winget, o del catálogo con su instalador oficial (ArtCraft o GitHub).</summary>
public sealed record AppUpdateInfo(AppUpdateKind Kind, string Name, string Detail, WingetUpgrade? Winget, CatalogApp? App);

/// <summary>Lo que ha encontrado la búsqueda. NiniteApps: las apps del catálogo instaladas, por si winget no está.</summary>
public sealed record AppUpdateSearch(bool WingetAvailable, IReadOnlyList<AppUpdateInfo> Updates, IReadOnlyList<CatalogApp> NiniteApps);

/// <summary>
/// Actualizar las aplicaciones instaladas:
/// - winget, para todas las que conoce (que son la mayoría, se hayan instalado como se hayan instalado);
/// - ArtCraft y las de GitHub del catálogo (Hydra Launcher), comparando la versión instalada con la última publicada
///   (winget no las tiene);
/// - Ninite, de respaldo, para las apps del catálogo si winget no está disponible (Windows recién instalado).
/// </summary>
internal static partial class AppUpdates
{
    public static async Task<AppUpdateSearch> SearchAsync(TaskContext context)
    {
        var token = context.Token;
        var updates = new List<AppUpdateInfo>();

        context.Report("Buscando actualizaciones con winget…", 0);
        var winget = Winget.FindExecutable();
        if (winget is null)
        {
            Log.Warning("winget no está disponible en este equipo: en un Windows recién instalado aparece cuando la Microsoft Store actualiza el «Instalador de aplicaciones».");
        }
        else
        {
            foreach (var upgrade in await Winget.ListUpgradesAsync(winget, token))
            {
                updates.Add(new AppUpdateInfo(upgrade.RequiresExplicit ? AppUpdateKind.WingetExplicit : AppUpdateKind.Winget,
                    upgrade.Name, $"{upgrade.Version} → {upgrade.Available}", upgrade, null));
            }
        }

        context.Report("Comprobando las apps de ArtCraft y del catálogo…", 60);
        var catalog = (await AppCatalog.LoadAsync(token)).SelectMany(c => c.Apps).ToList();
        var installed = InstalledPrograms.ReadWithVersions();

        // Solo las de ArtCraft y GitHub: las de winget y la Store ya salen en la lista de winget, y las apps de NVIDIA y
        // AMD se actualizan solas (y, con ellas, los drivers).
        foreach (var app in catalog.Where(a => a.Source is AppSource.ArtCraft or AppSource.GitHub))
        {
            if (installed.FirstOrDefault(p => app.Detect.IsMatch(p.Name)) is not { } program) continue;
            try
            {
                var latest = await AppInstaller.LatestVersionAsync(app, token);
                if (IsNewer(latest, program.Version))
                {
                    updates.Add(new AppUpdateInfo(AppUpdateKind.Catalog, app.Name,
                        $"{(program.Version.Length > 0 ? program.Version : "versión desconocida")} → {latest} · {app.SourceName}", null, app));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning($"{app.Name}: no se ha podido comprobar si hay versión nueva: {ex.Message}");
            }
        }

        var installedNames = installed.Select(p => p.Name).ToList();
        var niniteApps = catalog.Where(a => a.Source == AppSource.Ninite && InstalledPrograms.IsInstalled(a, installedNames)).ToList();
        return new AppUpdateSearch(winget is not null, updates, niniteApps);
    }

    /// <summary>Actualiza las apps una a una e informa del resultado de cada una en cuanto se conoce.</summary>
    public static async Task UpdateAsync(IReadOnlyList<AppUpdateInfo> updates, TaskContext context,
        Action<AppUpdateInfo, bool, string> reported)
    {
        var winget = updates.Any(u => u.Winget is not null) ? Winget.FindExecutable() : null;
        for (var i = 0; i < updates.Count; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            var update = updates[i];
            var start = i * 100.0 / updates.Count;
            var share = 100.0 / updates.Count;
            bool succeeded;
            string message;

            if (update.App is { } app)
            {
                var result = await AppInstaller.UpdateAsync(app, context, start, share);
                succeeded = result.Outcome == InstallOutcome.Installed;
                message = succeeded ? $"Actualizada. {result.Detail}" : result.Detail;
            }
            else if (update.Winget is { } upgrade && winget is not null)
            {
                context.Report($"Actualizando {i + 1} de {updates.Count}: {update.Name}", start);
                bool reboot;
                (succeeded, reboot, message) = await Winget.UpgradeAsync(winget, upgrade);
                if (succeeded && reboot) Log.Info($"{update.Name} pide reiniciar el equipo para terminar.");
            }
            else
            {
                (succeeded, message) = (false, "winget ya no está disponible");
            }

            if (succeeded) Log.Success($"{update.Name}: {(message.Length > 0 ? char.ToLowerInvariant(message[0]) + message[1..] : "").TrimEnd('.')}.");
            else Log.Warning($"{update.Name}: {message}.");
            reported(update, succeeded, message);
        }
        context.Report("Terminado", 100);
    }

    /// <summary>Si la versión disponible es mayor que la instalada (comparando solo los números: 1.2.10 &gt; 1.2.9).</summary>
    private static bool IsNewer(string available, string installed)
    {
        if (ParseVersion(available) is not { } newer) return false;
        if (ParseVersion(installed) is not { } current) return true; // Sin versión instalada conocida: mejor ofrecerla.
        return newer > current;
    }

    private static Version? ParseVersion(string text)
    {
        var match = VersionNumber().Match(text);
        if (!match.Success) return null;
        var value = match.Value.Contains('.') ? match.Value : match.Value + ".0";
        return Version.TryParse(value, out var version) ? version : null;
    }

    [GeneratedRegex(@"\d+(?:\.\d+){0,3}")]
    private static partial Regex VersionNumber();
}
