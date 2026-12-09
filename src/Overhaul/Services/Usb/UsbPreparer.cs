using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Overhaul.Services.Usb;

public enum VentoyAction { None, Install, Update }

/// <summary>
/// Lo que hay que hacer con un USB: Ventoy (instalar, que borra todo, o actualizar, que no), el nombre de la unidad
/// (null = no se cambia), carpetas y copia de Overhaul (a OverhaulFolder, relativa a la raíz del USB).
/// </summary>
public sealed record UsbPrepareOptions(
    VentoyAction Ventoy,
    bool Gpt,
    bool SecureBoot,
    string FileSystem,
    string? Label,
    bool CreateFolders,
    bool CopyOverhaul,
    string OverhaulFolder = "Overhaul")
{
    /// <summary>La carpeta del equipo con los archivos que tenía el USB (ver UsbBackup), para devolverlos; null si no se guardaron.</summary>
    public string? Backup { get; init; }

    /// <summary>Si hay algo que hacer antes de las descargas (con las descargas solas, no).</summary>
    public bool HasWork => Ventoy != VentoyAction.None || Label is not null || CreateFolders || CopyOverhaul;
}

/// <summary>
/// Prepara un USB: instala o actualiza Ventoy con su programa oficial (Ventoy2Disk.exe en modo línea de comandos), crea
/// ISOs\Windows e ISOs\Linux y copia la carpeta de Overhaul entera. Nunca toca un disco que no sea USB, el del sistema
/// ni el USB desde el que se ejecuta Overhaul: se vuelve a comprobar justo antes de empezar.
/// </summary>
public static class UsbPreparer
{
    private const string DoneFile = "cli_done.txt";
    private const string PercentFile = "cli_percent.txt";
    private const string LogFile = "cli_log.txt";

    /// <returns>La carpeta del USB con la copia de Overhaul, si se ha copiado entero; si no, null.</returns>
    public static async Task<string?> PrepareAsync(UsbDisk chosen, UsbPrepareOptions options, VentoyRelease? latest, TaskContext context)
    {
        // Actualizar Ventoy no borra nada y, en MBR, no toca la partición de datos: vale también para el USB desde el que se
        // ejecuta Overhaul. En GPT no: si falla, Ventoy acaba rehaciendo la tabla de particiones entera.
        var disk = Recheck(chosen, allowHost: options is { Ventoy: VentoyAction.Update, CopyOverhaul: false });
        if (disk.HostsOverhaul && disk.PartitionStyle != "MBR")
        {
            throw new InvalidOperationException($"{disk.Name} es GPT y Overhaul se está ejecutando desde él: para actualizar Ventoy, abre Overhaul desde otro sitio.");
        }
        Log.Info($"Preparar {Describe(disk)}: Ventoy {options.Ventoy switch { VentoyAction.Install => "se instala de cero", VentoyAction.Update => "se actualiza", _ => "se deja como está" }}" +
                 $"{(options.Label is { } label ? $", nombre «{label}»" : "")}" +
                 $"{(options.CreateFolders ? ", carpetas ISOs" : "")}{(options.CopyOverhaul ? ", copiar Overhaul" : "")}.");

        // Reparto de la barra: Ventoy (con su descarga si hace falta) hasta el 60 %, y la copia de Overhaul el resto. Si hay
        // que devolver los archivos que tenía el USB, eso es lo que más tarda: Ventoy hasta el 15 %.
        var restoring = options.Backup is not null;
        var ventoyShare = options.Ventoy == VentoyAction.None ? 0.0 : restoring ? 15.0 : options.CopyOverhaul ? 60.0 : 95.0;
        var restoreEnd = !restoring ? ventoyShare : options.CopyOverhaul ? 90.0 : 100.0;
        if (options.Ventoy != VentoyAction.None)
        {
            var ventoy = await EnsureVentoyAsync(latest, context, 0, ventoyShare * 0.2);
            // Sin internet se usa la versión descargada: nunca se «actualiza» a una igual o más antigua.
            if (options.Ventoy == VentoyAction.Update && disk.Ventoy.Version is { } installed && !VentoyDownloads.IsNewer(ventoy.Version, installed))
            {
                throw new InvalidOperationException($"{disk.Name} ya tiene Ventoy {installed} y la versión disponible es la {ventoy.Version}: no hay nada que actualizar.");
            }
            await RunVentoyAsync(ventoy, disk, options, context, ventoyShare * 0.2, ventoyShare * 0.8);
            disk = await WaitForVentoyAsync(disk, ventoy.Version, context);
        }

        if (options.Label is null && !options.CreateFolders && !options.CopyOverhaul && !restoring) return null;
        var root = DataRoot(disk)
                   ?? throw new InvalidOperationException("El USB no tiene ninguna unidad con letra donde escribir. Desenchúfalo, vuelve a enchufarlo y prueba otra vez sin instalar Ventoy.");

        if (options.Label is { } wanted) SetLabel(disk, root, wanted, context, ventoyShare);

        if (options.CreateFolders)
        {
            context.Report("Creando las carpetas ISOs\\Windows e ISOs\\Linux…", ventoyShare);
            Directory.CreateDirectory(Path.Combine(root, "ISOs", "Windows"));
            Directory.CreateDirectory(Path.Combine(root, "ISOs", "Linux"));
            Log.Info($"Carpetas {root}ISOs\\Windows e {root}ISOs\\Linux listas.");
        }

        // Lo que tenía el USB vuelve antes que Overhaul: si había una carpeta Overhaul antigua, la nueva queda por encima.
        if (options.Backup is { } backup)
        {
            await Task.Run(() => UsbBackup.Restore(backup, root, disk.Name, context, ventoyShare, restoreEnd - ventoyShare));
        }

        string? copied = null;
        if (options.CopyOverhaul)
        {
            var target = Path.Combine(root, options.OverhaulFolder);
            if (await Task.Run(() => CopyOverhaul(target, context, restoreEnd, 100 - restoreEnd))) copied = target;
        }

        Log.Success($"{disk.Name} listo en {root.TrimEnd('\\')}.");
        return copied;
    }

    /// <summary>
    /// Descarga las ISO pedidas en ISOs\Windows e ISOs\Linux del USB. Va aparte de PrepareAsync para que se pueda cancelar:
    /// el USB se vuelve a buscar porque, después de Ventoy, Windows lo monta de nuevo. Como no borra nada, también vale
    /// para el USB desde el que se ejecuta Overhaul.
    /// </summary>
    public static Task DownloadIsosAsync(UsbDisk chosen, IsoRequest request, TaskContext context)
    {
        var disk = Recheck(chosen, allowHost: true);
        var root = DataRoot(disk) ?? throw new InvalidOperationException($"{disk.Name} no tiene ninguna unidad con letra donde guardar las ISO.");
        return IsoDownloads.DownloadAsync(request, root, context);
    }

    // ---- Nombre de la unidad ----

    /// <summary>Los caracteres que Windows no admite en el nombre de una unidad (en FAT32, unos cuantos más).</summary>
    private const string ForbiddenInLabel = "\"*/:<>?\\|";
    private const string ForbiddenInFatLabel = "+,.;=[]";

    /// <summary>Cuántos caracteres admite el nombre de la unidad según el formato: FAT32 11, exFAT 15 y NTFS 32.</summary>
    public static int MaxLabelLength(string fileSystem) => fileSystem.ToUpperInvariant() switch
    {
        "NTFS" => 32,
        "EXFAT" => 15,
        _ => 11,
    };

    /// <summary>Por qué no vale un nombre para una unidad con ese formato, o null si vale.</summary>
    public static string? LabelError(string label, string fileSystem)
    {
        var fat = fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);
        var max = MaxLabelLength(fileSystem);
        if (label.Length > max) return $"En {fileSystem} el nombre admite como mucho {max} caracteres.";
        var forbidden = label.FirstOrDefault(c => char.IsControl(c) || ForbiddenInLabel.Contains(c) || (fat && ForbiddenInFatLabel.Contains(c)));
        if (forbidden != default)
        {
            return char.IsControl(forbidden) ? "El nombre tiene un carácter que no se admite." : $"El nombre no puede llevar «{forbidden}».";
        }
        if (fat && label.Any(c => c > 0x7F)) return "En FAT32 el nombre no puede llevar tildes, eñes ni otros caracteres especiales.";
        return null;
    }

    /// <summary>Pone nombre a la unidad de datos del USB (la que se ve en el Explorador). Si falla, se avisa y se sigue.</summary>
    private static void SetLabel(UsbDisk disk, string root, string label, TaskContext context, double percent)
    {
        var current = disk.Partitions.FirstOrDefault(p => p.Letter == root[0])?.Label ?? "";
        try
        {
            var drive = new DriveInfo(root);
            var format = drive.DriveFormat; // Lanza si la unidad no está lista (Windows aún la está montando).
            var fat = format.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);
            // En FAT32 Windows guarda el nombre en mayúsculas.
            if (string.Equals(current, label, fat ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
            if (LabelError(label, format) is { } error)
            {
                Log.Warning($"No se cambia el nombre de {root.TrimEnd('\\')} a «{label}»: {error}");
                return;
            }

            context.Report($"Poniendo el nombre «{label}» al USB…", percent);
            drive.VolumeLabel = label;
            Log.Info($"Nombre de {root.TrimEnd('\\')}: «{label}»{(current.Length > 0 ? $" (antes «{current}»)" : "")}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warning($"No se ha podido cambiar el nombre de {root.TrimEnd('\\')} a «{label}»: {ex.Message}");
        }
    }

    // ---- Comprobaciones de seguridad ----

    /// <summary>
    /// Vuelve a buscar el USB justo antes de tocarlo: debe seguir siendo el mismo (número, nombre, tamaño y número de serie),
    /// USB, no ser de solo lectura y (salvo allowHost, para lo que no borra nada) no ser el USB desde el que se ejecuta Overhaul.
    /// </summary>
    internal static UsbDisk Recheck(UsbDisk chosen, bool allowHost = false)
    {
        var disk = UsbDisks.Detect().FirstOrDefault(chosen.IsSameAs)
                   ?? throw new InvalidOperationException($"{chosen.Name} ya no está conectado o ha cambiado. Actualiza la lista y vuelve a elegirlo.");
        if (disk.IsReadOnly) throw new InvalidOperationException($"{disk.Name} está protegido contra escritura.");
        if (disk.HostsOverhaul && !allowHost) throw new InvalidOperationException($"Overhaul se está ejecutando desde {disk.Name}: ese USB no se puede preparar desde aquí.");
        return disk;
    }

    private static string Describe(UsbDisk disk) => $"{disk.Name} (disco {disk.Number}, {ByteSize.Capacity(disk.Size)})";

    // ---- Ventoy ----

    /// <summary>
    /// La versión de Ventoy que se va a usar: la última publicada, descargándola si aún no está en datos\descargas\ventoy. Sin conexión,
    /// la que ya esté descargada.
    /// </summary>
    private static async Task<LocalVentoy> EnsureVentoyAsync(VentoyRelease? latest, TaskContext context, double start, double share)
    {
        var local = VentoyDownloads.FindLocal();
        if (latest is not null && (local is null || VentoyDownloads.IsNewer(latest.Version, local.Version)))
        {
            return await VentoyDownloads.DownloadAsync(latest, new TaskContext(context.Token, new Scaled(context, start, share)));
        }
        return local ?? throw new InvalidOperationException("No hay ninguna versión de Ventoy descargada y no se ha podido consultar GitHub. Revisa la conexión a internet.");
    }

    /// <summary>
    /// Ejecuta Ventoy2Disk.exe VTOYCLI /I (instalar, borra todo) o /U (actualizar) sobre el disco. Se ejecuta desde una copia en
    /// la carpeta temporal del equipo: así no depende de dónde esté Overhaul (otro USB, una carpeta de red…) y sus archivos de
    /// resultado (cli_percent.txt, cli_done.txt y cli_log.txt) quedan junto a él. Al terminar, la copia se borra (el registro
    /// de Ventoy se guarda antes con los de Overhaul). No se puede interrumpir.
    /// </summary>
    private static async Task RunVentoyAsync(LocalVentoy ventoy, UsbDisk disk, UsbPrepareOptions options, TaskContext context, double start, double share)
    {
        var install = options.Ventoy == VentoyAction.Install;
        var verb = install ? "Instalando" : "Actualizando";
        context.Report($"{verb} Ventoy {ventoy.Version} en {disk.Name}…", start);

        var work = Path.Combine(Path.GetTempPath(), "Overhaul", "ventoy", ventoy.Version);
        try
        {
            CopyFolder(ventoy.Folder, work);
            foreach (var name in new[] { DoneFile, PercentFile, LogFile }) File.Delete(Path.Combine(work, name));

            var arguments = new List<string> { "VTOYCLI", install ? "/I" : "/U", $"/PhyDrive:{disk.Number}" };
            if (install && options.Gpt) arguments.Add("/GPT");
            if (!options.SecureBoot) arguments.Add("/NOSB");
            if (install) arguments.Add($"/FS:{options.FileSystem.ToUpperInvariant()}");
            Log.Info($"{VentoyDownloads.ExeName} {string.Join(' ', arguments)}");

            var startInfo = new ProcessStartInfo(Path.Combine(work, VentoyDownloads.ExeName))
            {
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"No se ha podido abrir {VentoyDownloads.ExeName}.");

            // Se sigue su progreso en cli_percent.txt hasta que termina. Si tarda demasiado no se corta (dejaría el USB a medias):
            // solo se deja de esperar.
            var limit = DateTime.UtcNow.AddMinutes(20);
            string? done = null;
            DateTime? doneAt = null;
            while (!process.HasExited)
            {
                if (DateTime.UtcNow > limit)
                {
                    throw new TimeoutException("Ventoy no ha terminado en 20 minutos. Desenchufa el USB, vuelve a enchufarlo y comprueba cómo ha quedado.");
                }
                await Task.Delay(500);
                if (int.TryParse(ReadShared(Path.Combine(work, PercentFile))?.Trim(), out var percent) && percent is >= 0 and <= 100)
                {
                    context.Report($"{verb} Ventoy {ventoy.Version} en {disk.Name}: {percent} %", start + share * percent / 100);
                }
                // Si ya ha dejado el resultado y no se cierra en unos segundos, se da por acabado.
                if ((done ??= ReadShared(Path.Combine(work, DoneFile))) is not null && DateTime.UtcNow - (doneAt ??= DateTime.UtcNow) > TimeSpan.FromSeconds(10)) break;
            }
            done ??= ReadShared(Path.Combine(work, DoneFile));
            var exitCode = process.HasExited ? process.ExitCode.ToString(CultureInfo.InvariantCulture) : "sigue abierto";

            var log = KeepVentoyLog(work);
            switch (done?.Trim())
            {
                case "0":
                    Log.Info($"Ventoy ha terminado bien ({(install ? "instalado" : "actualizado")}).");
                    break;
                case null:
                    // La documentación no dice dónde deja sus archivos: si no aparecen, el resultado lo dirá el propio USB.
                    Log.Warning($"Ventoy ha terminado (código {exitCode}) sin dejar {DoneFile}; se comprueba el USB.");
                    break;
                default:
                    throw new InvalidOperationException($"Ventoy no ha podido {(install ? "instalarse" : "actualizarse")} en {disk.Name}" +
                                                        (log is not null ? $"; el detalle está en {log}" : "") +
                                                        ". Cierra las ventanas que tengan abierto el USB y vuelve a intentarlo.");
            }
        }
        finally
        {
            DeleteWorkFolder(work);
        }
    }

    /// <summary>Borra la copia de Ventoy de la carpeta temporal. Si Ventoy sigue abierto no se puede: se queda para la próxima vez.</summary>
    private static void DeleteWorkFolder(string work)
    {
        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido borrar la copia temporal de Ventoy ({work}): {ex.Message}");
        }
    }

    /// <summary>
    /// Después de Ventoy, Windows vuelve a montar el USB: se espera hasta que se ve Ventoy con la versión esperada y la
    /// partición de datos con su letra.
    /// </summary>
    private static async Task<UsbDisk> WaitForVentoyAsync(UsbDisk before, string version, TaskContext context)
    {
        context.Report($"Comprobando {before.Name}…", null);
        UsbDisk? last = null;
        for (var attempt = 0; attempt < 45; attempt++)
        {
            last = UsbDisks.Detect().FirstOrDefault(before.IsSameAs);
            if (last is { Ventoy.Installed: true } && last.Ventoy.Version == version && DataRoot(last) is not null) break;
            await Task.Delay(1000);
        }
        if (last is not { Ventoy.Installed: true })
        {
            throw new InvalidOperationException($"Después de Ventoy, {before.Name} no aparece con Ventoy. Desenchúfalo, vuelve a enchufarlo y míralo en la lista.");
        }
        if (last.Ventoy.Version != version)
        {
            throw new InvalidOperationException($"{before.Name} tiene Ventoy {last.Ventoy.Version ?? "de versión desconocida"} y no la {version}: algo ha fallado. Vuelve a intentarlo.");
        }
        Log.Success($"Ventoy {version} en {before.Name}.");
        return last;
    }

    /// <summary>Raíz de la unidad de datos del USB («E:\»): la partición con letra y más grande (en Ventoy, la primera).</summary>
    private static string? DataRoot(UsbDisk disk) => DataPartition(disk) is { } partition ? $"{partition.Letter}:\\" : null;

    /// <summary>La partición de datos del USB: la que tiene letra y es más grande (en Ventoy, la primera).</summary>
    internal static UsbPartition? DataPartition(UsbDisk disk) => disk.Partitions
        .Where(p => p.Letter is not null && p.FileSystem.Length > 0 && p.Size > 64L << 20)
        .OrderByDescending(p => p.Size)
        .FirstOrDefault();

    /// <summary>Guarda el registro de Ventoy junto a los de Overhaul y devuelve su ruta (null si no lo hay).</summary>
    private static string? KeepVentoyLog(string work)
    {
        try
        {
            var source = Path.Combine(work, LogFile);
            if (!File.Exists(source)) return null;
            var target = Path.Combine(AppPaths.Ensure(AppPaths.Logs), $"ventoy_{DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)}.log");
            File.WriteAllText(target, ReadShared(source) ?? "");
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido guardar el registro de Ventoy: {ex.Message}");
            return null;
        }
    }

    // ---- Copiar Overhaul ----

    /// <summary>
    /// Copia Overhaul (el programa y su carpeta datos) al USB. Si algún archivo no se puede leer, se avisa y se sigue.
    /// Devuelve si se ha copiado entero.
    /// </summary>
    private static bool CopyOverhaul(string target, TaskContext context, double start, double share)
    {
        var failed = CopyOverhaulFiles(AppPaths.Root, target, "el USB", context, start, share);
        HideFromVentoy(target);
        HideData(target);

        if (failed.Count > 0)
        {
            Log.Warning($"Overhaul copiado en {target}, salvo {failed.Count} archivos que no se han podido leer: {string.Join(", ", failed.Take(5))}{(failed.Count > 5 ? "…" : "")}.");
            return false;
        }
        Log.Success($"Overhaul copiado en {target}.");
        return true;
    }

    /// <summary>
    /// Copia un Overhaul (su exe y su carpeta datos; ver AppPaths.OverhaulFiles) a otra carpeta, sin las descargas a medias
    /// (.part) ni su .ventoyignore. Los que estén abiertos (el registro de esta sesión) se copian igualmente. Devuelve los que
    /// no se han podido copiar.
    /// </summary>
    /// <param name="where">Dónde está el destino, para el aviso de falta de espacio («el USB», «este equipo»).</param>
    internal static List<string> CopyOverhaulFiles(string source, string target, string where, TaskContext context, double start, double share)
    {
        var files = AppPaths.OverhaulFiles(source)
            .Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && f.Name != VentoyIgnore)
            .Select(f => (File: f, Relative: Path.GetRelativePath(source, f.FullName)))
            .ToList();
        var total = files.Sum(f => f.File.Length);
        // Lo que ya está en el destino (de una copia anterior) se sobrescribe: solo hace falta sitio para lo que crece.
        var needed = files.Sum(f => Math.Max(0, f.File.Length - ExistingLength(Path.Combine(target, f.Relative))));
        var free = new DriveInfo(Path.GetPathRoot(target)!).AvailableFreeSpace;
        if (needed > free)
        {
            throw new InvalidOperationException($"Para copiar Overhaul hacen falta {ByteSize.Capacity(needed)} libres en {where} y solo quedan {ByteSize.Capacity(free)}.");
        }

        Log.Info($"Copiando Overhaul ({files.Count} archivos, {ByteSize.Capacity(total)}) a {target}…");
        long copied = 0;
        var failed = new List<string>();
        var nextReport = 0L;
        foreach (var (file, relative) in files)
        {
            context.Token.ThrowIfCancellationRequested();
            // Con cientos de archivos pequeños, informar de cada uno frenaría la copia: como mucho cuatro veces por segundo.
            if (Environment.TickCount64 >= nextReport)
            {
                nextReport = Environment.TickCount64 + 250;
                context.Report($"Copiando Overhaul: {ByteSize.Amount(copied)} de {ByteSize.Amount(total)}", start + share * (total > 0 ? (double)copied / total : 1));
            }
            var destination = Path.Combine(target, relative);
            var written = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using (var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    written = true;
                    input.CopyTo(output, 1 << 20);
                }
                File.SetLastWriteTimeUtc(destination, file.LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Un archivo a medias no sirve (y la próxima copia lo daría por bueno si coincidiera la fecha): fuera.
                if (written) TryDeleteFile(destination);
                failed.Add(relative);
                Log.Debug($"No se ha podido copiar {relative}: {ex.Message}");
            }
            copied += file.Length;
        }
        return failed;
    }

    private static long ExistingLength(string path) => new FileInfo(path) is { Exists: true } existing ? existing.Length : 0;

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido borrar {path}, copiado a medias: {ex.Message}");
        }
    }

    private const string VentoyIgnore = ".ventoyignore";

    /// <summary>
    /// Ventoy busca imágenes de arranque (.iso, .img, .wim…) en todas las carpetas del USB, también en la de Overhaul, y
    /// datos\descargas\ventoy trae un boot.img que saldría en su menú. Con un archivo .ventoyignore (oculto) se salta esa carpeta
    /// y todo lo que tiene dentro.
    /// </summary>
    internal static void HideFromVentoy(string folder)
    {
        try
        {
            var file = Path.Combine(folder, VentoyIgnore);
            if (!File.Exists(file)) File.WriteAllText(file, "Ventoy no busca imágenes en esta carpeta (la de Overhaul).\r\n");
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.Hidden);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"No se ha podido crear {VentoyIgnore} en {folder}: en el menú de Ventoy puede salir algún archivo de Overhaul ({ex.Message}).");
        }
    }

    /// <summary>Deja oculta la carpeta datos de una copia de Overhaul (copiar archivo a archivo no conserva el atributo).</summary>
    internal static void HideData(string folder)
    {
        try
        {
            AppPaths.HideData(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido ocultar la carpeta datos en {folder}: {ex.Message}");
        }
    }

    // ---- Utilidades ----

    private static void CopyFolder(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    /// <summary>Lee un archivo pequeño aunque otro programa lo tenga abierto; null si no existe o no se puede leer.</summary>
    private static string? ReadShared(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Lleva el progreso de una subtarea (0–100) a su tramo de la barra.</summary>
    private sealed class Scaled(TaskContext parent, double start, double share) : IProgress<TaskProgress>
    {
        public void Report(TaskProgress value) =>
            parent.Report(value.Status, value.Percent is { } percent ? start + share * percent / 100 : null);
    }
}
