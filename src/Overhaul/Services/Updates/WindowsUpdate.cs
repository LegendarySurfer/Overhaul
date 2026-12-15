using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Overhaul.Services.Updates;

/// <summary>A qué grupo pertenece una actualización en la pantalla.</summary>
public enum UpdateKind { Quality, Driver, Defender, Optional, Upgrade }

/// <summary>
/// Una actualización encontrada por Windows Update. Com es el objeto IUpdate del propio Windows, que hace falta
/// para descargarla e instalarla.
/// </summary>
public sealed record WindowsUpdateInfo(
    string Id,
    UpdateKind Kind,
    string Title,
    string Detail,
    bool MayRequireReboot,
    object Com,
    bool IsDriver = false);

/// <summary>
/// Un driver que ofrece Windows Update, con lo necesario para saber a qué dispositivo va.
/// HardwareId es el identificador de hardware (o compatible) del dispositivo para el que es.
/// </summary>
public sealed record WindowsDriverOffer(
    WindowsUpdateInfo Update,
    string HardwareId,
    string Model,
    string DriverClass,
    string Manufacturer,
    string Version,
    DateTime? Date,
    bool IsOptional,
    string SizeText);

/// <summary>Resultado de instalar una actualización.</summary>
public sealed record UpdateInstallResult(WindowsUpdateInfo Update, bool Succeeded, bool RebootRequired, string Message);

/// <summary>Estado de Windows Update en este equipo, sin buscar nada.</summary>
public sealed record WindowsUpdateStatus(bool RebootPending, DateTime? LastSearch, DateTime? LastInstall, bool ManagedByOrganization);

/// <summary>
/// Windows Update a través de su propia API (Microsoft.Update.Session), la misma que usa Configuración: no hace falta
/// instalar nada. Buscar no necesita permisos; descargar e instalar, sí (Overhaul ya se abre como administrador).
/// </summary>
internal static partial class WindowsUpdate
{
    private const string ClientId = "Overhaul";

    // Clasificaciones de Windows Update: identificadores fijos, iguales en todos los idiomas.
    private const string Drivers = "ebfc1fc5-71a4-4f7b-9aca-3b9a503104a0";
    private const string DefinitionUpdates = "e0789628-ce08-4437-be74-2495b842f43b";
    private const string Upgrades = "3689bdc8-b205-4af4-8d4a-a63924c5e9d5";

    // OperationResultCode de la API.
    private const int Succeeded = 2;
    private const int SucceededWithErrors = 3;

    /// <summary>Lo más que se espera a una búsqueda: si Windows Update se queda colgado, Overhaul no se queda ocupado para siempre.</summary>
    private static readonly TimeSpan SearchLimit = TimeSpan.FromMinutes(30);

    private static dynamic? _session;

    private static dynamic Session => _session ??= CreateSession();

    private static dynamic CreateSession()
    {
        var type = Type.GetTypeFromProgID("Microsoft.Update.Session")
                   ?? throw new InvalidOperationException("Este Windows no tiene el servicio de Windows Update.");
        dynamic session = Activator.CreateInstance(type)!;
        session.ClientApplicationID = ClientId;
        return session;
    }

    // ---- Estado ----

    public static WindowsUpdateStatus ReadStatus()
    {
        var rebootPending = false;
        DateTime? lastSearch = null, lastInstall = null;
        try
        {
            dynamic systemInfo = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.SystemInfo")!)!;
            rebootPending = systemInfo.RebootRequired;
        }
        catch (Exception ex)
        {
            Log.Debug($"Windows Update: no se ha podido saber si hay un reinicio pendiente: {ex.Message}");
        }
        try
        {
            dynamic autoUpdate = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.AutoUpdate")!)!;
            lastSearch = LocalTime(autoUpdate.Results.LastSearchSuccessDate);
            lastInstall = LocalTime(autoUpdate.Results.LastInstallationSuccessDate);
        }
        catch (Exception ex)
        {
            Log.Debug($"Windows Update: no se han podido leer las fechas de la última búsqueda e instalación: {ex.Message}");
        }
        return new WindowsUpdateStatus(rebootPending, lastSearch, lastInstall, IsManagedByOrganization());
    }

    /// <summary>Si las actualizaciones vienen de un servidor de la empresa (WSUS) en lugar de Windows Update.</summary>
    private static bool IsManagedByOrganization()
    {
        try
        {
            using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
            using var autoUpdate = policy?.OpenSubKey("AU");
            return policy?.GetValue("WUServer") is string { Length: > 0 } && autoUpdate?.GetValue("UseWUServer") is 1;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>La API da las fechas en UTC; sin fecha (nunca) llega como el año 1601 o 1899.</summary>
    private static DateTime? LocalTime(object? value) =>
        value is DateTime date && date.Year > 2000 ? DateTime.SpecifyKind(date, DateTimeKind.Utc).ToLocalTime() : null;

    // ---- Buscar ----

    public static IReadOnlyList<WindowsUpdateInfo> Search(TaskContext context)
    {
        context.Report("Buscando actualizaciones (puede tardar unos minutos)…");
        var result = RunSearch("IsInstalled=0 and IsHidden=0", context.Token);

        var updates = new List<WindowsUpdateInfo>();
        int count = result.Updates.Count;
        for (var i = 0; i < count; i++)
        {
            try
            {
                object update = result.Updates.Item(i);
                updates.Add(Describe(update));
            }
            catch (Exception ex)
            {
                Log.Warning($"Windows Update: no se ha podido leer una actualización: {ex.Message}");
            }
        }
        return updates.OrderBy(u => u.Kind).ThenBy(u => u.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Solo los drivers, con el dispositivo al que va cada uno (también los opcionales).</summary>
    public static IReadOnlyList<WindowsDriverOffer> SearchDrivers(TaskContext context)
    {
        context.Report("Buscando drivers en Windows Update…");
        var result = RunSearch("IsInstalled=0 and IsHidden=0 and Type='Driver'", context.Token);

        var offers = new List<WindowsDriverOffer>();
        int count = result.Updates.Count;
        for (var i = 0; i < count; i++)
        {
            try
            {
                object com = result.Updates.Item(i);
                // Describe ya lee lo común; aquí solo lo que hace falta para saber a qué pieza va.
                var info = Describe(com, out var driver);
                if (driver is null) continue;
                dynamic update = com;
                offers.Add(new WindowsDriverOffer(
                    info,
                    (string?)update.DriverHardwareID ?? "",
                    driver.Model,
                    (string?)update.DriverClass ?? "",
                    driver.Manufacturer,
                    AnyVersion().Matches(driver.Title) is { Count: > 0 } versions ? versions[^1].Value : "",
                    driver.Date,
                    driver.IsOptional,
                    driver.SizeText));
            }
            catch (Exception ex)
            {
                Log.Warning($"Windows Update: no se ha podido leer un driver: {ex.Message}");
            }
        }
        return offers;
    }

    /// <summary>
    /// Busca con BeginSearch en lugar de Search para poder pararla: al cancelar, o si pasa SearchLimit, se le pide a
    /// Windows Update que la abandone (RequestAbort, que responde en un par de segundos).
    /// </summary>
    private static dynamic RunSearch(string criteria, CancellationToken token)
    {
        dynamic result;
        dynamic? job = null;
        try
        {
            dynamic searcher = Session.CreateUpdateSearcher();
            searcher.Online = true;
            // BeginSearch no admite null como aviso de que ha terminado: se le da uno que no hace nada y se mira IsCompleted.
            job = searcher.BeginSearch(criteria, new SearchCompleted(), null);
            var waited = Stopwatch.StartNew();
            Stopwatch? aborting = null;
            while (!(bool)job.IsCompleted)
            {
                if (aborting is null && (token.IsCancellationRequested || waited.Elapsed > SearchLimit))
                {
                    job.RequestAbort();
                    aborting = Stopwatch.StartNew();
                }
                if (aborting?.Elapsed > TimeSpan.FromSeconds(30)) break; // Ni siquiera responde a abandonarla.
                Thread.Sleep(250);
            }
            if (aborting is not null)
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException($"Windows Update lleva más de {SearchLimit.TotalMinutes:0} minutos buscando sin terminar y se ha dejado de esperar. Reinicia el equipo y vuelve a buscar.");
            }
            result = searcher.EndSearch(job);
        }
        catch (COMException ex)
        {
            throw new InvalidOperationException($"Windows Update no ha podido buscar: {ErrorText(ex.HResult)}.", ex);
        }
        finally
        {
            try { job?.CleanUp(); } catch (COMException) { /* Ya no hacía falta. */ }
        }

        int code = result.ResultCode;
        if (code is not (Succeeded or SucceededWithErrors))
        {
            throw new InvalidOperationException($"Windows Update no ha podido buscar (resultado {code}).");
        }
        return result;
    }

    /// <summary>Lo que se lee de un driver al describirlo, para no volver a pedírselo a Windows Update en SearchDrivers.</summary>
    private sealed record DriverFields(string Title, string Model, string Manufacturer, DateTime? Date, bool IsOptional, string SizeText);

    private static WindowsUpdateInfo Describe(object com) => Describe(com, out _);

    private static WindowsUpdateInfo Describe(object com, out DriverFields? driver)
    {
        driver = null;
        dynamic update = com;
        string id = update.Identity.UpdateID;
        string title = update.Title;
        int type = update.Type; // 1 = software, 2 = driver
        bool browseOnly = update.BrowseOnly;
        int rebootBehavior = update.InstallationBehavior.RebootBehavior; // 0 = nunca reinicia

        var classifications = new List<string>();
        int categories = update.Categories.Count;
        for (var i = 0; i < categories; i++)
        {
            dynamic category = update.Categories.Item(i);
            if ((string)category.Type == "UpdateClassification") classifications.Add(((string)category.CategoryID).ToLowerInvariant());
        }

        var isDriver = type == 2 || classifications.Contains(Drivers);
        var kind = classifications.Contains(Upgrades) ? UpdateKind.Upgrade
            : browseOnly ? UpdateKind.Optional
            : isDriver ? UpdateKind.Driver
            : classifications.Contains(DefinitionUpdates) ? UpdateKind.Defender
            : UpdateKind.Quality;

        decimal size = update.MaxDownloadSize;
        bool downloaded = update.IsDownloaded;
        // MaxDownloadSize es el máximo: en las de Defender son las definiciones completas (más de 1 GB), aunque lo normal es
        // que se descargue solo la diferencia, de pocos MB. Para no asustar, en esas no se pone.
        var sizeText = downloaded ? isDriver ? "ya descargado" : "ya descargada" : kind == UpdateKind.Defender ? "" : FormatSize(size);

        if (isDriver)
        {
            // Los títulos de los drivers son poco claros («Dell Inc. - Monitor - 3/9/2018 12:00:00 AM - 1.0»):
            // se usa el modelo del dispositivo y el fabricante.
            string model = Clean(update.DriverModel);
            string manufacturer = Clean(update.DriverManufacturer);
            var version = DriverVersion().Match(title) is { Success: true } m ? $"versión {m.Groups[1].Value}" : "";
            DateTime? verDate = update.DriverVerDate is DateTime d && d.Year > 2000 ? d : null;
            var date = verDate is { } day ? $"del {day:dd/MM/yyyy}" : "";
            var detail = MachineInfo.JoinParts(manufacturer.Length > 0 ? $"Driver de {manufacturer}" : "Driver", version, date, sizeText);
            driver = new DriverFields(title, model, manufacturer, verDate, browseOnly, sizeText);
            return new WindowsUpdateInfo(id, kind, model.Length > 0 ? model : title, detail, rebootBehavior != 0, com, IsDriver: true);
        }

        var kbs = new List<string>();
        int kbCount = update.KBArticleIDs.Count;
        for (var i = 0; i < kbCount; i++) kbs.Add("KB" + (string)update.KBArticleIDs.Item(i));
        var reboot = rebootBehavior != 0 ? "pide reiniciar" : "";
        return new WindowsUpdateInfo(id, kind, title, MachineInfo.JoinParts(string.Join(", ", kbs), sizeText, reboot), rebootBehavior != 0, com);
    }

    // ---- Instalar ----

    /// <summary>
    /// Descarga e instala las actualizaciones una a una, para informar del progreso y poder parar entre una y otra
    /// (la que está en marcha no se puede interrumpir). Cada resultado se comunica en cuanto se conoce.
    /// </summary>
    public static void Install(IReadOnlyList<WindowsUpdateInfo> updates, TaskContext context, Action<UpdateInstallResult> reported)
    {
        WaitWhileWindowsIsInstalling(context);

        for (var i = 0; i < updates.Count; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            var update = updates[i];
            var step = $"{i + 1} de {updates.Count}";
            var start = i * 100.0 / updates.Count;
            var share = 100.0 / updates.Count;
            try
            {
                dynamic com = update.Com;
                if (!(bool)com.EulaAccepted) com.AcceptEula();
                dynamic collection = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!)!;
                collection.Add(com);

                if (!(bool)com.IsDownloaded)
                {
                    context.Report($"Descargando {step}: {update.Title}", start);
                    dynamic downloader = Session.CreateUpdateDownloader();
                    downloader.Updates = collection;
                    dynamic download = downloader.Download();
                    dynamic downloadResult = download.GetUpdateResult(0);
                    int downloadCode = downloadResult.ResultCode;
                    if (downloadCode is not (Succeeded or SucceededWithErrors))
                    {
                        Report(new UpdateInstallResult(update, false, false, $"No se ha podido descargar: {ErrorText(downloadResult.HResult)}"));
                        continue;
                    }
                }

                context.Report($"Instalando {step}: {update.Title}", start + share / 2);
                dynamic installer = Session.CreateUpdateInstaller();
                installer.Updates = collection;
                try
                {
                    installer.ForceQuiet = true;          // Sin ventanas propias de la actualización.
                    installer.AllowSourcePrompts = false; // Nunca pedir un disco de instalación.
                }
                catch (Exception)
                {
                    // Propiedades opcionales en Windows antiguos.
                }
                dynamic install = installer.Install();
                dynamic installResult = install.GetUpdateResult(0);
                int installCode = installResult.ResultCode;
                bool reboot = installResult.RebootRequired;
                Report(installCode is Succeeded or SucceededWithErrors
                    ? new UpdateInstallResult(update, true, reboot, reboot ? "Instalada: falta reiniciar" : "Instalada")
                    : new UpdateInstallResult(update, false, false, $"No se ha podido instalar: {ErrorText(installResult.HResult)}"));
            }
            catch (COMException ex)
            {
                Report(new UpdateInstallResult(update, false, false, $"No se ha podido instalar: {ErrorText(ex.HResult)}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Cualquier otro fallo (de la API COM usada con dynamic, por ejemplo) solo afecta a esta: se sigue con las demás.
                Report(new UpdateInstallResult(update, false, false, $"No se ha podido instalar: {ex.Message.TrimEnd('.')}"));
            }
        }
        context.Report("Terminado", 100);

        void Report(UpdateInstallResult result)
        {
            if (result.Succeeded) Log.Success($"{result.Update.Title}: {result.Message.ToLowerInvariant()}.");
            else Log.Warning($"{result.Update.Title}: {result.Message}.");
            reported(result);
        }
    }

    /// <summary>Si Windows está instalando algo por su cuenta, hay que esperar a que acabe (como mucho 15 minutos).</summary>
    private static void WaitWhileWindowsIsInstalling(TaskContext context)
    {
        dynamic installer = Session.CreateUpdateInstaller();
        if ((bool)installer.RebootRequiredBeforeInstallation)
        {
            throw new InvalidOperationException("Windows necesita reiniciar antes de instalar más actualizaciones. Reinicia el equipo y vuelve a buscar.");
        }

        var waited = TimeSpan.Zero;
        while ((bool)installer.IsBusy)
        {
            if (waited == TimeSpan.Zero) Log.Info("Windows está instalando otras actualizaciones por su cuenta: se espera a que termine.");
            if (waited > TimeSpan.FromMinutes(15)) throw new InvalidOperationException("Windows lleva más de 15 minutos instalando otras actualizaciones. Inténtalo más tarde.");
            context.Report("Esperando a que Windows termine otra instalación…");
            Task.Delay(TimeSpan.FromSeconds(5), context.Token).GetAwaiter().GetResult();
            waited += TimeSpan.FromSeconds(5);
        }
    }

    // ---- Utilidades ----

    /// <summary>Explicación de los errores más habituales de Windows Update.</summary>
    private static string ErrorText(int hresult) => unchecked((uint)hresult) switch
    {
        0x8024402C or 0x80072EFD or 0x80072EE2 or 0x80072EE7 or 0x8024401C or 0x80244022 => "no hay conexión con Windows Update (revisa internet)",
        0x80070422 => "el servicio de Windows Update está desactivado",
        0x80070005 => "faltan permisos (abre Overhaul como administrador)",
        0x8024000B => "se ha cancelado",
        0x80240016 => "Windows está instalando otras actualizaciones",
        0x8024A000 => "Windows Update está ocupado; inténtalo en unos minutos",
        0x80070070 or 0x80240030 => "no hay espacio suficiente en el disco",
        0x8024200D => "hay que volver a descargarla",
        0x80240017 => "no es para este equipo",
        var code => $"error 0x{code:X8}",
    };

    private static string FormatSize(decimal bytes) => bytes switch
    {
        <= 0 => "",
        < 1_000_000 => $"{Math.Max(1, Math.Round(bytes / 1000)).ToString("0", MachineInfo.Spanish)} KB",
        < 1_000_000_000 => $"{(bytes / 1_000_000).ToString("0", MachineInfo.Spanish)} MB",
        _ => $"{(bytes / 1_000_000_000).ToString("0.0", MachineInfo.Spanish)} GB",
    };

    /// <summary>Nombre de dispositivo limpio y con espacio antes del paréntesis: «Dell P2412H(Digital)» → «Dell P2412H (Digital)».</summary>
    private static string Clean(object? value) =>
        value is string text ? SpaceBeforeParenthesis().Replace(MachineInfo.CleanDeviceName(text), " (") : "";

    [GeneratedRegex(@"(?<=\S)\(")]
    private static partial Regex SpaceBeforeParenthesis();

    [GeneratedRegex(@"\((\d+(?:\.\d+){2,})\)")]
    private static partial Regex DriverVersion();

    // Una versión de driver suelta en el título («NVIDIA - Display - 32.0.15.8299»): se toma la última.
    [GeneratedRegex(@"\d+(?:\.\d+){2,}")]
    private static partial Regex AnyVersion();
}

/// <summary>El aviso de que una búsqueda de Windows Update ha terminado (ISearchCompletedCallback de wuapi.h).</summary>
[ComVisible(true), Guid("88AEE058-D4B0-4725-A2F1-814A67AE964C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ISearchCompletedCallback
{
    void Invoke([MarshalAs(UnmanagedType.IUnknown)] object searchJob, [MarshalAs(UnmanagedType.IUnknown)] object callbackArgs);
}

/// <summary>No hace nada: RunSearch mira IsCompleted, pero BeginSearch exige un aviso.</summary>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class SearchCompleted : ISearchCompletedCallback
{
    public void Invoke(object searchJob, object callbackArgs) { }
}
