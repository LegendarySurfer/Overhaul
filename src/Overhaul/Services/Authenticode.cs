using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Overhaul.Services;

/// <summary>
/// Firma digital de un ejecutable (Authenticode), la misma que comprueba Windows al abrirlo. Sirve para los instaladores
/// que su fabricante no publica con huella (NVIDIA, AMD): se comprueba que la firma es válida y de quién es.
/// </summary>
internal static class Authenticode
{
    /// <summary>
    /// Si el archivo tiene una firma válida (no alterada, de un certificado de confianza) a nombre de esa empresa: el campo
    /// «O=» del certificado debe empezar por organization («NVIDIA Corporation», «Advanced Micro Devices»…).
    /// </summary>
    public static bool IsSignedBy(string file, string organization, out string detail)
    {
        var result = Verify(file);
        if (result != 0)
        {
            detail = result switch
            {
                unchecked((int)0x800B0100) => "no está firmado",
                unchecked((int)0x80096010) or unchecked((int)0xC000A000) => "la firma no corresponde al archivo: se ha modificado",
                unchecked((int)0x800B0003) => "no es un ejecutable firmado",
                unchecked((int)0x800B0109) or unchecked((int)0x800B010A) => "la firma no es de un certificado de confianza",
                unchecked((int)0x800B0101) => "el certificado de la firma ha caducado",
                var code => $"la firma no es válida (0x{code:X8})",
            };
            return false;
        }

        string subject;
        try
        {
#pragma warning disable SYSLIB0057 // Leer el certificado de un archivo firmado no tiene sustituto en X509CertificateLoader.
            using var certificate = X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
            subject = certificate.Subject;
        }
        catch (Exception ex)
        {
            detail = $"no se ha podido leer el certificado de la firma: {ex.Message}";
            return false;
        }

        var name = subject.Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("O=", StringComparison.OrdinalIgnoreCase))?[2..].Trim('"') ?? "";
        if (name.StartsWith(organization, StringComparison.OrdinalIgnoreCase))
        {
            detail = $"firmado por {name}";
            return true;
        }
        detail = $"lo firma «{(name.Length > 0 ? name : subject)}» y no {organization}";
        return false;
    }

    /// <summary>
    /// Quién firma el archivo (el «O=» del certificado o, si no lo tiene, su «CN=»), o null si no tiene una firma válida
    /// dentro. Los archivos de Windows van firmados en catálogos aparte: para ellos también devuelve null.
    /// </summary>
    public static string? SignerOf(string file)
    {
        if (Verify(file) != 0) return null;
        try
        {
#pragma warning disable SYSLIB0057 // Leer el certificado de un archivo firmado no tiene sustituto en X509CertificateLoader.
            using var certificate = X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
            var parts = certificate.Subject.Split(',').Select(p => p.Trim()).ToList();
            var name = parts.FirstOrDefault(p => p.StartsWith("O=", StringComparison.OrdinalIgnoreCase))
                       ?? parts.FirstOrDefault(p => p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase));
            return name is null ? certificate.Subject : name[(name.IndexOf('=') + 1)..].Trim('"');
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>WinVerifyTrust sin ventanas ni consulta de revocación: 0 si la firma es válida.</summary>
    private static int Verify(string file)
    {
        var fileInfo = new WinTrustFileInfo
        {
            Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            FilePath = file,
        };
        var fileInfoPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPointer, false);
            var data = new WinTrustData
            {
                Size = (uint)Marshal.SizeOf<WinTrustData>(),
                UiChoice = 2,          // WTD_UI_NONE
                RevocationChecks = 0,  // WTD_REVOKE_NONE
                UnionChoice = 1,       // WTD_CHOICE_FILE
                File = fileInfoPointer,
                StateAction = 0,       // WTD_STATEACTION_IGNORE
                ProviderFlags = 0x1000, // WTD_CACHE_ONLY_URL_RETRIEVAL: sin ir a internet
            };
            var action = GenericVerifyV2;
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data);
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(fileInfoPointer);
            Marshal.FreeHGlobal(fileInfoPointer);
        }
    }

    // WINTRUST_ACTION_GENERIC_VERIFY_V2
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }
}
