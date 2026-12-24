namespace Overhaul.Services.Checks;

/// <summary>
/// El carril de cada comprobación de Inicio: lo que usa de Windows. Dos comprobaciones pueden ir a la vez si no usan lo
/// mismo; si no, la segunda espera. Se decidió revisando cada pareja:
/// <list type="bullet">
/// <item>El chequeo del equipo mide el procesador, la memoria y los discos: va siempre solo, o lo demás falsearía sus
/// medidas (y el dato falso se guardaría para la próxima comparación).</item>
/// <item>Windows Update, Drivers y los archivos de Windows (DISM) usan el servicio de Windows Update: de una en una.</item>
/// <item>Revisar los discos y comprobar los archivos de Windows cargan mucho C:: de una en una.</item>
/// <item>Aplicaciones, Drivers del fabricante (que puede instalar su herramienta con winget) y la Store (que puede
/// actualizar el propio winget) usan winget: de una en una.</item>
/// <item>Revisar los discos no va con las instalaciones de la Store, que escriben varios GB en C:.</item>
/// </list>
/// Lo que se mira al momento (espacio, licencia, antivirus, internet) no pasa por aquí: va con todo.
/// </summary>
public static class CheckLanes
{
    public static readonly TaskLane Health = new("salud", TaskUses.All);
    public static readonly TaskLane WindowsUpdate = new(CheckResults.WindowsUpdate, TaskUses.WindowsUpdate);
    public static readonly TaskLane Drivers = new(CheckResults.Drivers, TaskUses.WindowsUpdate);
    public static readonly TaskLane Repair = new(CheckResults.Repair, TaskUses.WindowsUpdate | TaskUses.SystemDisk);
    public static readonly TaskLane DiskCheck = new(CheckResults.DiskCheck, TaskUses.SystemDisk | TaskUses.DiskScan);
    public static readonly TaskLane Apps = new(CheckResults.Apps, TaskUses.Winget);
    public static readonly TaskLane OemDrivers = new(CheckResults.OemDrivers, TaskUses.Winget);
    public static readonly TaskLane Store = new(CheckResults.Store, TaskUses.Winget | TaskUses.DiskScan);
}
