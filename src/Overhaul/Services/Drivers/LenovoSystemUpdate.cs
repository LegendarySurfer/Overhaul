using System.Diagnostics;
using System.IO;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>
/// Lenovo System Update, la herramienta de Lenovo para los drivers, la BIOS y el firmware de los ThinkPad, ThinkCentre y
/// ThinkStation. Si falta, se instala con winget (Lenovo.SystemUpdate). Se maneja con tvsu.exe en modo línea de comandos
/// (guía de despliegue de System Update): /CM -search R -action INSTALL -packagetypes … -noreboot -noicon -nolicense.
/// No sabe decir qué hay sin enseñar su ventana, así que no se busca: se elige qué tipos instalar y él instala lo
/// recomendado de cada uno. Con -exporttowmi deja lo que ha instalado en WMI (root\Lenovo, Lenovo_Updates), y de ahí se
/// saca qué ha hecho.
/// </summary>
internal sealed class LenovoSystemUpdate : IOemTool
{
    private const string WmiScope = @"root\Lenovo";

    public string Name => "Lenovo System Update";

    public string Description =>
        "la herramienta oficial de Lenovo para los ThinkPad, ThinkCentre y ThinkStation: los drivers, la BIOS, el firmware y los programas de Lenovo para este modelo";

    public string Intro =>
        "Lenovo System Update no dice qué hay antes de instalar: marca qué quieres y él instala lo que Lenovo recomienda para " +
        "este modelo. Si no está instalado, primero se instala con winget.";

    public bool ListsUpdates => false;
    public bool InstallsByKind => false;

    // El Id es el número de tipo de paquete de System Update (-packagetypes): 1 programas, 2 drivers, 3 BIOS, 4 firmware.
    public IReadOnlyList<OemUpdate> Choices { get; } =
    [
        new("2", "Drivers", OemKind.Driver, "", "", "", null, null, "Los de las piezas del equipo que tengan versión nueva"),
        new("3", "BIOS", OemKind.Bios, "", "", "", null, null,
            "Si hay versión nueva. Lenovo avisa y reinicia el equipo para instalarla: con el cargador puesto y sin apagarlo"),
        new("4", "Firmware", OemKind.Firmware, "", "", "", null, null,
            "El de piezas como el disco, la base o el lector de huellas. Puede reiniciar el equipo"),
        new("1", "Programas de Lenovo", OemKind.Software, "", "", "", null, null, "Commercial Vantage, los de las teclas de función y demás"),
    ];

    public Task<IReadOnlyList<OemUpdate>> ScanAsync(TaskContext context, bool updateTool = true) => Task.FromResult(Choices);

    private static string? Find() => OemDrivers.FirstExisting(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Lenovo\System Update\tvsu.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Lenovo\System Update\tvsu.exe"));

    public async Task<OemInstall> InstallAsync(IReadOnlyList<OemUpdate> updates, TaskContext context)
    {
        var tvsu = await OemDrivers.EnsureInstalledAsync(Name, "Lenovo.SystemUpdate", Find, context);
        var types = string.Join(",", updates.Select(u => u.Id).Order());
        // Tipos de reinicio de los paquetes: 3 = hay que reiniciar (con -noreboot, lo hace el usuario); 1 y 5 = el paquete
        // reinicia el equipo (la BIOS y algunos firmware), con aviso. El 4 (apagar) no se incluye nunca.
        var reboot = updates.Any(u => u.Kind is OemKind.Bios or OemKind.Firmware) ? "1,3,5" : "3";
        var before = History();

        context.Report("Lenovo System Update está buscando e instalando… Puede tardar bastante. No apagues el equipo.");
        var code = await OemDrivers.RunAsync(tvsu,
            ["/CM", "-search", "R", "-action", "INSTALL", "-includerebootpackages", reboot, "-packagetypes", types,
             "-noreboot", "-noicon", "-nolicense", "-exporttowmi"],
            context, TimeSpan.FromHours(3), cancellable: false);
        // tvsu.exe puede dejar el trabajo a Tvsukernel.exe y terminar antes: se espera también a ese.
        await WaitForKernelAsync(TimeSpan.FromHours(3));
        Log.Debug($"Lenovo System Update ha terminado con el código {code}.");

        // Antes de la primera vez con -exporttowmi puede no existir ni la clase: entonces todo lo que haya es de ahora.
        var installed = History()?.Where(entry => before?.Contains(entry) != true).ToList();
        var notes = new List<string>();
        if (installed is null)
        {
            notes.Add("Lenovo System Update ha terminado, pero no ha dejado la lista de lo que ha instalado: ábrelo para ver su historial.");
        }
        else if (installed.Count == 0)
        {
            notes.Add("Lenovo System Update no ha instalado nada: este equipo ya tenía todo lo que Lenovo recomienda de lo marcado.");
        }
        else
        {
            notes.Add($"Lenovo System Update ha instalado: {string.Join("; ", installed)}.");
        }
        foreach (var note in notes) Log.Info(note);

        var nothing = installed is { Count: 0 };
        if (code != 0)
        {
            // Si no ha instalado nada, el código es la única pista: se da como fallo para que se vea y se pueda repetir.
            if (installed is not { Count: > 0 })
            {
                Log.Warning($"Lenovo System Update ha terminado con el código {code} y no ha instalado nada.");
                return OemDrivers.All(updates, UpdateItemState.Failed, $"Lenovo System Update ha terminado con el código {code}: ábrelo para ver qué ha pasado");
            }
            notes.Add($"Lenovo System Update ha terminado con el código {code}: puede que algo no se haya instalado. Ábrelo para ver su historial.");
            Log.Warning(notes[^1]);
        }
        return new OemInstall(updates.Select(u => new OemResult(u, UpdateItemState.Installed,
            u.Kind is OemKind.Bios or OemKind.Firmware && !nothing
                ? "Hecho: si había algo nuevo, el equipo se reiniciará para instalarlo"
                : "Hecho")).ToList(), notes);
    }

    private static async Task WaitForKernelAsync(TimeSpan timeout)
    {
        var limit = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(5));
        while (limit.Elapsed < timeout)
        {
            var running = Process.GetProcessesByName("Tvsukernel");
            var any = running.Length > 0;
            foreach (var process in running) process.Dispose();
            if (!any) return;
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
        Log.Warning("Lenovo System Update sigue trabajando tras 3 horas: Overhaul deja de esperarlo.");
    }

    /// <summary>
    /// Lo que Lenovo System Update ha dejado en WMI con -exporttowmi, un texto por paquete («Intel Graphics Driver 31.0 ·
    /// Installed»), o null si no hay nada que leer. Las propiedades de la clase no están documentadas: se usan las que
    /// tengan nombre de título, versión y estado.
    /// </summary>
    private static HashSet<string>? History()
    {
        var rows = Wmi.Query("SELECT * FROM Lenovo_Updates", WmiScope);
        if (rows.Count == 0) return null;
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            string Find(params string[] words) => row.Names
                .Where(n => words.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .Select(row.Text).FirstOrDefault(t => t.Length > 0) ?? "";
            var title = Find("Title", "Name", "Description", "PackageID", "Id");
            if (title.Length == 0) continue;
            entries.Add(string.Join(" · ", new[] { title, Find("Version"), Find("Status", "Result") }.Where(p => p.Length > 0)));
        }
        return entries;
    }
}
