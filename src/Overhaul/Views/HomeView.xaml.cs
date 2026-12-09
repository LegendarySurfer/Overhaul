using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Checks;

namespace Overhaul.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _ = ChecksState.Current.LoadAsync();
        try
        {
            var info = await MachineInfo.GetAsync();

            HeroCard.DataContext = info;
            DeviceIcon.Text = info.IsLaptop ? "" : ""; // portátil / sobremesa
            SpecGrid.DataContext = new HardwareTile[]
            {
                new("Windows", "", [info.Windows]),
                new("Procesador", "", [info.Processor]),
                new("Memoria", "", [info.Memory]),
                new("Gráfica", "", info.Graphics),
                new("Almacenamiento", "", info.Storage),
                new("Placa base", "", [info.Motherboard]),
            };

            LoadingPanel.Visibility = Visibility.Collapsed;
            HeroPanel.Visibility = Visibility.Visible;
            SpecGrid.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            LoadingText.Text = $"No se ha podido detectar la información del equipo: {ex.Message}";
            LoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        WindowPin.LetOthersInFront();
        Process.Start(new ProcessStartInfo(AppContext.BaseDirectory) { UseShellExecute = true });
    }

    private void OpenSheet_Click(object sender, RoutedEventArgs e) => TabRequest.Open(this, Sections.Equipment, nameof(EquipmentView.SheetTab));

    /// <summary>Una fila de la lista de comprobaciones: lleva a donde se hace esa comprobación.</summary>
    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CheckItem { Target: var target }) return;
        if (target.Open is { } open) open();
        else if (target.Section is { } section) TabRequest.Open(this, section, target.Tab);
    }
}
