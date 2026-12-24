using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using Overhaul.Services.Apps;

namespace Overhaul.Services.Updates;

/// <summary>Estado de la sección Actualizar › Aplicaciones.</summary>
public sealed class AppUpdatesState : INotifyPropertyChanged
{
    public static AppUpdatesState Current { get; } = new();

    private List<UpdateItem> _items = [];
    private IReadOnlyList<CatalogApp> _niniteApps = [];
    private bool _searching;

    private AppUpdatesState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.IsIdleAndOnline) or nameof(TaskManager.RunningLanes)) NotifyAll();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<UpdateGroup> Groups { get; private set; } = [];
    public bool HasSearched { get; private set; }
    public bool WingetAvailable { get; private set; } = true;
    public bool WingetMissing => HasSearched && !WingetAvailable;
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;

    public bool HasUpdates => _items.Count > 0;
    /// <summary>Hasta la primera búsqueda sale «Buscar actualizaciones»; después, «Buscar otra vez».</summary>
    public bool NeedsSearch => !HasSearched;
    public bool IsUpToDate => HasSearched && WingetAvailable && _items.Count == 0 && !_searching;

    public int SelectedCount => _items.Count(i => i.IsChecked);
    public bool CanSearch => !_searching && TaskManager.Current.CanStartOnline(Checks.CheckLanes.Apps);
    public bool CanUpdate => SelectedCount > 0 && TaskManager.Current.IsIdleAndOnline;
    public string UpdateText => SelectedCount > 0 ? $"Actualizar {SelectedCount}" : "Actualizar";

    public bool CanUseNinite => WingetMissing && _niniteApps.Count > 0 && TaskManager.Current.IsIdleAndOnline;
    public string NiniteText => _niniteApps.Count switch
    {
        0 => "Actualizar con Ninite",
        1 => "Actualizar 1 app con Ninite",
        var n => $"Actualizar {n} apps con Ninite",
    };

    public string SummaryText
    {
        get
        {
            if (_searching) return "Buscando versiones nuevas de las aplicaciones instaladas…";
            if (!HasSearched) return "Pulsa «Buscar actualizaciones» para ver qué aplicaciones tienen una versión nueva.";
            if (_items.Count == 0) return WingetAvailable ? "Todas las aplicaciones están al día." : "winget no está disponible todavía.";
            var pending = _items.Count(i => i.CanSelect);
            if (pending == 0) return "Todas las aplicaciones encontradas están actualizadas.";
            return $"{MachineInfo.Plural(pending, "aplicación con versión nueva", "aplicaciones con versión nueva")} · {MachineInfo.Plural(SelectedCount, "marcada", "marcadas")}.";
        }
    }

    public async Task SearchAsync()
    {
        // Antes de tocar nada: si ya está buscando, o choca con otra tarea, no se empieza (y no se borra lo que hay).
        if (!CanSearch) return;
        AppUpdateSearch? found = null;
        var error = "";
        _searching = true;
        Error = "";
        NotifyAll();

        var outcome = await TaskManager.Current.RunOnlineAsync("Buscar actualizaciones de aplicaciones", async context =>
        {
            try
            {
                found = await AppUpdates.SearchAsync(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
        }, lane: Checks.CheckLanes.Apps);

        _searching = false;
        if (outcome == TaskOutcome.Completed && found is not null)
        {
            HasSearched = true;
            WingetAvailable = found.WingetAvailable;
            _niniteApps = found.NiniteApps;
            _items = found.Updates.Select(NewItem).ToList();
            Groups = new[]
                {
                    new UpdateGroup("Con versión nueva", "Las instaladas que tienen una versión más nueva. Si alguna está abierta, ciérrala antes de actualizar.",
                        _items.Where(i => ((AppUpdateInfo)i.Source).Kind != AppUpdateKind.WingetExplicit).ToList()),
                    new UpdateGroup("Solo a propósito", "Su autor pide actualizarlas solo cuando lo decidas tú, porque pueden cambiar cosas importantes.",
                        _items.Where(i => ((AppUpdateInfo)i.Source).Kind == AppUpdateKind.WingetExplicit).ToList()),
                }
                .Where(g => g.Items.Count > 0)
                .ToList();
            Log.Info(_items.Count == 0
                ? WingetAvailable ? "Todas las aplicaciones están al día." : "Sin winget no se pueden buscar las actualizaciones de todas las aplicaciones."
                : $"Aplicaciones con versión nueva: {string.Join(", ", _items.Select(i => i.Title))}.");
        }
        else if (outcome == TaskOutcome.Failed)
        {
            // Los motivos llegan en minúscula («no se ha podido leer…»); winget va siempre en minúscula.
            var reason = error.TrimEnd('.');
            Error = reason.Length == 0 ? "No se ha podido buscar. El detalle está en el registro."
                : reason.StartsWith("winget", StringComparison.Ordinal) ? $"{reason}." : $"{MachineInfo.Capitalize(reason)}.";
        }
        NotifyAll();
        if (outcome == TaskOutcome.Completed) RecordCheck();
    }

    private UpdateItem NewItem(AppUpdateInfo update)
    {
        var cut = update.Winget is { IsIdCut: true };
        var item = new UpdateItem(update.Name, update.Detail, update, update.Kind != AppUpdateKind.WingetExplicit && !cut, SelectionChanged);
        if (cut)
        {
            // Con el Id recortado winget no la encontraría: se enseña, pero sin casilla.
            item.State = UpdateItemState.Manual;
            item.Result = "winget no da su nombre completo: actualízala desde la propia app";
        }
        return item;
    }

    /// <summary>Apunta para Inicio qué aplicaciones tienen versión nueva (después de buscar o de actualizar).</summary>
    private void RecordCheck()
    {
        if (!HasSearched) return;
        var pending = _items.Count(i => i.CanSelect);
        Checks.CheckResults.Record(Checks.CheckResults.Apps,
            pending > 0 || !WingetAvailable ? Checks.CheckStatus.Warning : Checks.CheckStatus.Good,
            pending > 0 ? $"{MachineInfo.Plural(pending, "aplicación con versión nueva", "aplicaciones con versión nueva")}."
            : !WingetAvailable ? "Sin winget no se han podido revisar todas las aplicaciones."
            : "Todas las aplicaciones están al día.");
    }

    public async Task UpdateAsync()
    {
        var selected = _items.Where(i => i.IsChecked).ToList();
        if (selected.Count == 0) return;

        var dispatcher = Application.Current.Dispatcher;
        var succeeded = 0;
        var failed = 0;
        foreach (var item in selected) item.Result = "";

        var name = selected.Count == 1 ? $"Actualizar {selected[0].Title}" : $"Actualizar {selected.Count} aplicaciones";
        await TaskManager.Current.RunOnlineAsync(name, context =>
            AppUpdates.UpdateAsync(selected.Select(i => (AppUpdateInfo)i.Source).ToList(), context, (update, ok, message) =>
            {
                if (ok) Interlocked.Increment(ref succeeded);
                else Interlocked.Increment(ref failed);
                dispatcher.Invoke(() =>
                {
                    if (_items.FirstOrDefault(i => ReferenceEquals(i.Source, update)) is not { } item) return;
                    item.State = ok ? UpdateItemState.Installed : UpdateItemState.Failed;
                    item.Result = ok ? message : $"No se ha podido actualizar: {message}";
                    NotifyAll();
                });
            }));

        if (succeeded + failed > 0)
        {
            var summary = $"Aplicaciones: {MachineInfo.Plural(succeeded, "actualizada", "actualizadas")}" + (failed > 0 ? $", {failed} con error" : "");
            if (failed > 0) Log.Warning(summary + ".");
            else Log.Success(summary + ".");
            RecordCheck();
        }
    }

    /// <summary>Sin winget: Ninite actualiza las apps del catálogo que estén instaladas (las demás, no).</summary>
    public async Task UpdateWithNiniteAsync()
    {
        var apps = _niniteApps;
        if (apps.Count == 0) return;
        await TaskManager.Current.RunOnlineAsync("Actualizar aplicaciones con Ninite", context => AppInstaller.UpdateWithNiniteAsync(apps, context));
    }

    private void SelectionChanged()
    {
        foreach (var name in new[] { nameof(SelectedCount), nameof(CanUpdate), nameof(UpdateText), nameof(SummaryText) })
        {
            Notify(name);
        }
    }

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
