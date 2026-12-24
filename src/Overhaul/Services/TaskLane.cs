namespace Overhaul.Services;

/// <summary>Lo de Windows que usa una tarea y que no admite dos usos a la vez.</summary>
[Flags]
public enum TaskUses
{
    None = 0,

    /// <summary>El servicio de Windows Update y TrustedInstaller: buscar actualizaciones o drivers, y DISM.</summary>
    WindowsUpdate = 1 << 0,

    /// <summary>Mucho trabajo en el disco de Windows: revisar los discos y comprobar los archivos de Windows.</summary>
    SystemDisk = 1 << 1,

    /// <summary>
    /// Revisar los discos frente a las instalaciones de la Store: con varios GB escribiéndose en C:, la revisión puede
    /// acabar en «disco muy ocupado».
    /// </summary>
    DiskScan = 1 << 2,

    /// <summary>winget y el Instalador de aplicaciones (que trae winget y que la Store puede actualizar).</summary>
    Winget = 1 << 3,

    /// <summary>Todo: no va con ninguna otra tarea.</summary>
    All = ~0,
}

/// <summary>
/// Con qué puede ir a la vez una tarea. Lo de siempre (instalar, Backup, preparar un USB, Ebook, IoT…) va en
/// <see cref="Exclusive"/>: sola, como antes. Las comprobaciones de Inicio tienen su carril (ver Checks.CheckLanes): dos
/// pueden ir a la vez si no usan lo mismo de Windows, y la misma no va dos veces a la vez.
/// </summary>
public sealed record TaskLane(string Name, TaskUses Uses)
{
    /// <summary>Lo de siempre: no va con ninguna otra tarea.</summary>
    public static readonly TaskLane Exclusive = new("", TaskUses.All);

    /// <summary>
    /// Si no pueden ir a la vez: comparten algo de Windows, son el mismo carril, o una de las dos lo usa todo (aunque la
    /// otra no use nada).
    /// </summary>
    public bool ConflictsWith(TaskLane other) =>
        Uses == TaskUses.All || other.Uses == TaskUses.All || (Uses & other.Uses) != 0 || Equals(other);
}
