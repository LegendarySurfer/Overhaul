using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Overhaul.Services.Serial;

/// <summary>
/// Un puerto serie abierto, con la API de Windows directamente: 8 bits, sin paridad, 1 bit de parada y sin control de
/// flujo, como el monitor serie de Arduino. Se hace a mano (y no con System.IO.Ports) para que desenchufar la placa con
/// el puerto abierto, algo que con un ESP32 pasa a cada rato, sea solo un error de lectura y nunca tumbe Overhaul.
/// La lectura espera como mucho 100 ms: así el hilo que lee puede pararse enseguida y las escrituras no esperan.
/// </summary>
internal sealed class SerialConnection : IDisposable
{
    private readonly SafeFileHandle _handle;
    private bool _dtr = true;

    private SerialConnection(string portName, SafeFileHandle handle)
    {
        PortName = portName;
        _handle = handle;
    }

    public string PortName { get; }

    /// <summary>
    /// Abre el puerto con DTR y RTS activados, como hacen Arduino IDE y PlatformIO: así funcionan las placas con USB
    /// propio (ESP32-S3, Leonardo, Pico), que no envían nada hasta que alguien «abre» el puerto.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">Otro programa tiene el puerto abierto.</exception>
    /// <exception cref="FileNotFoundException">El puerto no existe (la placa se ha desconectado).</exception>
    /// <exception cref="IOException">Cualquier otro error.</exception>
    public static SerialConnection Open(string portName, int baudRate)
    {
        var handle = CreateFileW(@"\\.\" + portName, GenericRead | GenericWrite, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw error switch
            {
                ErrorAccessDenied => new UnauthorizedAccessException($"{portName} está en uso."),
                ErrorFileNotFound => new FileNotFoundException($"{portName} no existe."),
                _ => new IOException($"No se puede abrir {portName}: {new Win32Exception(error).Message}", error),
            };
        }

        var connection = new SerialConnection(portName, handle);
        try
        {
            SetupComm(handle, 64 * 1024, 4096); // Búfer grande: a 921600 baudios llegan 90 KB por segundo.
            connection.Configure(baudRate);
            var timeouts = new CommTimeouts
            {
                // Devuelve en cuanto llega algo; si no llega nada, a los 100 ms.
                ReadIntervalTimeout = uint.MaxValue,
                ReadTotalTimeoutMultiplier = uint.MaxValue,
                ReadTotalTimeoutConstant = 100,
                WriteTotalTimeoutConstant = 2000,
            };
            Check(SetCommTimeouts(handle, ref timeouts));
            PurgeComm(handle, PurgeRxClear | PurgeTxClear);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void SetBaudRate(int baudRate) => Configure(baudRate);

    private void Configure(int baudRate)
    {
        var dcb = new Dcb { Length = (uint)Marshal.SizeOf<Dcb>() };
        Check(GetCommState(_handle, ref dcb));
        dcb.BaudRate = (uint)baudRate;
        dcb.Flags = FlagBinary | (DtrControlEnable << 4) | (RtsControlEnable << 12);
        dcb.ByteSize = 8;
        dcb.Parity = 0;   // Sin paridad.
        dcb.StopBits = 0; // 1 bit de parada.
        Check(SetCommState(_handle, ref dcb));
        _dtr = true;
    }

    /// <summary>Lee lo que haya llegado. Devuelve 0 si en 100 ms no ha llegado nada.</summary>
    /// <exception cref="IOException">El puerto ya no funciona (normalmente, la placa se ha desconectado).</exception>
    public int Read(byte[] buffer)
    {
        if (!ReadFile(_handle, buffer, buffer.Length, out var read, IntPtr.Zero)) throw LastError("leer");
        return read;
    }

    public void Write(byte[] data)
    {
        if (!WriteFile(_handle, data, data.Length, out var written, IntPtr.Zero)) throw LastError("enviar");
        if (written < data.Length) throw new IOException("La placa no ha aceptado los datos a tiempo.");
    }

    public void SetDtr(bool on)
    {
        Check(EscapeCommFunction(_handle, on ? SetDtrCode : ClrDtrCode));
        _dtr = on;
    }

    /// <summary>
    /// Cambia RTS. Con el driver usbser.sys de Windows (placas con USB propio), el cambio de RTS no llega a la placa hasta
    /// que se vuelve a enviar DTR, así que se reenvía tal cual (lo mismo que hace esptool).
    /// </summary>
    public void SetRts(bool on)
    {
        Check(EscapeCommFunction(_handle, on ? SetRtsCode : ClrRtsCode));
        Check(EscapeCommFunction(_handle, _dtr ? SetDtrCode : ClrDtrCode));
    }

    public void Dispose() => _handle.Dispose();

    private static void Check(bool ok)
    {
        if (!ok) throw LastError("configurar");
    }

    private static IOException LastError(string action)
    {
        var error = Marshal.GetLastPInvokeError();
        return new IOException($"No se ha podido {action} el puerto: {new Win32Exception(error).Message}", error);
    }

    // ---- API de Windows ----

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const int ErrorFileNotFound = 2;
    private const int ErrorAccessDenied = 5;
    private const uint PurgeTxClear = 0x0004;
    private const uint PurgeRxClear = 0x0008;
    private const uint SetRtsCode = 3;
    private const uint ClrRtsCode = 4;
    private const uint SetDtrCode = 5;
    private const uint ClrDtrCode = 6;
    private const uint FlagBinary = 0x0001;
    private const uint DtrControlEnable = 1;
    private const uint RtsControlEnable = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint Length;
        public uint BaudRate;
        public uint Flags; // fBinary, fParity, control de DTR (bits 4-5), de RTS (bits 12-13)…
        public ushort Reserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public byte XonChar;
        public byte XoffChar;
        public byte ErrorChar;
        public byte EofChar;
        public byte EvtChar;
        public ushort Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommState(SafeFileHandle handle, ref Dcb dcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle handle, ref Dcb dcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle handle, ref CommTimeouts timeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetupComm(SafeFileHandle handle, uint inQueue, uint outQueue);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PurgeComm(SafeFileHandle handle, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool EscapeCommFunction(SafeFileHandle handle, uint function);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle handle, byte[] buffer, int toRead, out int read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, int toWrite, out int written, IntPtr overlapped);
}
