using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Health;
using Overhaul.Services.Sheet;

namespace Overhaul.Views;

public partial class EquipmentView : UserControl
{
    private MachineSheet? _sheet;

    public EquipmentView()
    {
        InitializeComponent();
        TabRequest.Apply(this);
    }

    private async void CheckHealth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await HealthState.Current.RunAsync();
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido hacer el chequeo del estado del equipo", ex);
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
        SheetContent.Visibility = Visibility.Collapsed;
        SheetLoading.Visibility = Visibility.Visible;
        SheetLoadingText.Text = "Leyendo el hardware y la licencia de Windows…";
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
            SheetContent.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido leer la ficha del equipo", ex);
            SheetLoadingText.Text = $"No se ha podido leer la ficha del equipo: {ex.Message}";
            SheetLoadingBar.Visibility = Visibility.Collapsed;
            LoadSheetButton.Content = "Reintentar";
            LoadSheetButton.Visibility = Visibility.Visible;
        }
        finally
        {
            RefreshButton.IsEnabled = SaveReportButton.IsEnabled = true;
        }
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

            ReportStatus.Text = $"Guardada en datos\\equipos\\{sheet.MachineId}\\{Path.GetFileName(path)}";
            ReportStatus.Visibility = Visibility.Visible;
            WindowPin.LetOthersInFront();
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido guardar la ficha del equipo", ex);
            ReportStatus.Text = $"No se ha podido guardar: {ex.Message}";
            ReportStatus.Visibility = Visibility.Visible;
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
