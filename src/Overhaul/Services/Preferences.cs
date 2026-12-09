using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Overhaul.Services;

public enum AppTheme { System, Light, Dark }

/// <summary>
/// Preferencias de Overhaul, en datos\ajustes\ajustes.json junto al programa (viajan con el USB). Se guardan en cuanto cambian.
/// </summary>
public sealed class Preferences : INotifyPropertyChanged
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static Preferences Current { get; } = Load();

    private bool _alwaysOnTop;
    private bool _fadeWhenInactive;
    private AppTheme _theme;
    private bool _checkForUpdates = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>La ventana queda por encima de las demás (salvo de los programas que abre Overhaul, ver WindowPin).</summary>
    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set => Set(ref _alwaysOnTop, value);
    }

    /// <summary>Experimental: con «Siempre visible», la ventana se vuelve semitransparente mientras se usa otra.</summary>
    public bool FadeWhenInactive
    {
        get => _fadeWhenInactive;
        set => Set(ref _fadeWhenInactive, value);
    }

    public AppTheme Theme
    {
        get => _theme;
        set => Set(ref _theme, value);
    }

    /// <summary>Al abrir Overhaul, busca en GitHub si hay una versión nueva (como mucho cada pocas horas).</summary>
    public bool CheckForUpdates
    {
        get => _checkForUpdates;
        set => Set(ref _checkForUpdates, value);
    }

    private static string FilePath => Path.Combine(AppPaths.Config, "ajustes.json");

    private sealed record Saved(bool AlwaysOnTop = false, bool FadeWhenInactive = false, AppTheme Theme = AppTheme.System,
        bool CheckForUpdates = true);

    private static Preferences Load()
    {
        var preferences = new Preferences();
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath), Json) is { } saved)
            {
                preferences._alwaysOnTop = saved.AlwaysOnTop;
                preferences._fadeWhenInactive = saved.FadeWhenInactive;
                preferences._theme = Enum.IsDefined(saved.Theme) ? saved.Theme : AppTheme.System;
                preferences._checkForUpdates = saved.CheckForUpdates;
            }
        }
        catch (Exception ex)
        {
            // Un ajustes.json dañado no impide abrir Overhaul: se usan los valores por defecto.
            Log.Warning($"No se han podido leer los ajustes guardados ({ex.Message}): se usan los de por defecto.");
        }
        return preferences;
    }

    private void Save()
    {
        try
        {
            AppPaths.Ensure(AppPaths.Config);
            var saved = new Saved(_alwaysOnTop, _fadeWhenInactive, _theme, _checkForUpdates);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(saved, Json), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Warning($"No se han podido guardar los ajustes: {ex.Message}");
        }
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Save();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
