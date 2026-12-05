// Este archivo se compila en Overhaul y, además, va dentro de Overhaul.exe tal cual: el script que expulsa el USB desde el
// que se ejecuta Overhaul, una vez cerrado (ver UsbEject.CloseAndEject), lo compila con Add-Type de Windows PowerShell 5.1.
// Por eso está escrito en C# 5: sin interpolación ($""), sin miembros con =>, sin out var y con el espacio de nombres
// entre llaves.
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Overhaul.Services.Usb
{
    /// <summary>
    /// Expulsión segura de un disco USB, como «Quitar hardware de forma segura» de Windows: Windows cierra sus volúmenes
    /// (guardando lo pendiente) y, si algún programa lo está usando, no lo expulsa y dice cuál.
    /// </summary>
    public static class DeviceEject
    {
        /// <summary>
        /// Expulsa el disco (su ruta de interfaz: el Path de MSFT_Disk). Devuelve "" si se ha expulsado, o el motivo por el
        /// que no. En device deja qué dispositivo se ha expulsado: el USB entero, no solo el disco (por ejemplo, el lector de
        /// tarjetas). Con dryRun solo lo busca, sin expulsar nada (para probar).
        /// </summary>
        public static string Eject(string diskInterfacePath, int attempts, bool dryRun, out string device)
        {
            device = "";
            string instanceId = InstanceIdOf(diskInterfacePath);
            uint disk;
            if (instanceId.Length == 0 || CM_Locate_DevNodeW(out disk, instanceId, 0) != 0)
            {
                return "no se encuentra (puede que ya se haya desconectado)";
            }
            uint node = RemovableAncestor(disk);
            device = DeviceIdOf(node);
            if (dryRun) return "";

            string reason = "";
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                int vetoType;
                StringBuilder vetoName = new StringBuilder(260);
                int result = CM_Request_Device_EjectW(node, out vetoType, vetoName, vetoName.Capacity, 0);
                if (result == 0 && vetoType == 0) return "";
                if (vetoType == PnpVetoAlreadyRemoved) return "";
                reason = Reason(result, vetoType, vetoName.ToString());
                // Al cerrar un programa o una ventana del Explorador, Windows tarda un poco en soltar el USB: se reintenta.
                if (attempt < attempts) Thread.Sleep(2000);
            }
            return reason;
        }

        /// <summary>Muestra un mensaje por encima de todo (para el script, que no tiene ventana).</summary>
        public static void ShowMessage(string text, string title, bool warning)
        {
            MessageBoxW(IntPtr.Zero, text, title, (warning ? MbIconWarning : MbIconInformation) | MbTopmost | MbSetForeground);
        }

        private static string Reason(int result, int vetoType, string vetoName)
        {
            // Solo el nombre (explorer.exe), sin la ruta. A mano: Path.GetFileName de .NET Framework falla con algunos caracteres.
            string who = vetoName.TrimEnd('\\');
            who = who.Substring(who.LastIndexOf('\\') + 1);
            switch (vetoType)
            {
                case 2: // PNP_VetoPendingClose
                    return "Windows aún está cerrando algo que lo usaba; vuelve a intentarlo en unos segundos";
                case 3: // PNP_VetoWindowsApp
                    return (who.Length > 0 ? "lo está usando " + who : "lo está usando un programa") + "; ciérralo y vuelve a intentarlo";
                case 4: // PNP_VetoWindowsService
                    return "lo está usando " + (who.Length > 0 ? "el servicio " + who : "un servicio de Windows");
                case 5: // PNP_VetoOutstandingOpen
                    return "hay archivos o carpetas suyos abiertos (en el Explorador, un documento o un programa); " +
                           "ciérralos y vuelve a intentarlo";
                case 6: // PNP_VetoDevice
                case 7: // PNP_VetoDriver
                    return "lo está usando otro dispositivo o driver" + (who.Length > 0 ? " (" + who + ")" : "");
                case 8: // PNP_VetoIllegalDeviceRequest
                case 10: // PNP_VetoNonDisableable
                    return "Windows no permite expulsar este dispositivo";
                case 12: // PNP_VetoInsufficientRights
                    return "faltan permisos para expulsarlo";
                default:
                    return vetoType == 0
                        ? "Windows no deja expulsarlo (error " + result + ")"
                        : "Windows no deja expulsarlo (motivo " + vetoType + (who.Length > 0 ? ", " + who : "") + ")";
            }
        }

        /// <summary>El ID de instancia del disco (USBSTOR\DISK&amp;VEN_…\SERIE&amp;0) a partir de su ruta de interfaz.</summary>
        private static string InstanceIdOf(string interfacePath)
        {
            DevPropKey key = new DevPropKey();
            key.FormatId = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"); // DEVPKEY_Device_InstanceId
            key.PropertyId = 256;
            byte[] buffer = new byte[2048];
            uint size = (uint)buffer.Length;
            uint type;
            if (CM_Get_Device_Interface_PropertyW(interfacePath, ref key, out type, buffer, ref size, 0) == 0 && size > 2)
            {
                return Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
            }

            // Si no, a mano: \\?\usbstor#disk&ven_x#serie&0#{guid} es USBSTOR\DISK&VEN_X\SERIE&0.
            string path = interfacePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? interfacePath.Substring(4) : interfacePath;
            int guid = path.LastIndexOf("#{", StringComparison.Ordinal);
            if (guid > 0) path = path.Substring(0, guid);
            return path.Replace('#', '\\');
        }

        /// <summary>
        /// Lo que se expulsa es el dispositivo USB que se puede quitar (el pendrive, el lector de tarjetas…), que es el disco
        /// o uno de sus padres. Si no aparece ninguno, se intenta con el propio disco.
        /// </summary>
        private static uint RemovableAncestor(uint disk)
        {
            uint current = disk;
            for (int level = 0; level < 8; level++)
            {
                uint capabilities;
                uint type;
                uint length = 4;
                if (CM_Get_DevNode_Registry_PropertyW(current, CmDrpCapabilities, out type, out capabilities, ref length, 0) == 0 &&
                    (capabilities & CmDevcapRemovable) != 0)
                {
                    return current;
                }
                uint parent;
                if (CM_Get_Parent(out parent, current, 0) != 0) break;
                current = parent;
            }
            return disk;
        }

        private static string DeviceIdOf(uint node)
        {
            StringBuilder id = new StringBuilder(400);
            return CM_Get_Device_IDW(node, id, id.Capacity, 0) == 0 ? id.ToString() : "";
        }

        private const int PnpVetoAlreadyRemoved = 13;
        private const uint CmDrpCapabilities = 0x10;
        private const uint CmDevcapRemovable = 0x4;
        private const uint MbIconWarning = 0x30;
        private const uint MbIconInformation = 0x40;
        private const uint MbSetForeground = 0x10000;
        private const uint MbTopmost = 0x40000;

        [StructLayout(LayoutKind.Sequential)]
        private struct DevPropKey
        {
            public Guid FormatId;
            public uint PropertyId;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_Interface_PropertyW(string deviceInterface, ref DevPropKey propertyKey,
            out uint propertyType, byte[] buffer, ref uint bufferSize, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_IDW(uint devInst, StringBuilder buffer, int bufferLength, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint property, out uint regDataType,
            out uint buffer, ref uint length, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Request_Device_EjectW(uint devInst, out int vetoType, StringBuilder vetoName, int nameLength,
            uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
    }
}
