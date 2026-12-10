using System.IO;
using System.Runtime.InteropServices;
using ComStream = System.Runtime.InteropServices.ComTypes.IStream;

namespace Overhaul.Services.Ebook;

/// <summary>Un archivo o carpeta de un aparato MTP.</summary>
public sealed record MtpObject(string Id, string Name, bool IsFolder, long Size, DateTime Modified);

/// <summary>Un aparato MTP conectado (los Kindle desde 2024, muchos lectores y móviles).</summary>
public sealed record MtpDeviceInfo(string PnpId, string FriendlyName, string Manufacturer, string Description);

/// <summary>
/// Acceso a los aparatos MTP con la API Windows Portable Devices (la que usa el Explorador para los móviles): listar,
/// leer, escribir y borrar archivos. Cada operación abre y cierra su propia conexión.
/// </summary>
public static class Mtp
{
    public static List<MtpDeviceInfo> Devices()
    {
        var result = new List<MtpDeviceInfo>();
        var manager = (IPortableDeviceManager)new PortableDeviceManagerClass();
        try
        {
            manager.RefreshDeviceList();
            uint count = 0;
            manager.GetDevices(null, ref count);
            if (count == 0) return result;
            var ids = new IntPtr[count];
            manager.GetDevices(ids, ref count);
            foreach (var pointer in ids.Take((int)count))
            {
                var id = Marshal.PtrToStringUni(pointer) ?? "";
                Marshal.FreeCoTaskMem(pointer);
                result.Add(new MtpDeviceInfo(id, Text(manager.GetDeviceFriendlyName, id), Text(manager.GetDeviceManufacturer, id),
                    Text(manager.GetDeviceDescription, id)));
            }
        }
        finally { Marshal.ReleaseComObject(manager); }
        return result;
    }

    private delegate void NameGetter(string id, IntPtr buffer, ref uint length);

    private static string Text(NameGetter getter, string id)
    {
        try
        {
            uint length = 0;
            getter(id, IntPtr.Zero, ref length);
            if (length == 0) return "";
            var buffer = Marshal.AllocCoTaskMem((int)length * 2 + 2);
            try
            {
                getter(id, buffer, ref length);
                return (Marshal.PtrToStringUni(buffer, (int)length) ?? "").TrimEnd('\0');
            }
            finally { Marshal.FreeCoTaskMem(buffer); }
        }
        catch (COMException) { return ""; }
    }

    /// <summary>Abre un aparato para hacer varias cosas seguidas. Hay que cerrarlo (Dispose).</summary>
    public static MtpSession Open(string pnpId) => new(pnpId);
}

public sealed class MtpSession : IDisposable
{
    private readonly IPortableDevice _device;
    private readonly IPortableDeviceContent _content;
    private readonly IPortableDeviceProperties _properties;

    internal MtpSession(string pnpId)
    {
        _device = (IPortableDevice)new PortableDeviceFtmClass();
        var client = (IPortableDeviceValues)new PortableDeviceValuesClass();
        var name = WpdKeys.ClientName;
        client.SetStringValue(ref name, "Overhaul");
        var major = WpdKeys.ClientMajor;
        client.SetUnsignedIntegerValue(ref major, 1);
        var minor = WpdKeys.ClientMinor;
        client.SetUnsignedIntegerValue(ref minor, 0);
        var revision = WpdKeys.ClientRevision;
        client.SetUnsignedIntegerValue(ref revision, 0);
        var qos = WpdKeys.ClientSecurityQos;
        client.SetUnsignedIntegerValue(ref qos, 0x20000); // SECURITY_IMPERSONATION
        _device.Open(pnpId, client);
        Marshal.ReleaseComObject(client);
        _device.Content(out _content);
        _content.Properties(out _properties);
    }

    public void Dispose()
    {
        try { _device.Close(); }
        catch (COMException) { }
        Marshal.ReleaseComObject(_properties);
        Marshal.ReleaseComObject(_content);
        Marshal.ReleaseComObject(_device);
    }

    /// <summary>Lo que hay dentro de una carpeta («DEVICE» es la raíz del aparato).</summary>
    public List<MtpObject> List(string parentId)
    {
        var result = new List<MtpObject>();
        _content.EnumObjects(0, parentId, null, out var enumerator);
        try
        {
            var ids = new IntPtr[32];
            while (true)
            {
                uint fetched = 0;
                enumerator.Next((uint)ids.Length, ids, ref fetched);
                if (fetched == 0) break;
                for (var i = 0; i < fetched; i++)
                {
                    var id = Marshal.PtrToStringUni(ids[i]) ?? "";
                    Marshal.FreeCoTaskMem(ids[i]);
                    if (Describe(id) is { } item) result.Add(item);
                }
            }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return result;
    }

    public MtpObject? Describe(string id)
    {
        try
        {
            _properties.GetValues(id, IntPtr.Zero, out var values);
            try
            {
                var name = String(values, WpdKeys.OriginalFileName) is { Length: > 0 } original ? original : String(values, WpdKeys.ObjectName) ?? id;
                var type = Guid(values, WpdKeys.ContentType);
                var isFolder = type == WpdKeys.FolderType || type == WpdKeys.FunctionalObjectType;
                var size = (long)ULong(values, WpdKeys.ObjectSize);
                // Para «Añadidos recientemente»: la fecha de modificación o, si el aparato no la da, la de creación.
                var modified = Date(values, WpdKeys.DateModified) ?? Date(values, WpdKeys.DateCreated) ?? DateTime.MinValue;
                return new MtpObject(id, name, isFolder, size, modified);
            }
            finally { Marshal.ReleaseComObject(values); }
        }
        catch (COMException) { return null; }
    }

    /// <summary>
    /// El número de serie que da el propio aparato (en los Kindle, el que identifica el modelo). Hace falta en los MTP porque
    /// el identificador de Windows no siempre lo lleva.
    /// </summary>
    public string? SerialNumber()
    {
        try
        {
            _properties.GetValues("DEVICE", IntPtr.Zero, out var values);
            try { return String(values, WpdKeys.DeviceSerialNumber); }
            finally { Marshal.ReleaseComObject(values); }
        }
        catch (COMException) { return null; }
    }

    /// <summary>Capacidad y espacio libre de un almacenamiento (los hijos de «DEVICE»).</summary>
    public (long Capacity, long Free) StorageSpace(string storageId)
    {
        try
        {
            _properties.GetValues(storageId, IntPtr.Zero, out var values);
            try { return ((long)ULong(values, WpdKeys.StorageCapacity), (long)ULong(values, WpdKeys.StorageFree)); }
            finally { Marshal.ReleaseComObject(values); }
        }
        catch (COMException) { return (0, 0); }
    }

    /// <summary>Busca una ruta («Internal Storage/documents») desde la raíz. Null si no existe.</summary>
    public MtpObject? Find(string path)
    {
        MtpObject? current = null;
        var parent = "DEVICE";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = List(parent).FirstOrDefault(o => string.Equals(o.Name, part, StringComparison.OrdinalIgnoreCase));
            if (current is null) return null;
            parent = current.Id;
        }
        return current;
    }

    /// <summary>Lee un archivo entero (o solo sus primeros bytes, si se indica).</summary>
    public byte[] Read(string id, long limit = long.MaxValue)
    {
        _content.Transfer(out var resources);
        try
        {
            var key = WpdKeys.ResourceDefault;
            uint optimal = 0;
            resources.GetStream(id, ref key, 0, ref optimal, out var stream);
            try
            {
                var output = new MemoryStream();
                var buffer = new byte[Math.Max(optimal, 262144u)];
                var readPointer = Marshal.AllocCoTaskMem(4);
                try
                {
                    while (output.Length < limit)
                    {
                        stream.Read(buffer, buffer.Length, readPointer);
                        var read = Marshal.ReadInt32(readPointer);
                        if (read <= 0) break;
                        output.Write(buffer, 0, read);
                    }
                }
                finally { Marshal.FreeCoTaskMem(readPointer); }
                return output.ToArray();
            }
            finally { Marshal.ReleaseComObject(stream); }
        }
        finally { Marshal.ReleaseComObject(resources); }
    }

    /// <summary>Crea una carpeta (o devuelve la que ya hay) y devuelve su id.</summary>
    public string EnsureFolder(string parentId, string name)
    {
        if (List(parentId).FirstOrDefault(o => o.IsFolder && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            return existing.Id;
        }
        var values = (IPortableDeviceValues)new PortableDeviceValuesClass();
        try
        {
            var parentKey = WpdKeys.ParentId;
            values.SetStringValue(ref parentKey, parentId);
            var nameKey = WpdKeys.ObjectName;
            values.SetStringValue(ref nameKey, name);
            var originalKey = WpdKeys.OriginalFileName;
            values.SetStringValue(ref originalKey, name);
            var typeKey = WpdKeys.ContentType;
            var folder = WpdKeys.FolderType;
            values.SetGuidValue(ref typeKey, ref folder);
            var id = IntPtr.Zero;
            _content.CreateObjectWithPropertiesOnly(values, ref id);
            var result = Marshal.PtrToStringUni(id) ?? "";
            Marshal.FreeCoTaskMem(id);
            return result;
        }
        finally { Marshal.ReleaseComObject(values); }
    }

    /// <summary>Escribe un archivo nuevo en una carpeta (si ya había uno con ese nombre, se borra antes).</summary>
    public void Write(string parentId, string name, byte[] data, Action<double>? progress = null)
    {
        using var source = new MemoryStream(data, writable: false);
        Write(parentId, name, source, data.Length, progress);
    }

    /// <summary>
    /// Como Write, pero leyendo de un flujo (para archivos grandes, sin cargarlos enteros en memoria). Si falla o se cancela
    /// a medias, el archivo nuevo no se crea.
    /// </summary>
    public void Write(string parentId, string name, Stream source, long length, Action<double>? progress = null, CancellationToken token = default)
    {
        foreach (var old in List(parentId).Where(o => !o.IsFolder && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            Delete(old.Id);
        }
        var values = (IPortableDeviceValues)new PortableDeviceValuesClass();
        try
        {
            var parentKey = WpdKeys.ParentId;
            values.SetStringValue(ref parentKey, parentId);
            var nameKey = WpdKeys.ObjectName;
            values.SetStringValue(ref nameKey, Path.GetFileNameWithoutExtension(name));
            var originalKey = WpdKeys.OriginalFileName;
            values.SetStringValue(ref originalKey, name);
            var sizeKey = WpdKeys.ObjectSize;
            values.SetUnsignedLargeIntegerValue(ref sizeKey, (ulong)length);
            var typeKey = WpdKeys.ContentType;
            var generic = WpdKeys.GenericFileType;
            values.SetGuidValue(ref typeKey, ref generic);
            var formatKey = WpdKeys.ObjectFormat;
            var unspecified = WpdKeys.UnspecifiedFormat;
            values.SetGuidValue(ref formatKey, ref unspecified);

            uint optimal = 0;
            _content.CreateObjectWithPropertiesAndData(values, out var stream, ref optimal, IntPtr.Zero);
            try
            {
                var buffer = new byte[(int)Math.Clamp(optimal, 65536u, 1048576u)];
                var written = Marshal.AllocCoTaskMem(4);
                try
                {
                    long done = 0;
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        stream.Write(buffer, read, written);
                        done += read;
                        progress?.Invoke(length > 0 ? (double)done / length : 1);
                    }
                    if (done != length) throw new IOException($"Se esperaban {length} bytes y se han leído {done}.");
                }
                catch
                {
                    // Sin Commit el aparato no crea el archivo; Revert se lo dice ya (si sigue conectado).
                    try { stream.Revert(); } catch (COMException) { }
                    throw;
                }
                finally { Marshal.FreeCoTaskMem(written); }
                stream.Commit(0);
            }
            finally { Marshal.ReleaseComObject(stream); }
        }
        finally { Marshal.ReleaseComObject(values); }
    }

    /// <summary>Borra un archivo o una carpeta (con todo lo que tenga dentro).</summary>
    public void Delete(string id)
    {
        var collection = (IPortableDevicePropVariantCollection)new PortableDevicePropVariantCollectionClass();
        var value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(id) }; // VT_LPWSTR
        try
        {
            collection.Add(ref value);
            _content.Delete(1, collection, IntPtr.Zero); // PORTABLE_DEVICE_DELETE_WITH_RECURSION
        }
        finally
        {
            Marshal.FreeCoTaskMem(value.Pointer);
            Marshal.ReleaseComObject(collection);
        }
    }

    private static string? String(IPortableDeviceValues values, PropertyKey key)
    {
        try
        {
            values.GetStringValue(ref key, out var value);
            return value;
        }
        catch (COMException) { return null; }
    }

    private static Guid Guid(IPortableDeviceValues values, PropertyKey key)
    {
        try
        {
            values.GetGuidValue(ref key, out var value);
            return value;
        }
        catch (COMException) { return System.Guid.Empty; }
    }

    private static ulong ULong(IPortableDeviceValues values, PropertyKey key)
    {
        try
        {
            values.GetUnsignedLargeIntegerValue(ref key, out var value);
            return value;
        }
        catch (COMException) { return 0; }
    }

    /// <summary>Una fecha (WPD la da como VT_DATE; se admite también VT_FILETIME). Null si el aparato no la tiene.</summary>
    internal static DateTime? Date(IPortableDeviceValues values, PropertyKey key)
    {
        var variant = Marshal.AllocCoTaskMem(24);
        try
        {
            Marshal.Copy(new byte[24], 0, variant, 24);
            values.GetValue(ref key, variant);
            try
            {
                return Marshal.ReadInt16(variant) switch
                {
                    7 => DateTime.FromOADate(BitConverter.Int64BitsToDouble(Marshal.ReadInt64(variant, 8))), // VT_DATE
                    64 => DateTime.FromFileTime(Marshal.ReadInt64(variant, 8)), // VT_FILETIME
                    _ => null,
                };
            }
            finally { PropVariantClear(variant); }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { return null; }
        finally { Marshal.FreeCoTaskMem(variant); }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr variant);
}

// ---- Definiciones de la API (sacadas de las bibliotecas de tipos de PortableDeviceApi.dll y PortableDeviceTypes.dll) ----

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey(Guid fmtid, uint pid)
{
    public Guid Fmtid = fmtid;
    public uint Pid = pid;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort Type;
    [FieldOffset(8)] public IntPtr Pointer;
}

internal static class WpdKeys
{
    private static readonly Guid Object = new("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C");
    private static readonly Guid Client = new("204D9F0C-2292-4080-9F42-40664E70F859");
    private static readonly Guid Storage = new("01A3057A-74D6-4E80-BEA7-DC4C212CE50A");
    private static readonly Guid Device = new("26D4979A-E643-4626-9E2B-736DC0C92FDC");

    public static PropertyKey ParentId => new(Object, 3);
    public static PropertyKey ObjectName => new(Object, 4);
    public static PropertyKey ObjectFormat => new(Object, 6);
    public static PropertyKey ContentType => new(Object, 7);
    public static PropertyKey ObjectSize => new(Object, 11);
    public static PropertyKey OriginalFileName => new(Object, 12);
    public static PropertyKey DateCreated => new(Object, 18);
    public static PropertyKey DateModified => new(Object, 19);
    public static PropertyKey ResourceDefault => new(new Guid("E81E79BE-34F0-41BF-B53F-F1A06AE87842"), 0);
    public static PropertyKey ClientName => new(Client, 2);
    public static PropertyKey ClientMajor => new(Client, 3);
    public static PropertyKey ClientMinor => new(Client, 4);
    public static PropertyKey ClientRevision => new(Client, 5);
    public static PropertyKey ClientSecurityQos => new(Client, 8);
    public static PropertyKey StorageCapacity => new(Storage, 4);
    public static PropertyKey StorageFree => new(Storage, 5);
    public static PropertyKey DeviceSerialNumber => new(Device, 9);

    public static Guid FolderType { get; } = new("27E2E392-A111-48E0-AB0C-E17705A05F85");
    public static Guid FunctionalObjectType { get; } = new("99ED0160-17FF-4C44-9D98-1D7A6F941921");
    public static Guid GenericFileType { get; } = new("0085E0A6-8D34-45D7-BC5C-447E59C73D48");
    public static Guid UnspecifiedFormat { get; } = new("30000000-AE6C-4804-98BA-C57B46965FE7");
}

[ComImport, Guid("0af10cec-2ecd-4b92-9581-34f6ae0637f3")]
internal class PortableDeviceManagerClass;

[ComImport, Guid("f7c0039a-4762-488a-b4b3-760ef9a1ba9b")]
internal class PortableDeviceFtmClass;

[ComImport, Guid("0c15d503-d017-47ce-9016-7b3f978721cc")]
internal class PortableDeviceValuesClass;

[ComImport, Guid("08a99e2f-6d6d-4b80-af5a-baf2bcbe4cb9")]
internal class PortableDevicePropVariantCollectionClass;

[ComImport, Guid("a1567595-4c2f-4574-a6fa-ecef917b9a40"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceManager
{
    void GetDevices([In, Out, MarshalAs(UnmanagedType.LPArray)] IntPtr[]? ids, ref uint count);
    void RefreshDeviceList();
    void GetDeviceFriendlyName([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr name, ref uint length);
    void GetDeviceDescription([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr description, ref uint length);
    void GetDeviceManufacturer([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr manufacturer, ref uint length);
}

[ComImport, Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDevice
{
    void Open([MarshalAs(UnmanagedType.LPWStr)] string id, IPortableDeviceValues clientInfo);
    void SendCommand(uint flags, IPortableDeviceValues parameters, out IPortableDeviceValues results);
    void Content(out IPortableDeviceContent content);
    void Capabilities(out IntPtr capabilities);
    void Cancel();
    void Close();
}

[ComImport, Guid("6a96ed84-7c73-4480-9938-bf5af477d426"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceContent
{
    void EnumObjects(uint flags, [MarshalAs(UnmanagedType.LPWStr)] string parentId, IPortableDeviceValues? filter, out IEnumPortableDeviceObjectIDs objects);
    void Properties(out IPortableDeviceProperties properties);
    void Transfer(out IPortableDeviceResources resources);
    void CreateObjectWithPropertiesOnly(IPortableDeviceValues values, ref IntPtr objectId);
    void CreateObjectWithPropertiesAndData(IPortableDeviceValues values, out ComStream data, ref uint optimalWriteBufferSize, IntPtr cookie);
    void Delete(uint options, IPortableDevicePropVariantCollection objectIds, IntPtr results);
}

[ComImport, Guid("10ece955-cf41-4728-bfa0-41eedf1bbf19"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEnumPortableDeviceObjectIDs
{
    [PreserveSig]
    int Next(uint count, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] ids, ref uint fetched);
}

[ComImport, Guid("7f6d695c-03df-4439-a809-59266beee3a6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceProperties
{
    void GetSupportedProperties([MarshalAs(UnmanagedType.LPWStr)] string objectId, out IntPtr keys);
    void GetPropertyAttributes([MarshalAs(UnmanagedType.LPWStr)] string objectId, ref PropertyKey key, out IntPtr attributes);
    void GetValues([MarshalAs(UnmanagedType.LPWStr)] string objectId, IntPtr keys, out IPortableDeviceValues values);
}

[ComImport, Guid("fd8878ac-d841-4d17-891c-e6829cdb6934"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceResources
{
    void GetSupportedResources([MarshalAs(UnmanagedType.LPWStr)] string objectId, out IntPtr keys);
    void GetResourceAttributes([MarshalAs(UnmanagedType.LPWStr)] string objectId, ref PropertyKey key, out IntPtr attributes);
    void GetStream([MarshalAs(UnmanagedType.LPWStr)] string objectId, ref PropertyKey key, uint mode, ref uint optimalBufferSize, out ComStream stream);
}

[ComImport, Guid("89b2e422-4f1b-4316-bcef-a44afea83eb3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDevicePropVariantCollection
{
    void GetCount(out uint count);
    void GetAt(uint index, ref PropVariant value);
    void Add(ref PropVariant value);
}

[ComImport, Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceValues
{
    void GetCount(out uint count);
    void GetAt(uint index, ref PropertyKey key, IntPtr value);
    void SetValue(ref PropertyKey key, IntPtr value);
    void GetValue(ref PropertyKey key, IntPtr value);
    void SetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    void GetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string value);
    void SetUnsignedIntegerValue(ref PropertyKey key, uint value);
    void GetUnsignedIntegerValue(ref PropertyKey key, out uint value);
    void SetSignedIntegerValue(ref PropertyKey key, int value);
    void GetSignedIntegerValue(ref PropertyKey key, out int value);
    void SetUnsignedLargeIntegerValue(ref PropertyKey key, ulong value);
    void GetUnsignedLargeIntegerValue(ref PropertyKey key, out ulong value);
    void SetSignedLargeIntegerValue(ref PropertyKey key, long value);
    void GetSignedLargeIntegerValue(ref PropertyKey key, out long value);
    void SetFloatValue(ref PropertyKey key, float value);
    void GetFloatValue(ref PropertyKey key, out float value);
    void SetErrorValue(ref PropertyKey key, int value);
    void GetErrorValue(ref PropertyKey key, out int value);
    void SetKeyValue(ref PropertyKey key, ref PropertyKey value);
    void GetKeyValue(ref PropertyKey key, out PropertyKey value);
    void SetBoolValue(ref PropertyKey key, int value);
    void GetBoolValue(ref PropertyKey key, out int value);
    void SetIUnknownValue(ref PropertyKey key, [MarshalAs(UnmanagedType.IUnknown)] object value);
    void GetIUnknownValue(ref PropertyKey key, [MarshalAs(UnmanagedType.IUnknown)] out object value);
    void SetGuidValue(ref PropertyKey key, ref Guid value);
    void GetGuidValue(ref PropertyKey key, out Guid value);
}
