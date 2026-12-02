using Microsoft.Win32;

namespace Overhaul.Services.Apps;

/// <summary>Programas instalados según el registro de Windows (la lista de "Aplicaciones instaladas").</summary>
public static class InstalledPrograms
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Nombres de los programas instalados para todos los usuarios (64 y 32 bits) y para el usuario actual.</summary>
    public static List<string> Read()
    {
        var names = new List<string>();
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                     (RegistryHive.CurrentUser, RegistryView.Default),
                 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(UninstallKey);
                if (uninstall is null) continue;
                foreach (var subKeyName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(subKeyName);
                        if (entry?.GetValue("DisplayName") is string name && name.Trim().Length > 0) names.Add(name.Trim());
                    }
                    catch (Exception)
                    {
                        // Una entrada sin permisos de lectura: se ignora.
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"No se ha podido leer la lista de programas ({hive}, {view}): {ex.Message}");
            }
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsInstalled(CatalogApp app, IReadOnlyCollection<string> installed) =>
        installed.Any(name => app.Detect.IsMatch(name));
}
