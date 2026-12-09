using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Checks;

namespace Overhaul.Views;

public partial class HomeView : UserControl
{
    /// <summary>Por debajo de este ancho de la cabecera, los botones pasan debajo del nombre.</summary>
    private const double NarrowHero = 760;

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

    /// <summary>
    /// Con poco ancho (la ventana al mínimo), los botones de la cabecera pasan debajo del nombre: si no, se comen el
    /// espacio del nombre y de los chips, que salen partidos o cortados.
    /// </summary>
    private void HeroCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < NarrowHero;
        if (Grid.GetRow(HeroButtons) == (narrow ? 1 : 0)) return;
        Grid.SetRow(HeroButtons, narrow ? 1 : 0);
        Grid.SetColumn(HeroButtons, narrow ? 1 : 2);
        HeroButtons.Margin = narrow ? new Thickness(20, 16, 0, -8) : new Thickness(0);
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) => Explorer.OpenFolder(AppPaths.Data);

    private void OpenSheet_Click(object sender, RoutedEventArgs e) => TabRequest.Open(this, Sections.Equipment, nameof(EquipmentView.SheetTab));

    /// <summary>Una fila de la lista de comprobaciones: lleva a donde se hace esa comprobación.</summary>
    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CheckItem { Target: var target }) return;
        if (target.Open is { } open) open();
        else if (target.Section is { } section) TabRequest.Open(this, section, target.Tab);
    }
}
