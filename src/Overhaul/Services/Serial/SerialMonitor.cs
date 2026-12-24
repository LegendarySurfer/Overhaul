using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace Overhaul.Services.Serial;

/// <summary>Lo que se añade al final de cada envío.</summary>
public sealed record LineEnding(string Name, string Value);

/// <summary>
/// El monitor serie: lo que imprime la placa y lo que se le envía. Sigue conectado aunque se cambie de sección, y si la
/// placa se desconecta sola (al reiniciar un ESP32 con USB propio, por ejemplo) se vuelve a conectar cuando reaparece.
/// Lee en un hilo propio; la pantalla se actualiza diez veces por segundo para no atascarse con placas muy habladoras.
/// </summary>
public sealed class SerialMonitor : INotifyPropertyChanged
{
    /// <summary>Lo que se guarda en pantalla: al pasarse, se quita lo más antiguo.</summary>
    private const int MaxChars = 400_000;

    private static SerialMonitor? _current;

    public static SerialMonitor Current => _current ??= new SerialMonitor();

    public static IReadOnlyList<int> BaudRates { get; } = [9600, 19200, 38400, 57600, 74880, 115200, 230400, 250000, 460800, 921600];

    public static IReadOnlyList<LineEnding> LineEndings { get; } =
    [
        new("Sin final de línea", ""),
        new("Nueva línea (\\n)", "\n"),
        new("Retorno de carro (\\r)", "\r"),
        new("Ambos (\\r\\n)", "\r\n"),
    ];

    private readonly object _sync = new();
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _pending = new();
    private readonly DispatcherTimer _flush;

    private SerialConnection? _connection;
    private Thread? _reader;
    private volatile bool _stopReading;
    private string _reconnectPort = "";

    private const string ChoosePortText = "Elige el puerto de la placa y pulsa «Conectar».";
    private const string NoPortText = "No hay ningún puerto serie: conecta una placa por USB para ver lo que escribe.";

    private string _selectedPort = "";
    private int _baudRate = 115200;
    private LineEnding _lineEnding;
    private volatile bool _showTimestamps;
    private string _status = ChoosePortText;
    private bool _connecting;

    // Estado del filtro de lo recibido (solo lo usa el hilo que lee).
    private bool _atLineStart = true;
    private int _escape;

    private SerialMonitor()
    {
        _lineEnding = LineEndings[1];
        _flush = new DispatcherTimer(DispatcherPriority.Background, Application.Current.Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        _flush.Tick += (_, _) => Flush();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Texto nuevo que hay que añadir al final.</summary>
    public event Action<string>? TextAppended;

    /// <summary>El texto se ha limpiado: hay que volver a leer <see cref="Text"/>.</summary>
    public event Action? TextReset;

    /// <summary>
    /// Se ha quitado el principio (estos caracteres) para no pasar del máximo. Se quita también de la pantalla, en vez de
    /// volver a poner el texto entero: con 300.000 caracteres, ponerlo entero congela la ventana medio segundo.
    /// </summary>
    public event Action<int>? TextTrimmed;

    /// <summary>Todo lo recibido que se guarda. Solo desde el hilo de la interfaz.</summary>
    public string Text => _text.ToString();

    /// <summary>Hay algo que limpiar o copiar.</summary>
    public bool HasText => _text.Length > 0;

    public bool IsConnected => _connection is not null;
    public bool IsDisconnected => !IsConnected && !_connecting;

    /// <summary>Se ha perdido la conexión y se espera a que vuelva el puerto para reconectar solo.</summary>
    public bool IsWaitingForPort => !IsConnected && _reconnectPort.Length > 0;
    public bool CanToggle => !_connecting && (IsConnected || SelectedPort.Length > 0);
    public string ConnectText => _connecting ? "Conectando…" : IsConnected ? "Desconectar" : "Conectar";

    public string Status
    {
        get => _status;
        private set
        {
            _status = value;
            Notify(nameof(Status));
        }
    }

    /// <summary>
    /// El puerto elegido. Un valor vacío no se acepta: es el selector, que se queda sin nada cuando la placa desaparece
    /// de la lista, y así se recuerda el puerto para reconectar y para volver a seleccionarlo cuando reaparezca.
    /// </summary>
    public string SelectedPort
    {
        get => _selectedPort;
        set
        {
            if (string.IsNullOrEmpty(value) || _selectedPort == value) return;
            _selectedPort = value;
            _reconnectPort = "";
            Notify(nameof(SelectedPort), nameof(CanToggle));
        }
    }

    /// <summary>
    /// La velocidad. Con el puerto abierto se cambia en él antes de darla por buena: si la placa (o su driver) no la
    /// acepta, el selector vuelve a la que sigue usando el puerto.
    /// </summary>
    public int BaudRate
    {
        get => _baudRate;
        set
        {
            if (_baudRate == value) return;
            if (_connection is { } connection)
            {
                try
                {
                    connection.SetBaudRate(value);
                    Status = $"Conectado a {connection.PortName} a {value} baudios.";
                }
                catch (IOException ex)
                {
                    Status = $"No se ha podido cambiar la velocidad a {value} baudios: {ex.Message} Sigue a {_baudRate}.";
                    // Después de que el selector termine de cambiar: si no, no vuelve a leer el valor.
                    Application.Current.Dispatcher.BeginInvoke(() => Notify(nameof(BaudRate)));
                    return;
                }
            }
            _baudRate = value;
            Notify(nameof(BaudRate));
        }
    }

    public LineEnding LineEnding
    {
        get => _lineEnding;
        set
        {
            _lineEnding = value ?? LineEndings[0];
            Notify(nameof(LineEnding));
        }
    }

    /// <summary>Poner la hora a cada línea recibida.</summary>
    public bool ShowTimestamps
    {
        get => _showTimestamps;
        set
        {
            _showTimestamps = value;
            Notify(nameof(ShowTimestamps));
        }
    }

    // ---- Conectar y desconectar ----

    public async Task ToggleAsync()
    {
        if (IsConnected) Disconnect();
        else await ConnectAsync();
    }

    /// <summary>
    /// Abre el puerto fuera del hilo de la ventana: con un puerto Bluetooth, Windows intenta conectar con el otro aparato
    /// y puede tardar varios segundos.
    /// </summary>
    public async Task ConnectAsync()
    {
        if (IsConnected || _connecting || SelectedPort.Length == 0) return;
        _reconnectPort = "";
        var port = SelectedPort;
        var baudRate = BaudRate;
        _connecting = true;
        Status = $"Conectando a {port}…";
        NotifyConnection();
        SerialConnection connection;
        try
        {
            connection = await Task.Run(() => SerialConnection.Open(port, baudRate));
        }
        catch (UnauthorizedAccessException)
        {
            Status = $"{port} está ocupado: lo tiene abierto otro programa (Arduino IDE, otro monitor serie, esptool…). Ciérralo y vuelve a intentarlo.";
            Log.Warning($"Monitor serie: {port} está ocupado por otro programa.");
            return;
        }
        catch (FileNotFoundException)
        {
            Status = $"{port} ya no existe: ¿se ha desconectado la placa?";
            return;
        }
        catch (IOException ex)
        {
            Status = ex.Message;
            Log.Warning($"Monitor serie: {ex.Message}");
            return;
        }
        finally
        {
            _connecting = false;
            NotifyConnection();
        }

        // Si se ha cambiado la velocidad mientras se abría, se aplica ya.
        if (BaudRate != baudRate)
        {
            try
            {
                connection.SetBaudRate(BaudRate);
            }
            catch (IOException)
            {
                _baudRate = baudRate;
                Notify(nameof(BaudRate));
            }
        }
        _connection = connection;
        StartReading(connection);
        Status = $"Conectado a {port} a {BaudRate} baudios.";
        Log.Info($"Monitor serie: conectado a {port} a {BaudRate} baudios.");
        NotifyConnection();
    }

    public void Disconnect() => Close($"Desconectado de {_connection?.PortName}.", logIt: true);

    /// <summary>
    /// Suelta el puerto para que lo use otro (esptool al grabar la placa): se desconecta si lo tenía y deja de esperar a
    /// que vuelva, para no reconectarse cuando la placa se reinicie a mitad de grabar.
    /// </summary>
    public void Release(string port)
    {
        if (IsConnected && _connection?.PortName == port) Close($"Desconectado de {port}: se está grabando la placa.", logIt: true);
        if (_reconnectPort == port)
        {
            _reconnectPort = "";
            Status = $"Desconectado de {port}: se está grabando la placa.";
            NotifyConnection();
        }
    }

    /// <summary>Al cerrar Overhaul.</summary>
    public static void Shutdown() => _current?.Close("", logIt: false);

    private void Close(string status, bool logIt)
    {
        if (_connection is not { } connection) return;
        _connection = null;
        _stopReading = true;
        _reader?.Join(1000); // La lectura vuelve como mucho a los 100 ms.
        _reader = null;
        connection.Dispose();
        Flush();
        _flush.Stop();
        if (status.Length > 0) Status = status;
        if (logIt) Log.Info($"Monitor serie: desconectado de {connection.PortName}.");
        NotifyConnection();
    }

    /// <summary>Se llama cada vez que cambia la lista de puertos: elige uno si no hay ninguno y reconecta si toca.</summary>
    public async Task OnPortsChangedAsync(IReadOnlyList<SerialPortInfo> ports)
    {
        if (!IsConnected && _reconnectPort.Length == 0 && ports.All(p => p.Name != SelectedPort))
        {
            // La primera placa USB; si no hay, el primer puerto.
            var board = BoardsState.Current.Boards.FirstOrDefault(b => b.HasPort);
            if ((board?.Port ?? ports.FirstOrDefault()?.Name) is { } first) SelectedPort = first;
        }
        // Sin conexión ni reconexión pendiente, el estado dice qué hacer según haya puertos o no.
        if (!IsConnected && !_connecting && _reconnectPort.Length == 0 && Status is ChoosePortText or NoPortText)
        {
            Status = ports.Count == 0 ? NoPortText : ChoosePortText;
        }
        if (!IsConnected && _reconnectPort.Length > 0 && ports.Any(p => p.Name == _reconnectPort))
        {
            var port = _reconnectPort;
            Log.Info($"Monitor serie: {port} ha vuelto, reconectando.");
            await ConnectAsync();
            if (!IsConnected) _reconnectPort = port; // Aún no está lista: se probará en el siguiente aviso.
        }
        Notify(nameof(SelectedPort)); // Para que el selector vuelva a marcarlo si había desaparecido de la lista.
    }

    private void ConnectionLost(SerialConnection connection, Exception error)
    {
        if (_connection != connection) return; // Ya se había desconectado a propósito.
        Close("", logIt: false);
        _reconnectPort = connection.PortName;
        Status = $"Se ha perdido la conexión con {connection.PortName}: ¿se ha desconectado o reiniciado la placa? Se volverá a conectar sola cuando reaparezca.";
        Log.Warning($"Monitor serie: se ha perdido la conexión con {connection.PortName} ({error.Message}).");
    }

    // ---- Leer ----

    private void StartReading(SerialConnection connection)
    {
        _stopReading = false;
        _atLineStart = true;
        _escape = 0;
        _reader = new Thread(() => ReadLoop(connection)) { IsBackground = true, Name = $"Overhaul: monitor serie {connection.PortName}" };
        _reader.Start();
        _flush.Start();
    }

    private void ReadLoop(SerialConnection connection)
    {
        var buffer = new byte[8192];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var decoder = Encoding.UTF8.GetDecoder(); // Guarda los caracteres partidos entre dos lecturas.
        while (!_stopReading)
        {
            int read;
            try
            {
                read = connection.Read(buffer);
            }
            catch (Exception ex)
            {
                if (!_stopReading) Application.Current?.Dispatcher.InvokeAsync(() => ConnectionLost(connection, ex));
                return;
            }
            if (read == 0) continue;
            var count = decoder.GetChars(buffer, 0, read, chars, 0);
            var text = Filter(chars.AsSpan(0, count));
            if (text.Length == 0) continue;
            lock (_sync) _pending.Append(text);
        }
    }

    /// <summary>
    /// Limpia lo recibido para la pantalla: quita los colores de terminal (los logs de ESP-IDF los llevan), los retornos
    /// de carro y los caracteres de control, y pone la hora al principio de cada línea si se ha pedido.
    /// </summary>
    private string Filter(ReadOnlySpan<char> chars)
    {
        var result = new StringBuilder(chars.Length + 16);
        string? time = null;
        foreach (var c in chars)
        {
            if (_escape == 1)
            {
                _escape = c == '[' ? 2 : 0;
                continue;
            }
            if (_escape == 2)
            {
                if (c is >= '@' and <= '~') _escape = 0; // Fin de la secuencia («m» en los colores).
                continue;
            }
            if (c == '\x1b')
            {
                _escape = 1;
                continue;
            }
            if (c == '\n')
            {
                result.Append(Environment.NewLine);
                _atLineStart = true;
                continue;
            }
            if (c == '\r' || (char.IsControl(c) && c != '\t')) continue;
            if (_atLineStart && _showTimestamps)
            {
                time ??= DateTime.Now.ToString("HH:mm:ss.fff") + "  ";
                result.Append(time);
            }
            _atLineStart = false;
            result.Append(c);
        }
        return result.ToString();
    }

    /// <summary>Pasa lo recibido a la pantalla (en el hilo de la interfaz).</summary>
    private void Flush()
    {
        string chunk;
        lock (_sync)
        {
            if (_pending.Length == 0) return;
            chunk = _pending.ToString();
            _pending.Clear();
        }
        var wasEmpty = _text.Length == 0;
        _text.Append(chunk);
        TextAppended?.Invoke(chunk);
        if (wasEmpty) Notify(nameof(HasText));
        if (_text.Length <= MaxChars) return;

        // Se queda con las tres cuartas partes más recientes, empezando en una línea entera.
        var cut = _text.Length - MaxChars * 3 / 4;
        var newline = _text.ToString(cut, Math.Min(_text.Length - cut, 8192)).IndexOf('\n');
        var removed = newline >= 0 ? cut + newline + 1 : cut;
        _text.Remove(0, removed);
        TextTrimmed?.Invoke(removed);
    }

    public void Clear()
    {
        lock (_sync) _pending.Clear();
        _text.Clear();
        TextReset?.Invoke();
        Notify(nameof(HasText));
    }

    // ---- Enviar y reiniciar ----

    public async Task SendAsync(string text)
    {
        if (_connection is not { } connection) return;
        var data = Encoding.UTF8.GetBytes(text + LineEnding.Value);
        if (data.Length == 0) return;
        try
        {
            await Task.Run(() => connection.Write(data));
        }
        catch (IOException ex) when (_connection == connection)
        {
            Status = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Se ha desconectado (o se ha perdido la conexión) mientras se enviaba: el estado ya lo dice.
        }
    }

    /// <summary>
    /// Reinicia la placa con las líneas DTR y RTS, como Arduino IDE y esptool: en un ESP32 (con chip USB-serie o con USB
    /// propio) RTS solo pulsa el botón EN; en un Arduino Uno, volver a activar DTR lo reinicia. Al final, la placa
    /// arranca normal, con su programa.
    /// </summary>
    public async Task ResetAsync()
    {
        if (_connection is not { } connection) return;
        try
        {
            await Task.Run(async () =>
            {
                connection.SetDtr(false);
                connection.SetRts(true);  // EN a 0: placa en reinicio.
                await Task.Delay(120);
                connection.SetRts(false); // EN a 1 con IO0 a 1: arranca su programa.
                await Task.Delay(60);
                connection.SetDtr(true);
                connection.SetRts(true);
            });
            Log.Info($"Monitor serie: placa de {connection.PortName} reiniciada.");
        }
        catch (IOException ex) when (_connection == connection)
        {
            Status = $"No se ha podido reiniciar la placa: {ex.Message}";
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Las placas con USB propio (ESP32-S3, C3…) desaparecen al reiniciarse y el puerto se cierra a mitad: es lo
            // normal, y el monitor se vuelve a conectar solo cuando reaparece.
            Log.Info($"Monitor serie: placa de {connection.PortName} reiniciada (el puerto se ha cerrado al reiniciarse).");
        }
    }

    private void NotifyConnection() => Notify(nameof(IsConnected), nameof(IsDisconnected), nameof(CanToggle), nameof(ConnectText));

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
