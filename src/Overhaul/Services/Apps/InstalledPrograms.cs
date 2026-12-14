using Microsoft.Win32;
using Windows.Management.Deployment;

namespace Overhaul.Services.Apps;

/// <summary>Un programa instalado: su nombre y su versión (vacía si no la declara).</summary>
public sealed record InstalledProgram(string Name, string Version);

/// <summary>
/// Programas instalados según el registro de Windows (la lista de "Aplicaciones instaladas") y los paquetes de la
/// Microsoft Store del usuario.
/// </summary>
public static class InstalledPrograms
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Prefijo de los paquetes de la Store en la lista de Read: «paquete:» + nombre de familia.</summary>
    public const string PackagePrefix = "paquete:";

    /// <summary>
    /// Nombres de los programas instalados para todos los usuarios (64 y 32 bits) y para el usuario actual, más los paquetes
    /// de la Store del usuario («paquete:E046963F.LenovoCompanion_k1h2ywk1493x8»), que no están en el registro.
    /// </summary>
    public static List<string> Read() =>
        ReadWithVersions().Select(p => p.Name).Concat(ReadPackages()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static List<string> ReadPackages()
    {
        try
        {
            return new PackageManager().FindPackagesForUser("").Select(p => PackagePrefix + p.Id.FamilyName).ToList();
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido leer la lista de paquetes de la Store: {ex.Message}");
            return [];
        }
    }

    /// <summary>Como Read, pero con la versión de cada programa.</summary>
    public static List<InstalledProgram> ReadWithVersions()
    {
        var programs = new List<InstalledProgram>();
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
                        if (entry?.GetValue("DisplayName") is string name && name.Trim().Length > 0)
                        {
                            programs.Add(new InstalledProgram(name.Trim(), (entry.GetValue("DisplayVersion") as string ?? "").Trim()));
                        }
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
        return programs;
    }

    public static bool IsInstalled(CatalogApp app, IReadOnlyCollection<string> installed) =>
        installed.Any(name => app.Detect.IsMatch(name));
}
