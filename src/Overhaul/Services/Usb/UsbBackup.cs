using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Overhaul.Services.Usb;

/// <summary>Lo que hay en la unidad de datos de un USB (sin las carpetas de sistema) y el espacio libre en este equipo.</summary>
public sealed record UsbBackupPlan(
    string Root,
    IReadOnlyList<string> Folders,
    IReadOnlyList<(string Path, long Size)> Files,
    long Bytes,
    long Largest,
    string LargestName,
    long FreeOnPc)
{
    public int FileCount => Files.Count;

    /// <summary>Si cabe en este equipo dejando un margen libre.</summary>
    public bool FitsOnPc => Bytes + UsbBackup.Margin <= FreeOnPc;
}

/// <summary>
/// Guardar lo que hay en un USB antes de instalar Ventoy de cero (que lo borra todo) y devolverlo después. Se guarda en la
/// raíz del disco de Windows, en Overhaul-respaldo-USB\&lt;fecha&gt;\archivos, con un LEEME.txt que dice de qué USB es.
/// <para>
/// Si algo no se puede guardar, no se sigue: el USB todavía no se ha tocado. Al devolverlo se comprueba que cada archivo
/// llega entero, y la copia del equipo solo se borra si ha vuelto todo; si no, se queda donde está y se avisa.
/// </para>
/// </summary>
public static class UsbBackup
{
    /// <summary>Lo que se deja libre en el equipo, como mínimo, después de guardar.</summary>
    public const long Margin = 1L << 30;

    private const string FilesFolder = "archivos";
    private static readonly string[] SystemFolders = ["System Volume Information", "$RECYCLE.BIN"];

    public static string Root { get; } = Path.Combine(AppPaths.SystemDrive, "Overhaul-respaldo-USB");

    /// <summary>La unidad del equipo donde se guarda («C:»).</summary>
    public static string PcDrive => Path.GetPathRoot(Root)!.TrimEnd('\\');

    /// <summary>
    /// Mira qué hay en la unidad de datos del USB, sin las carpetas de sistema ni lo que se pida (el exe y la carpeta datos
    /// de Overhaul cuando vuelve de la copia temporal: ya van aparte). Null si el USB no tiene unidad con letra.
    /// </summary>
    /// <param name="excluded">Archivos o carpetas que no se guardan, relativos a la raíz del USB.</param>
    public static UsbBackupPlan? Measure(UsbDisk disk, IReadOnlyList<string> excluded)
    {
        if (UsbPreparer.DataPartition(disk) is not { Letter: { } letter }) return null;
        var root = $"{letter}:\\";
        var skipped = SystemFolders.Concat(excluded)
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, path))))
            .Where(path => path.Length > root.Length) // Nunca la raíz entera.
            .ToList();
        bool Keep(string path) => !skipped.Any(skip => path.Equals(skip, StringComparison.OrdinalIgnoreCase) ||
                                                       path.StartsWith(skip + "\\", StringComparison.OrdinalIgnoreCase));

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var directory = new DirectoryInfo(root);
        var folders = directory.EnumerateDirectories("*", options).Where(d => Keep(d.FullName))
            .Select(d => Path.GetRelativePath(root, d.FullName)).ToList();
        var files = directory.EnumerateFiles("*", options).Where(f => Keep(f.FullName)).ToList();
        var largest = files.MaxBy(f => f.Length);
        return new UsbBackupPlan(root, folders,
            files.Select(f => (Path.GetRelativePath(root, f.FullName), f.Length)).ToList(),
            files.Sum(f => f.Length), largest?.Length ?? 0, largest?.Name ?? "",
            new DriveInfo(PcDrive).AvailableFreeSpace);
    }

    /// <summary>Guarda en este equipo lo que hay en el USB y devuelve la carpeta. Si falta algo por guardar, la borra y falla.</summary>
    /// <param name="excluded">Archivos o carpetas que no se guardan, relativos a la raíz del USB (ver Measure).</param>
    public static Task<string> SaveAsync(UsbDisk chosen, IReadOnlyList<string> excluded, TaskContext context) => Task.Run(() =>
    {
        var disk = UsbPreparer.Recheck(chosen);
        context.Report($"Mirando qué hay en {disk.Name}…", null);
        var plan = Measure(disk, excluded)
                   ?? throw new InvalidOperationException($"{disk.Name} no tiene ninguna unidad con letra de la que guardar archivos.");
        if (!plan.FitsOnPc)
        {
            throw new InvalidOperationException($"Los archivos de {disk.Name} ocupan {ByteSize.Amount(plan.Bytes)} y en {PcDrive} quedan " +
                                                $"{ByteSize.Amount(plan.FreeOnPc)} libres: no caben dejando {ByteSize.Amount(Margin)} de margen. No se toca el USB.");
        }

        var now = DateTime.Now;
        var folder = Path.Combine(Root, now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture));
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, FilesFolder));
            File.WriteAllText(Path.Combine(folder, "LEEME.txt"),
                $"Archivos de {disk.Name} ({ByteSize.Capacity(disk.Size)}, nº de serie {disk.SerialNumber}), guardados por Overhaul el " +
                $"{now.ToString("dd/MM/yyyy", MachineInfo.Spanish)} a las {now.ToString("HH:mm", MachineInfo.Spanish)} antes de instalar Ventoy de cero.\r\n\r\n" +
                "Overhaul los devuelve al USB él solo y después borra esta carpeta. Si sigue aquí es que algo no volvió: copia lo que " +
                "falte desde la carpeta «archivos» al USB y después bórrala.\r\n");

            Log.Info($"Guardando {Files(plan.FileCount)} ({ByteSize.Amount(plan.Bytes)}) de {disk.Name} en {folder}…");
            var failed = CopyAll(plan.Root, plan.Folders, plan.Files, Path.Combine(folder, FilesFolder), $"Guardando los archivos de {disk.Name}", context, 0, 100);
            if (failed.Count > 0)
            {
                throw new InvalidOperationException($"No se han podido guardar {Files(failed.Count)} de {disk.Name} ({Some(failed)}): " +
                                                    "no se toca el USB. Cierra lo que los tenga abiertos y vuelve a intentarlo.");
            }
        }
        catch
        {
            // El USB sigue intacto: la copia a medias no sirve.
            DeleteFolder(folder);
            throw;
        }

        Log.Success($"Archivos de {disk.Name} guardados en {folder} ({Files(plan.FileCount)}, {ByteSize.Amount(plan.Bytes)}).");
        return folder;
    });

    /// <summary>
    /// Devuelve al USB (a root) lo guardado en folder. Si ha vuelto todo, borra la copia del equipo; si no, la deja y lo
    /// anota en el registro (quien llama ve que la carpeta sigue ahí y avisa).
    /// </summary>
    public static void Restore(string folder, string root, string diskName, TaskContext context, double start, double share)
    {
        var source = Path.Combine(folder, FilesFolder);
        var directory = new DirectoryInfo(source);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        var folders = directory.EnumerateDirectories("*", options).Select(d => Path.GetRelativePath(source, d.FullName)).ToList();
        var files = directory.EnumerateFiles("*", options).Select(f => (Path.GetRelativePath(source, f.FullName), f.Length)).ToList();

        Log.Info($"Devolviendo {Files(files.Count)} ({ByteSize.Amount(files.Sum(f => f.Length))}) a {diskName}…");
        var failed = CopyAll(source, folders, files, root, $"Devolviendo los archivos a {diskName}", context, start, share);
        if (failed.Count > 0)
        {
            Log.Warning($"No se han podido devolver {Files(failed.Count)} a {diskName} ({Some(failed)}): siguen guardados en {folder}.");
            return;
        }

        DeleteFolder(folder);
        if (Directory.Exists(Root) && !Directory.EnumerateFileSystemEntries(Root).Any()) DeleteFolder(Root);
        Log.Success($"Archivos devueltos a {diskName} ({Files(files.Count)}); la copia del equipo se ha borrado.");
    }

    /// <summary>Al abrir Overhaul: si quedan archivos guardados de algún USB que no llegaron a volver, se avisa.</summary>
    public static void WarnLeftovers()
    {
        try
        {
            if (!Directory.Exists(Root) || !Directory.EnumerateDirectories(Root).Any()) return;
            Log.Warning($"En {Root} quedan archivos guardados de un USB que no llegaron a volver a él (el LEEME.txt de cada carpeta dice " +
                        "de cuál). Cópialos al USB si los necesitas y después borra la carpeta.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido mirar {Root}: {ex.Message}");
        }
    }

    // ---- Copiar ----

    /// <summary>Crea las carpetas (también las vacías) y copia los archivos de una raíz a otra. Devuelve los que han fallado.</summary>
    private static List<string> CopyAll(string sourceRoot, IReadOnlyList<string> folders, IReadOnlyList<(string Path, long Size)> files,
        string targetRoot, string status, TaskContext context, double start, double share)
    {
        foreach (var folder in folders) Directory.CreateDirectory(Path.Combine(targetRoot, folder));

        var total = files.Sum(f => f.Size);
        long done = 0;
        var failed = new List<string>();
        var clock = Stopwatch.StartNew();
        var lastReport = TimeSpan.MinValue;
        void Report(bool force = false)
        {
            if (!force && clock.Elapsed - lastReport < TimeSpan.FromMilliseconds(250)) return;
            lastReport = clock.Elapsed;
            context.Report($"{status}: {ByteSize.Amount(done)} de {ByteSize.Amount(total)}", start + share * (total > 0 ? (double)done / total : 1));
        }

        Report(force: true);
        foreach (var (relative, size) in files)
        {
            context.Token.ThrowIfCancellationRequested();
            var before = done;
            try
            {
                var target = Path.Combine(targetRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                CopyFile(Path.Combine(sourceRoot, relative), target, copied => { done = before + copied; Report(); }, context.Token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(relative);
                Log.Debug($"No se ha podido copiar {relative}: {ex.Message}");
            }
            done = before + size;
        }
        Report(force: true);
        return failed;
    }

    /// <summary>
    /// Copia un archivo por bloques (para ir dando el progreso de los grandes) y comprueba que ha llegado entero. Si falla o
    /// se cancela, no deja el archivo a medias.
    /// </summary>
    private static void CopyFile(string from, string to, Action<long> progress, CancellationToken token)
    {
        var source = new FileInfo(from);
        if (File.Exists(to)) File.SetAttributes(to, FileAttributes.Normal); // por si es de solo lectura
        var created = false;
        var buffer = ArrayPool<byte>.Shared.Rent(4 << 20);
        try
        {
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            using (var output = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan))
            {
                created = true;
                long copied = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    copied += read;
                    progress(copied);
                }
            }

            var written = new FileInfo(to).Length;
            if (written != source.Length) throw new IOException($"ha quedado con {written} bytes en vez de {source.Length}");
        }
        catch when (created)
        {
            try
            {
                File.Delete(to);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido borrar {to}, copiado a medias: {ex.Message}");
            }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        File.SetLastWriteTimeUtc(to, source.LastWriteTimeUtc);
        var attributes = source.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
        File.SetAttributes(to, attributes == 0 ? FileAttributes.Normal : attributes);
    }

    /// <summary>Borra una carpeta entera, también los archivos de solo lectura. Si no puede, lo deja en el registro.</summary>
    private static void DeleteFolder(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"No se ha podido borrar {folder}: {ex.Message}. Puedes borrarla a mano.");
        }
    }

    /// <summary>«1 archivo», «3 archivos».</summary>
    public static string Files(int count) => count == 1 ? "1 archivo" : $"{count.ToString("N0", MachineInfo.Spanish)} archivos";

    private static string Some(List<string> paths) => string.Join(", ", paths.Take(3)) + (paths.Count > 3 ? "…" : "");
}
