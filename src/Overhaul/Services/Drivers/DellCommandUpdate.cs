using System.IO;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>
/// Dell Command | Update, la herramienta de Dell para los drivers, la BIOS y el firmware de sus equipos profesionales.
/// Si falta, se instala con winget (Dell.CommandUpdate.Universal). Se maneja con dcu-cli.exe:
/// - Buscar: /scan -report=carpeta deja la lista en DCUApplicableUpdates.xml.
/// - Instalar: /applyUpdates -updateType=… -reboot=disable. No deja elegir una a una, solo por tipos (bios, firmware,
///   driver, application, others): al marcar una se marcan todas las de su tipo.
/// Los códigos de salida son los de la tabla oficial de Dell («Command Line Interface Error codes»). Desde la versión 5,
/// el informe y el registro no pueden ir en ProgramData (código 107, «reserved folder»): van en %TEMP%\Overhaul.
/// </summary>
internal sealed class DellCommandUpdate : IOemTool
{
    public string Name => "Dell Command | Update";

    public string Description =>
        "la herramienta oficial de Dell para sus equipos profesionales: los drivers, la BIOS, el firmware y los programas de Dell para este modelo";

    public string Intro =>
        "Pulsa «Buscar» para ver qué tiene Dell para este equipo. Si Dell Command | Update no está instalado, primero se instala con winget.";

    public bool ListsUpdates => true;
    public bool InstallsByKind => true;
    public IReadOnlyList<OemUpdate> Choices => [];

    private static string? Find() => OemDrivers.FirstExisting(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Dell\CommandUpdate\dcu-cli.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Dell\CommandUpdate\dcu-cli.exe"));

    public string? SetupNeeded => Find() is null ? "Antes de buscar se instala Dell Command | Update con winget." : null;

    private Task<string> EnsureAsync(TaskContext context) =>
        OemDrivers.EnsureInstalledAsync(Name, "Dell.CommandUpdate.Universal", Find, context);

    /// <summary>Dell Command | Update solo se instala si no está (no se actualiza aquí), así que updateTool no cambia nada.</summary>
    public async Task<IReadOnlyList<OemUpdate>> ScanAsync(TaskContext context, bool updateTool = true)
    {
        var cli = await EnsureAsync(context);
        var work = OemDrivers.WorkFolder("dell-buscar", inTemp: true);
        var log = Path.Combine(work, "buscar.log");
        try
        {
            context.Report("Dell Command | Update está analizando el equipo… Puede tardar unos minutos.");
            var code = await OemDrivers.RunAsync(cli, ["/scan", "-silent", $"-report={work}", $"-outputLog={log}"],
                context, TimeSpan.FromMinutes(30), cancellable: true);
            if (code == 500) return [];
            if (code != 0)
            {
                OemDrivers.KeepLog(log, "dell-buscar");
                throw code == 7
                    ? new OemUnsupportedException("Dell Command | Update no admite este modelo. Para este equipo, instala Dell SupportAssist desde la Microsoft Store.")
                    : new InvalidOperationException(ErrorText(code));
            }

            var updates = OemReports.ReadDellCommandUpdate(work);
            if (updates is { Count: > 0 }) return updates;

            // Dice que hay actualizaciones pero no deja la lista: se ofrece cada tipo, sin saber cuántas hay de cada uno.
            OemDrivers.KeepLog(log, "dell-buscar");
            Log.Warning("Dell Command | Update ha encontrado actualizaciones, pero no ha dejado la lista: se ofrecen por tipos.");
            return ByKind;
        }
        finally
        {
            OemDrivers.TryDeleteFolder(work);
        }
    }

    private static readonly IReadOnlyList<OemUpdate> ByKind =
    [
        new("tipo:driver", "Drivers", OemKind.Driver, "", "", "", null, null, "Los que Dell tenga para este equipo (Dell no ha dado la lista)"),
        new("tipo:bios", "BIOS", OemKind.Bios, "", "", "", null, null, "Si Dell tiene una versión nueva"),
        new("tipo:firmware", "Firmware", OemKind.Firmware, "", "", "", null, null, "Si Dell tiene alguno nuevo"),
        new("tipo:application", "Programas de Dell", OemKind.Software, "", "", "", null, null, "Si Dell tiene alguno nuevo"),
    ];

    public async Task<OemInstall> InstallAsync(IReadOnlyList<OemUpdate> updates, TaskContext context)
    {
        var cli = await EnsureAsync(context);
        var types = updates.Select(u => OemReports.DellUpdateType(u.Kind)).Distinct().ToList();
        var work = OemDrivers.WorkFolder("dell-instalar", inTemp: true);
        var log = Path.Combine(work, "instalar.log");
        try
        {
            context.Report($"Dell Command | Update está instalando ({string.Join(", ", types)})… No apagues el equipo.");
            var code = await OemDrivers.RunAsync(cli,
                ["/applyUpdates", "-silent", "-reboot=disable", $"-updateType={string.Join(",", types)}", $"-outputLog={log}"],
                context, TimeSpan.FromHours(3), cancellable: false);
            if (code is not (0 or 1)) OemDrivers.KeepLog(log, "dell-instalar");
            return code switch
            {
                0 => OemDrivers.All(updates, UpdateItemState.Installed, "Instalada"),
                1 => OemDrivers.All(updates, UpdateItemState.NeedsReboot, "Instalada: falta reiniciar"),
                500 => OemDrivers.All(updates, UpdateItemState.Installed, "Ya no hace falta: Dell ya no la propone"),
                _ => OemDrivers.All(updates, UpdateItemState.Failed, MachineInfo.Capitalize(ErrorText(code))),
            };
        }
        finally
        {
            OemDrivers.TryDeleteFolder(work);
        }
    }

    private static string ErrorText(int code) => code switch
    {
        2 => "Dell Command | Update ha tenido un error desconocido (código 2)",
        3 => "Dell Command | Update dice que este equipo no es de Dell (código 3)",
        4 => "Dell Command | Update necesita que Overhaul se ejecute como administrador",
        5 => "hay un reinicio pendiente de una instalación anterior: reinicia el equipo y vuelve a intentarlo",
        6 => "Dell Command | Update ya está abierto: ciérralo y vuelve a intentarlo",
        7 => "Dell Command | Update no admite este modelo",
        8 => "no se ha elegido ningún tipo de actualización (código 8)",
        >= 100 and <= 113 => $"Dell Command | Update no ha aceptado la orden (código {code}); el detalle está en el registro",
        501 => "Dell Command | Update no ha podido averiguar qué actualizaciones hay (código 501): vuelve a intentarlo",
        502 or 1001 => "Dell Command | Update se ha cancelado",
        503 or 1002 => "Dell Command | Update no ha podido descargar (revisa la conexión a internet)",
        1000 => "Dell Command | Update no ha podido leer el resultado de la instalación (código 1000)",
        3000 => "el servicio de Dell Command | Update no está en marcha (código 3000)",
        3001 => "falta el servicio de Dell Command | Update: desinstálalo en Configuración › Aplicaciones y vuelve a buscar, que Overhaul lo instala de nuevo (código 3001)",
        3002 => "el servicio de Dell Command | Update está desactivado (código 3002)",
        3003 => "el servicio de Dell Command | Update está ocupado: inténtalo en unos minutos (código 3003)",
        3004 => "Dell Command | Update se está actualizando a sí mismo: inténtalo en unos minutos (código 3004)",
        3005 => "Dell Command | Update está instalando actualizaciones pendientes: inténtalo en unos minutos (código 3005)",
        _ => $"Dell Command | Update ha terminado con el código {code}",
    };

}
