using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Backup;

/// <summary>
/// Lo que ha pasado al capturar: los archivos que no se han podido leer (se saltan y se apuntan en el registro), lo que
/// ocupan los archivos de la imagen una vez puestos en un disco y la primera ruta que dio wimgapi (para el registro).
/// </summary>
internal sealed record WimCaptureResult(int SkippedFiles, IReadOnlyList<string> SkippedSample, long TotalBytes, int Excluded, string FirstPath);

/// <summary>Qué hacer con lo que se captura.</summary>
/// <param name="Exclude">Si se deja fuera (ruta relativa a la carpeta, empezando por «\»).</param>
/// <param name="IsCritical">Si un archivo de ahí que no se pueda leer estropea la imagen (Windows, programas): entonces se para.</param>
/// <param name="MaxFileSize">El archivo más grande que se admite (para FAT32), o 0 sin límite.</param>
internal sealed record WimCaptureRules(Func<string, bool> Exclude, Func<string, bool> IsCritical, long MaxFileSize);

/// <summary>
/// Crear imágenes .wim con wimgapi.dll, el motor de imágenes de Windows (el mismo que usa DISM por dentro, en System32 desde
/// Windows 7): da el progreso, deja excluir archivos y se puede cancelar de forma limpia. Lo que crea lo aplica después
/// «DISM /Apply-Image» desde el instalador de Windows.
/// </summary>
internal static partial class Wim
{
    /// <summary>Más archivos sin leer que estos y algo va mal (la instantánea ha desaparecido, el disco falla): se para.</summary>
    private const int MaxSkipped = 100;

    /// <summary>
    /// Errores que no son de un archivo sino del disco o de la instantánea: no tiene sentido seguir. 6 handle no válido,
    /// 21 no está listo, 39/112 disco lleno, 223 archivo demasiado grande, 1006 volumen cambiado por fuera (la instantánea
    /// se ha borrado), 1117 error de E/S del dispositivo, 1167 dispositivo desconectado.
    /// </summary>
    private static readonly HashSet<long> FatalErrors = [6, 21, 39, 112, 223, 1006, 1117, 1167];

    /// <summary>
    /// Captura una carpeta (o un volumen entero, terminando en «\») en un .wim nuevo, comprimido con XPRESS (rápido), y
    /// comprueba lo escrito: al terminar se vuelve a abrir y se mira que tenga su imagen.
    /// </summary>
    /// <param name="progress">Texto y porcentaje (0-100, o null mientras cuenta los archivos o termina).</param>
    public static WimCaptureResult Capture(string source, string wimFile, string tempFolder, string name, string description,
        WimCaptureRules rules, Action<string, double?> progress, CancellationToken token)
    {
        Directory.CreateDirectory(tempFolder);
        var root = source.TrimEnd('\\');
        var gate = new object();
        var skipped = new List<string>();
        var skippedCount = 0;
        var excluded = 0;
        var firstPath = "";
        var lastPercent = -1L;
        string? abortReason = null;

        uint Abort(string reason)
        {
            lock (gate) abortReason ??= reason;
            return AbortImage;
        }

        // «\Windows\System32»: lo que va después de la carpeta capturada, empiece como empiece la ruta que da wimgapi.
        string Relative(string path) =>
            path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? @"\" + path[root.Length..].TrimStart('\\') : path;

        uint OnMessage(uint message, IntPtr wParam, IntPtr lParam, IntPtr userData)
        {
            try
            {
                if (token.IsCancellationRequested) return AbortImage;
                if (abortReason is not null) return AbortImage;
                switch (message)
                {
                    case MsgProcess:
                    {
                        // Para cada archivo o carpeta: si se excluye, se pone a FALSE el BOOL al que apunta lParam.
                        var path = Marshal.PtrToStringUni(wParam) ?? "";
                        lock (gate)
                        {
                            if (firstPath.Length == 0) firstPath = path;
                        }
                        var relative = Relative(path);
                        if (relative.Length > 1 && rules.Exclude(relative))
                        {
                            Marshal.WriteInt32(lParam, 0);
                            Interlocked.Increment(ref excluded);
                        }
                        else if (rules.MaxFileSize > 0 && new FileInfo(path) is { Exists: true } file && file.Length > rules.MaxFileSize)
                        {
                            return Abort($"{relative} ocupa {ByteSize.Amount(file.Length)} y en FAT32 no cabe un archivo de más de 4 GB. " +
                                         "Guarda la imagen en un disco NTFS o exFAT.");
                        }
                        break;
                    }
                    case MsgProgress:
                    {
                        // Solo cuando cambia el porcentaje: wimgapi avisa muchas veces por segundo.
                        var percent = wParam.ToInt64();
                        if (Interlocked.Exchange(ref lastPercent, percent) == percent) break;
                        var remaining = TimeSpan.FromMilliseconds(lParam.ToInt64());
                        progress($"Copiando este Windows en la imagen… {percent} %{Remaining(remaining)}", percent);
                        break;
                    }
                    case MsgError:
                    {
                        var path = Marshal.PtrToStringUni(wParam) ?? "";
                        var relative = Relative(path);
                        var code = lParam.ToInt64();
                        Log.Debug($"Imagen del sistema: no se ha podido leer {relative} (error {code}).");
                        if (FatalErrors.Contains(code))
                        {
                            return Abort(code is 39 or 112
                                ? "Se ha llenado el disco donde se guarda la imagen."
                                : $"Se ha dejado de poder leer C: o de escribir la imagen ({new Win32Exception((int)code).Message.TrimEnd('.')}). " +
                                  "Puede que se haya borrado la instantánea porque C: se ha quedado sin sitio: libera espacio y vuelve a intentarlo.");
                        }
                        if (rules.IsCritical(relative))
                        {
                            return Abort($"No se ha podido leer {relative} ({new Win32Exception((int)code).Message.TrimEnd('.')}), y sin él la imagen no serviría.");
                        }
                        // Un archivo tuyo que no se puede leer (uno de OneDrive que solo está en la nube…): se salta y se apunta.
                        lock (gate)
                        {
                            skippedCount++;
                            if (skipped.Count < 20) skipped.Add($"{relative} (error {code})");
                            if (skippedCount > MaxSkipped) return Abort($"Hay más de {MaxSkipped} archivos que no se pueden leer: algo va mal con C: o con la instantánea.");
                        }
                        return SkipError;
                    }
                }
                return Success;
            }
            catch (Exception ex)
            {
                Log.Debug($"Imagen del sistema: error en el aviso de wimgapi: {ex.Message}");
                return Success;
            }
        }

        WimMessageCallback callback = OnMessage;
        var wim = WIMCreateFile(wimFile, GenericWrite | GenericRead, CreateAlways, FlagVerify, CompressXpress, out _);
        if (wim == IntPtr.Zero) throw Error($"No se ha podido crear {wimFile}");
        var image = IntPtr.Zero;
        var closed = false;
        try
        {
            if (!WIMSetTemporaryPath(wim, tempFolder)) throw Error("No se ha podido preparar la carpeta temporal de la imagen");
            if (WIMRegisterMessageCallback(wim, callback, IntPtr.Zero) == InvalidCallback) throw Error("No se ha podido seguir el progreso de la imagen");

            progress("Contando los archivos…", null);
            image = WIMCaptureImage(wim, source, FlagVerify | FlagNoRpFix);
            if (image == IntPtr.Zero)
            {
                var error = Error("No se ha podido copiar este Windows en la imagen");
                token.ThrowIfCancellationRequested();
                if (abortReason is not null) throw new InvalidOperationException(abortReason);
                throw error;
            }
            SetImageInformation(image, name, description);
            WIMUnregisterMessageCallback(wim, callback);

            // Al cerrar se escriben las tablas de la imagen (y se comprueba): si falla, la imagen no vale.
            progress("Terminando la imagen…", null);
            WIMCloseHandle(image);
            image = IntPtr.Zero;
            closed = true;
            if (!WIMCloseHandle(wim)) throw Error("No se ha podido terminar de escribir la imagen");
        }
        finally
        {
            if (image != IntPtr.Zero) WIMCloseHandle(image);
            if (!closed) WIMCloseHandle(wim);
            GC.KeepAlive(callback);
        }
        token.ThrowIfCancellationRequested();

        var totalBytes = Check(wimFile, tempFolder);
        return new WimCaptureResult(skippedCount, skipped, totalBytes, excluded, firstPath);
    }

    /// <summary>
    /// Vuelve a abrir la imagen terminada: tiene que tener una imagen y poderse cargar. Devuelve lo que ocupan sus archivos
    /// una vez puestos en un disco (el TOTALBYTES de la imagen, no el del .wim), o 0 si no lo dice.
    /// </summary>
    private static long Check(string wimFile, string tempFolder)
    {
        var wim = WIMCreateFile(wimFile, GenericRead, OpenExisting, 0, 0, out _);
        if (wim == IntPtr.Zero) throw Error("La imagen recién creada no se puede abrir");
        var image = IntPtr.Zero;
        try
        {
            WIMSetTemporaryPath(wim, tempFolder);
            var count = WIMGetImageCount(wim);
            if (count != 1) throw new InvalidDataException($"La imagen recién creada no está bien: tiene {count} imágenes dentro en vez de una.");
            image = WIMLoadImage(wim, 1);
            if (image == IntPtr.Zero) throw Error("La imagen recién creada no se puede cargar");
            if (!WIMGetImageInformation(image, out var buffer, out var size) || buffer == IntPtr.Zero) return 0;
            try
            {
                var xml = Marshal.PtrToStringUni(buffer, (int)size / 2);
                return TotalBytes().Match(xml) is { Success: true } match && long.TryParse(match.Groups[1].Value, out var total) ? total : 0;
            }
            finally
            {
                LocalFree(buffer);
            }
        }
        finally
        {
            if (image != IntPtr.Zero) WIMCloseHandle(image);
            WIMCloseHandle(wim);
        }
    }

    /// <summary>Parte un .wim en trozos .swm (imagen.swm, imagen2.swm…) de como mucho partSize bytes, para FAT32.</summary>
    public static void Split(string wimFile, string swmFile, long partSize, Action<string, double?> progress, CancellationToken token)
    {
        var lastPercent = -1L;
        uint OnMessage(uint message, IntPtr wParam, IntPtr lParam, IntPtr userData)
        {
            if (token.IsCancellationRequested) return AbortImage;
            if (message == MsgProgress && Interlocked.Exchange(ref lastPercent, wParam.ToInt64()) != wParam.ToInt64())
            {
                progress($"Partiendo la imagen en trozos para FAT32… {wParam.ToInt64()} %", wParam.ToInt64());
            }
            return Success;
        }

        WimMessageCallback callback = OnMessage;
        var wim = WIMCreateFile(wimFile, GenericRead, OpenExisting, 0, 0, out _);
        if (wim == IntPtr.Zero) throw Error($"No se ha podido abrir {wimFile}");
        try
        {
            WIMRegisterMessageCallback(wim, callback, IntPtr.Zero);
            var size = partSize;
            if (!WIMSplitFile(wim, swmFile, ref size, 0))
            {
                var error = Error("No se ha podido partir la imagen en trozos");
                token.ThrowIfCancellationRequested();
                throw error;
            }
            WIMUnregisterMessageCallback(wim, callback);
        }
        finally
        {
            WIMCloseHandle(wim);
            GC.KeepAlive(callback);
        }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>El nombre y la descripción que enseña «DISM /Get-ImageInfo» (XML en UTF-16 con BOM y el NUL del final).</summary>
    private static void SetImageInformation(IntPtr image, string name, string description)
    {
        var xml = $"<IMAGE><NAME>{System.Security.SecurityElement.Escape(name)}</NAME><DESCRIPTION>{System.Security.SecurityElement.Escape(description)}</DESCRIPTION></IMAGE>";
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(xml + "\0")).ToArray();
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            if (!WIMSetImageInformation(image, buffer, (uint)bytes.Length)) Log.Debug($"Imagen del sistema: no se ha podido poner el nombre a la imagen ({Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string Remaining(TimeSpan remaining) =>
        remaining <= TimeSpan.Zero || remaining > TimeSpan.FromDays(1) ? ""
        : remaining.TotalMinutes < 1 ? " (menos de un minuto)"
        : remaining.TotalMinutes < 60 ? $" (quedan unos {Math.Ceiling(remaining.TotalMinutes):0} min)"
        : $" (quedan unas {remaining.TotalHours:0.#} h)";

    private static Win32Exception Error(string what)
    {
        var code = Marshal.GetLastWin32Error();
        var reason = code switch
        {
            5 => "Windows no ha dejado leer o escribir (hace falta abrir Overhaul como administrador)",
            39 or 112 => "no hay sitio en el disco",
            223 => "hay un archivo demasiado grande para este disco (FAT32 no admite archivos de más de 4 GB)",
            _ => new Win32Exception(code).Message.TrimEnd('.'),
        };
        return new Win32Exception(code, $"{what}: {reason}.");
    }

    [GeneratedRegex(@"<TOTALBYTES>(\d+)</TOTALBYTES>")]
    private static partial Regex TotalBytes();

    // ---- wimgapi.dll (solo la de System32: Overhaul va como administrador desde un USB donde cualquiera puede escribir) ----

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint CreateAlways = 2;
    private const uint OpenExisting = 3;
    private const uint CompressXpress = 1;
    private const uint FlagVerify = 0x00000002;
    private const uint FlagNoRpFix = 0x00000100;
    private const uint InvalidCallback = 0xFFFFFFFF;

    private const uint MsgBase = 0x8000 + 0x1476;
    private const uint MsgProgress = MsgBase + 2;
    private const uint MsgProcess = MsgBase + 3;
    private const uint MsgError = MsgBase + 9;

    private const uint Success = 0;
    private const uint SkipError = 0xFFFFFFFE;
    private const uint AbortImage = 0xFFFFFFFF;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint WimMessageCallback(uint messageId, IntPtr wParam, IntPtr lParam, IntPtr userData);

    [DllImport("wimgapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WIMCreateFile(string path, uint access, uint disposition, uint flags, uint compression, out uint creationResult);

    [DllImport("wimgapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMSetTemporaryPath(IntPtr wim, string path);

    [DllImport("wimgapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WIMCaptureImage(IntPtr wim, string path, uint flags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMSetImageInformation(IntPtr image, IntPtr info, uint size);

    [DllImport("wimgapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMGetImageInformation(IntPtr handle, out IntPtr info, out uint size);

    [DllImport("wimgapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WIMGetImageCount(IntPtr wim);

    [DllImport("wimgapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WIMLoadImage(IntPtr wim, uint index);

    [DllImport("wimgapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMSplitFile(IntPtr wim, string partPath, ref long partSize, uint flags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WIMRegisterMessageCallback(IntPtr wim, WimMessageCallback callback, IntPtr userData);

    [DllImport("wimgapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMUnregisterMessageCallback(IntPtr wim, WimMessageCallback callback);

    [DllImport("wimgapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMCloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
