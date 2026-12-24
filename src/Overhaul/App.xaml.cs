using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Overhaul.Services;
using Overhaul.Services.Health;
using Overhaul.Services.SelfUpdate;
using Overhaul.Services.Usb;

namespace Overhaul;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Overhaul está en español: las fechas y los números se escriben a la española aunque Windows esté en otro idioma
        // (y las consultas que dependen del formato, como las del registro de eventos, no cambian de un equipo a otro).
        CultureInfo.DefaultThreadCurrentCulture = MachineInfo.Spanish;
        CultureInfo.CurrentCulture = MachineInfo.Spanish;
        // Las codificaciones antiguas (Windows-1252 de los MOBI viejos, las que declaran los FB2, TXT y HTML…) no vienen
        // de serie en .NET: se añaden una vez para toda la aplicación.
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        // Abierto por la versión de antes para instalarse en su lugar: hace el cambio y se cierra (ver SelfUpdater).
        if (SelfUpdater.RunInstallerIfAsked(e.Args))
        {
            Shutdown();
            return;
        }
        TemporaryCopy.ReadArguments(e.Args);
        SelfUpdater.ReadArguments(e.Args);

        // Overhaul siempre trabaja como administrador: si no lo es, se relanza pidiendo permiso.
        if (!Elevation.IsAdministrator() && !DevelopmentWithoutElevation())
        {
            if (!Elevation.TryRestartElevated(e.Args))
            {
                MessageBox.Show("Overhaul necesita permisos de administrador. Vuelve a abrirlo y acepta el aviso de Windows.",
                    "Overhaul", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            Shutdown();
            return;
        }

        // Una sola instancia por equipo (si este Overhaul lo ha abierto otro al pasar del USB al equipo o al revés, se
        // espera a que el otro se cierre).
        TemporaryCopy.WaitForPrevious();
        _singleInstance = new Mutex(initiallyOwned: true, @"Global\Overhaul", out var isFirstInstance);
        if (!isFirstInstance)
        {
            _singleInstance.Dispose();
            _singleInstance = null;
            MessageBox.Show("Overhaul ya está abierto en este equipo.", "Overhaul", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledUiException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Error no controlado en segundo plano", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) Log.Error("Error fatal", ex);
            Log.Close();
        };

        Log.AttachTo(Dispatcher);
        Log.Info($"Overhaul {AppInfo.Version}: sesión iniciada.");
        if (!Elevation.IsAdministrator()) Log.Warning("Ejecutando sin permisos de administrador (modo de desarrollo).");
        // Antes de leer ningún ajuste: las carpetas de las versiones anteriores pasan a la carpeta datos (oculta).
        AppPaths.MigrateOldFolders();
        // Antes de nada más: si Overhaul acaba de volver al USB, trae lo último de la copia temporal y la borra.
        TemporaryCopy.CleanUpIfAsked();
        UsbBackup.WarnLeftovers();
        _ = StartSessionLogAsync();

        ApplyTheme();
        Preferences.Current.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Preferences.Theme)) ApplyTheme();
        };

        var window = new global::Overhaul.MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstance is not null)
        {
            Services.Serial.SerialMonitor.Shutdown();
            Services.Network.TrafficCapture.StopIfRunning();
            Log.Info("Sesión finalizada.");
            Log.Close();
            _singleInstance.ReleaseMutex();
            _singleInstance.Dispose();
        }
        base.OnExit(e);
    }

    /// <summary>
    /// Tema claro u oscuro, o el de Windows (y cambia con él). ThemeMode cambia el diccionario Fluent de App.xaml por el
    /// del tema elegido; todos los colores de Overhaul salen de ahí (DynamicResource), así que la ventana cambia al momento.
    /// </summary>
    private void ApplyTheme()
    {
#pragma warning disable WPF0001 // ThemeMode todavía es experimental en WPF.
        ThemeMode = Preferences.Current.Theme switch
        {
            AppTheme.Light => ThemeMode.Light,
            AppTheme.Dark => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
#pragma warning restore WPF0001
    }

    /// <summary>Abre el registro de este equipo (en su carpeta, por su ID) y anota los datos del equipo.</summary>
    private static async Task StartSessionLogAsync()
    {
        try
        {
            var machine = await MachineInfo.GetMachineIdAsync();
            // Fuera del hilo de la ventana: la primera vez pasa los registros sueltos de antes y, si pasa de un mega, lo recorta.
            await Task.Run(() => Log.OpenFile(AppPaths.Machine(machine.Id)));
            _ = HealthState.Current.LoadAsync(machine.Id);
            _ = Task.Run(() => OldDataCleanup.Run(machine.Id));

            var origin = machine.FromBios ? "número de serie de la BIOS" : "nombre del equipo; la BIOS no trae un número de serie válido";
            Log.Info($"Equipo: {Environment.MachineName} · ID: {machine.Id} ({origin}).");
            var info = await MachineInfo.GetAsync();
            Log.Info($"{info.ManufacturerModel} · {info.Windows.Title} ({info.Windows.Detail}).");
            Log.Debug($"Carpeta de Overhaul: {AppPaths.Root}");
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido iniciar el registro de la sesión", ex);
        }
    }

    private void OnUnhandledUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Error inesperado en la interfaz", e.Exception);
        MessageBox.Show($"Se ha producido un error inesperado:\n\n{e.Exception.Message}\n\nOverhaul sigue abierto y los detalles están en el registro.",
            "Overhaul", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    /// <summary>
    /// Solo en compilaciones Debug: con la variable de entorno OVERHAUL_SIN_ADMIN=1 se abre sin pedir
    /// permisos de administrador, para trabajar en la interfaz sin el aviso de UAC.
    /// </summary>
    private static bool DevelopmentWithoutElevation()
    {
#if DEBUG
        return Environment.GetEnvironmentVariable("OVERHAUL_SIN_ADMIN") == "1";
#else
        return false;
#endif
    }
}
