using System.IO;
using System.Runtime.InteropServices;

namespace Overhaul.Services;

/// <summary>Manda archivos a la papelera de Windows (se pueden recuperar), sin preguntar ni enseñar ventanas.</summary>
internal static class RecycleBin
{
    /// <summary>Lanza IOException si Windows no lo ha podido mandar a la papelera.</summary>
    public static void Send(string path)
    {
        if (!File.Exists(path)) return;
        var operation = new FileOperation
        {
            Function = FoDelete,
            From = Path.GetFullPath(path) + "\0\0", // La lista de archivos acaba con dos nulos.
            Flags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi,
        };
        var result = SHFileOperation(ref operation);
        if (result != 0 || operation.AnyOperationsAborted)
        {
            throw new IOException($"Windows no ha podido mandarlo a la papelera (código {result})");
        }
    }

    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation
    {
        public IntPtr Window;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref FileOperation operation);
}
