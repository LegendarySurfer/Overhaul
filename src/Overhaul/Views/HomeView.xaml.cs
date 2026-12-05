using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Health;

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

    private async void CheckHealth_Click(object sender, RoutedEventArgs e) => await HealthState.Current.RunAsync();

    private void OpenEquipment_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.Navigate(Sections.Equipment);
    }

    private void OpenSheet_Click(object sender, RoutedEventArgs e)
    {
        EquipmentView.OpenSheetNext = true;
        OpenEquipment_Click(sender, e);
    }
}
