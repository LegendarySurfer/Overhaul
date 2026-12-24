using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Checks;
using Overhaul.Services.Health;
using Overhaul.Services.Sheet;

namespace Overhaul.Views;

public partial class EquipmentView : UserControl
{
    private MachineSheet? _sheet;

    /// <summary>Al crearse la vista (ver OpenSheet), leer la ficha: se ha llegado con «Ver ficha completa».</summary>
    private static bool _readSheetOnOpen;

    public EquipmentView()
    {
        InitializeComponent();
        TabRequest.Apply(this);

        var readSheet = _readSheetOnOpen && SheetTab.IsChecked == true;
        _readSheetOnOpen = false;
        if (readSheet) Loaded += ReadSheetOnce;
    }

    /// <summary>
    /// «Ver ficha completa» de Inicio: va a Equipo › Ficha y licencia y la lee, como si se pulsara «Leer la ficha» (el
    /// usuario ya ha pulsado un botón que dice «Ver»). Al abrir la pestaña de cualquier otra forma no se lee nada.
    /// </summary>
    public static void OpenSheet(FrameworkElement from)
    {
        _readSheetOnOpen = true;
        TabRequest.Open(from, Sections.Equipment, nameof(SheetTab));
    }

    private async void ReadSheetOnce(object sender, RoutedEventArgs e)
    {
        Loaded -= ReadSheetOnce;
        if (_sheet is null) await LoadSheetAsync(reload: false);
    }

    private async void CheckHealth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await HealthState.Current.RunAsync();
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido hacer el chequeo del equipo", ex);
        }
    }

    /// <summary>Enseña arriba el chequeo pulsado en el historial y sube hasta él.</summary>
    private void HistoryItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not HistoryItemView item) return;
        HealthState.Current.Show(item.Report);
        HealthHeader.BringIntoView();
    }

    private void ShowLatest_Click(object sender, RoutedEventArgs e) => HealthState.Current.ShowLatest();

    /// <summary>Abre el Diagnóstico de memoria de Windows, que pregunta si reiniciar ahora o en el próximo arranque.</summary>
    private void MemoryTest_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo("mdsched.exe") { UseShellExecute = true })?.Dispose();
            Log.Info("Abierto el Diagnóstico de memoria de Windows.");
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido abrir el Diagnóstico de memoria de Windows", ex);
        }
    }

    // ---- Ficha y licencia ----

    /// <summary>Al abrir la pestaña no se lee nada: la ficha se lee al pulsar «Leer la ficha» (o el botón de volver a leer).</summary>
    private async void RefreshSheet_Click(object sender, RoutedEventArgs e) => await LoadSheetAsync(reload: _sheet is not null);

    private async Task LoadSheetAsync(bool reload)
    {
        ShowSheet(false);
        SheetStatus.Text = "Leyendo el hardware y la licencia de Windows…";
        SheetError.Text = "";
        SheetLoading.Visibility = Visibility.Visible;
        SheetLoadingText.Visibility = Visibility.Collapsed;
        SheetLoadingBar.Visibility = Visibility.Visible;
        LoadSheetButton.Visibility = Visibility.Collapsed;
        RefreshButton.IsEnabled = SaveReportButton.IsEnabled = false;

        try
        {
            var stopwatch = Stopwatch.StartNew();
            _sheet = await SheetCollector.GetAsync(reload);
            if (reload || stopwatch.ElapsedMilliseconds > 200) Log.Debug($"Ficha del equipo leída en {stopwatch.Elapsed.TotalSeconds:0.0} s.");

            LicenseCard.Content = _sheet.License;
            SectionList.ItemsSource = _sheet.Sections;
            SheetLoading.Visibility = Visibility.Collapsed;
            SheetStatus.Text = $"Leída {CheckItem.When(_sheet.ReadAt)}.";
            ShowSheet(true);
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido leer la ficha del equipo", ex);
            SheetStatus.Text = "No se ha podido leer.";
            SheetError.Text = $"No se ha podido leer la ficha del equipo: {ex.Message}";
            SheetLoading.Visibility = Visibility.Collapsed;
            LoadSheetButton.Content = "Reintentar";
            LoadSheetButton.Visibility = Visibility.Visible;
        }
        finally
        {
            RefreshButton.IsEnabled = SaveReportButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Enseña u oculta la ficha. Con la ficha a la vista, lo siguiente es guardar el informe: «Guardar informe» pasa a ser
    /// el botón de acento (antes lo es «Leer la ficha»). El botón de volver a leer sale con la ficha (enlazado en el XAML).
    /// </summary>
    private void ShowSheet(bool shown)
    {
        SheetContent.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (shown) SaveReportButton.Style = (Style)FindResource("AccentButtonStyle");
        else SaveReportButton.ClearValue(StyleProperty);
    }

    /// <summary>Guarda la ficha (con el último chequeo) como página web en el USB y la abre en el navegador.</summary>
    private async void SaveReport_Click(object sender, RoutedEventArgs e)
    {
        SaveReportButton.IsEnabled = false;
        try
        {
            var sheet = _sheet ?? await SheetCollector.GetAsync();
            var health = HealthState.Current.Latest;
            var path = await Task.Run(() => SheetReport.Save(sheet, health));
            Log.Success($"Ficha del equipo guardada en {path}.");

            ReportStatus.Tone = NoteTone.Success;
            ReportStatus.Text = $"Guardada en datos\\equipos\\{sheet.MachineId}\\{Path.GetFileName(path)}";
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido guardar la ficha del equipo", ex);
            ReportStatus.Tone = NoteTone.Error;
            ReportStatus.Text = $"No se ha podido guardar el informe ({ex.Message}). Mira que el USB tenga sitio y no esté " +
                                "protegido contra escritura, y vuelve a pulsar «Guardar informe».";
        }
        finally
        {
            SaveReportButton.IsEnabled = true;
        }
    }

    private async void OpenReports_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var machineId = (await MachineInfo.GetMachineIdAsync()).Id;
            var folder = AppPaths.Ensure(SheetReport.Folder(machineId));
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir la carpeta del equipo: {ex.Message}");
        }
    }
}
