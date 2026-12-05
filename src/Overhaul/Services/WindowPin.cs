using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Overhaul.Services;

/// <summary>
/// «Siempre visible» para la ventana principal y, en experimental, su transparencia mientras se usa otra ventana (se ve
/// entera otra vez al volver a ella o al pasar el ratón por encima).
/// Los programas que abre Overhaul (instaladores, el Administrador de dispositivos, el navegador…) tienen que salir
/// delante: antes de abrirlos se llama a LetOthersInFront y Overhaul deja de estar por encima hasta que se vuelve a él.
/// </summary>
public static class WindowPin
{
    private const byte FadedAlpha = 178; // 70 %
    private const byte AlphaStep = 26; // Unos 80 ms de fundido.

    private static Window? _window;
    private static IntPtr _handle;
    private static bool _appActive = true;
    private static bool _suspended;
    private static bool _deactivatedSinceSuspended;
    private static byte _alpha = 255;
    private static byte _targetAlpha = 255;
    private static bool _layered;
    private static readonly DispatcherTimer Fade = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private static readonly DispatcherTimer SuspendTimeout = new() { Interval = TimeSpan.FromSeconds(15) };

    public static void Attach(Window window)
    {
        _window = window;
        _handle = new WindowInteropHelper(window).Handle;
        HwndSource.FromHwnd(_handle)?.AddHook(WindowMessage);

        Preferences.Current.PropertyChanged += Preferences_PropertyChanged;
        Application.Current.Activated += (_, _) =>
        {
            _appActive = true;
            _suspended = false;
            Apply();
        };
        Application.Current.Deactivated += (_, _) =>
        {
            _appActive = false;
            _deactivatedSinceSuspended = true;
            Apply();
        };
        window.MouseEnter += (_, _) => Apply();
        window.MouseLeave += (_, _) => Apply();
        Fade.Tick += Fade_Tick;

        // Si el programa no llega a abrir ninguna ventana, Overhaul no pierde el foco: pasado un rato vuelve a estar encima.
        SuspendTimeout.Tick += (_, _) =>
        {
            SuspendTimeout.Stop();
            if (!_suspended || _deactivatedSinceSuspended) return;
            _suspended = false;
            Apply();
        };
        Apply();
    }

    /// <summary>
    /// Antes de abrir otro programa: si Overhaul está «siempre visible», deja de estarlo para que ese programa salga delante,
    /// hasta que se vuelve a Overhaul. Se puede llamar desde cualquier hilo.
    /// </summary>
    public static void LetOthersInFront()
    {
        if (Application.Current?.Dispatcher is not { } dispatcher) return;
        if (!dispatcher.CheckAccess())
        {
            // Si el hilo de la interfaz no responde a tiempo, el programa se abre igual (como mucho, detrás de Overhaul).
            dispatcher.Invoke(LetOthersInFront, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2));
            return;
        }
        if (_window is null || !Preferences.Current.AlwaysOnTop) return;
        _suspended = true;
        _deactivatedSinceSuspended = false;
        SuspendTimeout.Stop();
        SuspendTimeout.Start();
        Apply();
    }

    private static void Preferences_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Preferences.AlwaysOnTop) or nameof(Preferences.FadeWhenInactive)) Apply();
    }

    private static void Apply()
    {
        if (_window is null) return;
        var preferences = Preferences.Current;
        var topmost = preferences.AlwaysOnTop && !_suspended;
        // Se quita antes de que el otro programa abra su ventana (WPF lo hace al momento, con SetWindowPos).
        if (_window.Topmost != topmost) _window.Topmost = topmost;

        var faded = topmost && preferences.FadeWhenInactive && !_appActive && !_window.IsMouseOver &&
                    _window.WindowState != WindowState.Minimized;
        FadeTo(faded ? FadedAlpha : (byte)255);
    }

    private static void FadeTo(byte alpha)
    {
        _targetAlpha = alpha;
        if (_alpha == _targetAlpha)
        {
            Fade.Stop();
            return;
        }
        if (!Fade.IsEnabled) Fade.Start();
    }

    private static void Fade_Tick(object? sender, EventArgs e)
    {
        _alpha = _alpha < _targetAlpha
            ? (byte)Math.Min(_targetAlpha, _alpha + AlphaStep)
            : (byte)Math.Max(_targetAlpha, _alpha - AlphaStep);
        SetAlpha(_alpha);
        if (_alpha == _targetAlpha) Fade.Stop();
    }

    /// <summary>
    /// Transparencia de la ventana entera con WS_EX_LAYERED (Window.Opacity solo funciona con AllowsTransparency, que quita
    /// el marco de Windows). Opaca del todo, deja de ser «layered» para que Windows la dibuje como siempre.
    /// </summary>
    private static void SetAlpha(byte alpha)
    {
        if (_handle == IntPtr.Zero) return;
        var style = GetWindowLongPtr(_handle, GwlExStyle).ToInt64();
        _layered = alpha != 255;
        if (!_layered)
        {
            if ((style & WsExLayered) != 0) SetWindowLongPtr(_handle, GwlExStyle, new IntPtr(style & ~WsExLayered));
            return;
        }
        if ((style & WsExLayered) == 0) SetWindowLongPtr(_handle, GwlExStyle, new IntPtr(style | WsExLayered));
        SetLayeredWindowAttributes(_handle, 0, alpha, LwaAlpha);
    }

    /// <summary>
    /// WPF quita WS_EX_LAYERED a las ventanas sin AllowsTransparency (lo hace al recibir WM_STYLECHANGING): mientras Overhaul
    /// quiere la ventana transparente, ese mensaje se da por atendido aquí y WPF no lo ve. Este gancho va antes que el de WPF.
    /// </summary>
    private static IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmStyleChanging && (int)wParam.ToInt64() == GwlExStyle && _layered) handled = true;
        return IntPtr.Zero;
    }

    private const int WmStyleChanging = 0x007C;
    private const int GwlExStyle = -20;
    private const long WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x2;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
}
