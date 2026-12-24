using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Overhaul.Services.Maintenance;

/// <summary>Un programa de la lista de Programas al iniciar, con su interruptor.</summary>
public sealed class StartupItem : INotifyPropertyChanged
{
    private bool _enabled;

    internal StartupItem(StartupEntry entry, StartupInfo? info, ImageSource? icon, bool canChange)
    {
        Entry = entry;
        Info = info;
        Icon = icon;
        CanChange = canChange;
        _enabled = entry.Enabled;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public StartupEntry Entry { get; private set; }
    public StartupInfo? Info { get; }
    public ImageSource? Icon { get; }
    public bool HasIcon => Icon is not null;
    public bool HasNoIcon => Icon is null;

    public string Name => Info?.Name ?? Entry.Name;
    public string Description => Info?.Description ?? "";
    public bool HasDescription => Description.Length > 0;
    public StartupAdvice Advice => Info?.Advice ?? StartupAdvice.None;
    public bool CanDisableAdvice => Advice == StartupAdvice.CanDisable && Entry.Exists;
    public bool KeepAdvice => Advice == StartupAdvice.Keep && Entry.Exists;

    /// <summary>Si se puede tocar: las de todos los usuarios piden administrador, y las de una directiva no se pueden cambiar.</summary>
    public bool CanChange { get; }

    /// <summary>Su programa ya no existe (la orden da una ruta completa que no está): se puede quitar.</summary>
    public bool IsBroken => Entry.Missing;
    public bool ShowSwitch => !IsBroken;

    /// <summary>Se puede quitar si está rota y se puede tocar (las de todos los usuarios piden administrador).</summary>
    public bool CanRemove => IsBroken && CanChange;

    public string RemoveName => $"Quitar la entrada de {Name}";

    /// <summary>Quién lo hace, la firma y dónde está apuntado.</summary>
    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (Entry.Publisher.Length > 0) parts.Add(Entry.Publisher);
            if (Entry.Signer is { Length: > 0 } signer && !signer.Equals(Entry.Publisher, StringComparison.OrdinalIgnoreCase)) parts.Add($"firmado por {signer}");
            else if (Entry.Signer is { Length: > 0 }) parts.Add("firmado");
            else if (Entry.Signer is not null) parts.Add("sin firma válida");
            if (Entry.Source != StartupSource.Package && !Entry.Exists && !Entry.Missing) parts.Add("no se sabe qué programa abre");
            parts.Add(Entry.Source switch
            {
                StartupSource.Package => "app de la Microsoft Store",
                StartupSource.Folder => Entry.AllUsers ? "carpeta Inicio de todos los usuarios" : "tu carpeta Inicio",
                _ => Entry.AllUsers ? "para todos los usuarios" : "solo para tu usuario",
            });
            if (Entry.ChangeBlocked) parts.Add("lo controla una directiva del equipo");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>La orden que se ejecuta (en la descripción emergente).</summary>
    public string Tooltip => Entry.Command;

    public string BrokenText => $"El programa ya no existe ({Entry.File ?? Entry.Command}): esta entrada no abre nada y se puede quitar." +
                                (CanChange ? "" : " Como es para todos los usuarios, para quitarla hay que abrir Overhaul con permisos de administrador.");

    /// <summary>Para el Narrador, junto al interruptor: la recomendación, para qué sirve y quién lo hace.</summary>
    public string SpokenHelp => string.Join(". ", new[]
    {
        CanDisableAdvice ? "Se puede desactivar" : KeepAdvice ? "Mejor dejarlo" : "",
        Description.TrimEnd('.'),
        Details,
    }.Where(part => part.Length > 0));

    /// <summary>
    /// El interruptor. El cambio se aplica al momento, pero fuera de la actualización del enlace: así se puede preguntar
    /// antes de desactivar algo que conviene dejar y, si no se aplica, el interruptor vuelve a su sitio.
    /// </summary>
    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            if (value == _enabled) return;
            Application.Current?.Dispatcher.BeginInvoke(() => StartupState.Current.Change(this, value));
        }
    }

    internal void Applied(bool enabled)
    {
        _enabled = enabled;
        Entry = Entry with { Enabled = enabled };
        Notify(nameof(IsEnabled));
    }

    /// <summary>El interruptor vuelve a como estaba.</summary>
    internal void Revert() => Notify(nameof(IsEnabled));

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Estado de Mantenimiento › Programas al iniciar: lo que se abre al encender el ordenador (lo mismo que el Administrador
/// de tareas), con un interruptor para cada uno que se aplica al momento y se puede volver a activar cuando quieras. Las
/// entradas cuyo programa ya no existe se pueden quitar.
/// </summary>
public sealed class StartupState : INotifyPropertyChanged
{
    public static StartupState Current { get; } = new();

    private bool _scanning;

    private StartupState() { }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>La vista pregunta antes de desactivar algo marcado como «mejor dejarlo»; si dice que no, no se cambia.</summary>
    public Func<StartupItem, bool>? ConfirmDisable { get; set; }

    public IReadOnlyList<StartupItem> Items { get; private set; } = [];
    public bool IsLoaded { get; private set; }
    public bool IsScanning => _scanning;
    public bool HasItems => Items.Count > 0;
    public bool CanScan => !_scanning;

    /// <summary>Sin leer todavía: arriba sale «Ver programas» (en acento); después, «Buscar otra vez».</summary>
    public bool NeedsLoad => !IsLoaded;

    /// <summary>«Pulsa «Ver programas»…», al final del texto, mientras no se ha leído la lista (ni se está leyendo).</summary>
    public bool ShowHint => !IsLoaded && !_scanning;

    public bool IsAdministrator { get; } = Elevation.IsAdministrator();
    public bool IsNotAdministrator => !IsAdministrator;

    public string SummaryText
    {
        get
        {
            // Sin leer no dice nada: debajo sale «Mirando qué programas se abren al iniciar…» o, sin leer, «Pulsa «Ver programas»…».
            if (!IsLoaded) return "";
            if (Items.Count == 0) return "No se abre ningún programa al iniciar sesión.";
            var on = Items.Count(i => i.IsEnabled && !i.IsBroken);
            var off = Items.Count - on;
            var text = (on switch { 0 => "No se abre ningún programa", 1 => "Se abre 1 programa", _ => $"Se abren {on} programas" }) +
                       " al iniciar sesión" +
                       (off > 0 ? $" ({off} {(off == 1 ? "desactivado o roto" : "desactivados o rotos")})." : ".");
            var optional = Items.Count(i => i.IsEnabled && i.CanDisableAdvice);
            if (optional > 0) text += $" {(optional == 1 ? "Uno se puede desactivar" : $"{optional} se pueden desactivar")} sin problema.";
            return text;
        }
    }

    public bool HasSummaryText => SummaryText.Length > 0;

    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

    /// <summary>Lee la lista (la primera vez, o siempre con force).</summary>
    public async Task ScanAsync(bool force = false)
    {
        if (_scanning || (IsLoaded && !force)) return;
        _scanning = true;
        Refresh();
        try
        {
            // Los iconos también se sacan aquí, fuera del hilo de la interfaz: con un programa en una unidad de red o en un
            // USB desconectado, Windows puede tardar en darlos.
            var entries = await Task.Run(() => StartupPrograms.Read().Select(e => (Entry: e, Info: StartupCatalog.Find(e), Icon: IconOf(e))).ToList());
            Items = entries
                .Select(e => new StartupItem(e.Entry, e.Info, e.Icon, CanChangeEntry(e.Entry)))
                .OrderBy(i => i.IsBroken)
                .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            foreach (var item in Items) item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StartupItem.IsEnabled)) Notify(nameof(SummaryText)); };
            if (!IsLoaded)
            {
                Log.Info($"Programas al iniciar: {Items.Count(i => i.IsEnabled && !i.IsBroken)} activados de {Items.Count}" +
                         (Items.Any(i => i.IsBroken) ? $", {Items.Count(i => i.IsBroken)} rotos." : "."));
            }
            IsLoaded = true;
        }
        catch (Exception ex)
        {
            Log.Error("No se han podido leer los programas al iniciar", ex);
            SetResult($"No se han podido leer los programas al iniciar: {ex.Message.TrimEnd('.')}.", false);
        }
        finally
        {
            _scanning = false;
            Refresh();
        }
    }

    /// <summary>Aplica el interruptor de un programa (lo llama el propio interruptor).</summary>
    internal void Change(StartupItem item, bool enabled)
    {
        if (enabled == item.IsEnabled) return;
        if (!item.CanChange)
        {
            item.Revert();
            SetResult(item.Entry.ChangeBlocked
                ? $"«{item.Name}» lo controla una directiva del equipo: no se puede cambiar desde aquí."
                : $"«{item.Name}» es para todos los usuarios: para cambiarlo hay que abrir Overhaul con permisos de administrador.", false);
            return;
        }
        if (!enabled && item.KeepAdvice && ConfirmDisable?.Invoke(item) == false)
        {
            item.Revert();
            return;
        }

        try
        {
            StartupPrograms.SetEnabled(item.Entry, enabled);
            item.Applied(enabled);
            Log.Info($"Programas al iniciar: «{item.Name}» {(enabled ? "activado" : "desactivado")} ({item.Entry.Location}\\{item.Entry.EntryName}).");
            SetResult(enabled
                ? $"«{item.Name}» se abrirá al iniciar sesión."
                : $"«{item.Name}» ya no se abrirá al iniciar sesión. Si ahora está abierto, sigue abierto hasta que lo cierres o reinicies.", true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
        {
            item.Revert();
            Log.Warning($"No se ha podido {(enabled ? "activar" : "desactivar")} «{item.Name}» al iniciar: {ex.Message}");
            SetResult($"No se ha podido {(enabled ? "activar" : "desactivar")} «{item.Name}»: {ErrorText(ex)}.", false);
        }
    }

    /// <summary>El error para el usuario: los de .NET vienen en inglés, los nuestros (InvalidOperationException), en español.</summary>
    private static string ErrorText(Exception ex) => ex switch
    {
        UnauthorizedAccessException or System.Security.SecurityException => "Windows no ha dado permiso para cambiarlo (acceso denegado)",
        InvalidOperationException => ex.Message.TrimEnd('.'),
        _ => "Windows no ha dejado tocar el archivo o la clave del registro (los detalles están en el registro de Overhaul)",
    };

    /// <summary>Quita una entrada rota (su programa ya no existe) y vuelve a leer la lista.</summary>
    public async Task RemoveAsync(StartupItem item)
    {
        if (!item.CanRemove) return;
        var entry = item.Entry;
        try
        {
            await Task.Run(() => StartupPrograms.Remove(entry));
            // Todo lo que tenía, para poder volver a crearla a mano.
            Log.Info(entry.Source == StartupSource.Folder
                ? $"Programas al iniciar: quitada la entrada rota «{item.Name}»: el acceso directo {Path.Combine(entry.Location, entry.EntryName)} " +
                  $"(abría {entry.Command}) está en la papelera."
                : $"Programas al iniciar: quitada la entrada rota «{item.Name}»: el valor «{entry.EntryName}» de {entry.Location}, que era {entry.Command}");
            SetResult(entry.Source == StartupSource.Folder
                ? $"Quitada la entrada de «{item.Name}», que ya no abría nada. Su acceso directo está en la papelera."
                : $"Quitada la entrada de «{item.Name}», que ya no abría nada. Lo que tenía está apuntado en el registro de Overhaul.", true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
        {
            Log.Warning($"No se ha podido quitar la entrada de «{item.Name}»: {ex.Message}");
            SetResult($"No se ha podido quitar la entrada de «{item.Name}»: {ErrorText(ex)}.", false);
        }
        await ScanAsync(force: true);
    }

    private bool CanChangeEntry(StartupEntry entry) => !entry.ChangeBlocked && (!entry.AllUsers || IsAdministrator);

    private void SetResult(string text, bool succeeded)
    {
        Result = text;
        Succeeded = succeeded;
        Notify(nameof(Result));
        Notify(nameof(HasResult));
        Notify(nameof(Succeeded));
    }

    private void Refresh()
    {
        foreach (var name in new[] { nameof(Items), nameof(IsLoaded), nameof(IsScanning), nameof(HasItems), nameof(SummaryText), nameof(HasSummaryText),
                     nameof(CanScan), nameof(NeedsLoad), nameof(ShowHint) })
        {
            Notify(name);
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ---- Iconos ----

    /// <summary>El icono del programa (o el logo de la app de la Store), congelado para poder crearlo fuera del hilo de la interfaz.</summary>
    private static ImageSource? IconOf(StartupEntry entry)
    {
        if (entry.File is not { } file || !File.Exists(file)) return null;
        try
        {
            if (entry.Source == StartupSource.Package)
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 64;
                image.UriSource = new Uri(file);
                image.EndInit();
                image.Freeze();
                return image;
            }

            var info = new FileInfoW();
            var result = SHGetFileInfo(file, 0, ref info, (uint)Marshal.SizeOf<FileInfoW>(), 0x100 /* SHGFI_ICON | SHGFI_LARGEICON */);
            if (result == IntPtr.Zero || info.Icon == IntPtr.Zero) return null;
            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                DestroyIcon(info.Icon);
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Sin icono para {file}: {ex.Message}");
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileInfoW
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref FileInfoW info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}
