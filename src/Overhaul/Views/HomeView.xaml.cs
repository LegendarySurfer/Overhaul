using System.Windows;
using System.Windows.Controls;
using Overhaul.Services;
using Overhaul.Services.Checks;

namespace Overhaul.Views;

public partial class HomeView : UserControl
{
    /// <summary>Por debajo de este ancho de la cabecera, los botones pasan debajo del nombre.</summary>
    private const double NarrowHero = 760;

    /// <summary>Por debajo de este ancho, las fichas de hardware van a dos columnas (a tres, los nombres salen partidos).</summary>
    private const double NarrowSpecs = 760;

    private int _specColumns = 3;

    public HomeView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        // Al salir, los avisos de las comprobaciones ya se han visto: al volver se borran (los nuevos, no).
        Unloaded += (_, _) => CheckRunner.Current.LeftHome();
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

    /// <summary>
    /// Las seis fichas de hardware, a tres columnas (dos filas) o, con poco ancho, a dos columnas (tres filas). En la
    /// rejilla, las columnas y filas impares son los huecos de 12 px; la tercera columna y el hueco antes de la tercera
    /// fila solo se usan en uno de los dos casos.
    /// </summary>
    private void SpecGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var columns = e.NewSize.Width < NarrowSpecs ? 2 : 3;
        if (columns == _specColumns) return;
        _specColumns = columns;
        for (var i = 0; i < SpecGrid.Children.Count; i++)
        {
            Grid.SetRow(SpecGrid.Children[i], i / columns * 2);
            Grid.SetColumn(SpecGrid.Children[i], i % columns * 2);
        }
        SpecGrid.ColumnDefinitions[3].Width = new GridLength(columns == 3 ? 12 : 0);
        SpecGrid.ColumnDefinitions[4].Width = columns == 3 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        SpecGrid.RowDefinitions[3].Height = new GridLength(columns == 2 ? 12 : 0);
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) => Explorer.OpenFolder(AppPaths.Data);

    /// <summary>«Ver ficha completa»: va a Equipo › Ficha y licencia y la lee (ahí, sin pulsar nada, no se lee).</summary>
    private void OpenSheet_Click(object sender, RoutedEventArgs e) => EquipmentView.OpenSheet(this);

    /// <summary>«Comprobar» de una fila: la pone en cola (empieza enseguida si no choca con otra).</summary>
    private void RunCheck_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CheckItem item) CheckRunner.Current.Enqueue(item.Key);
    }

    /// <summary>«Buscar e instalar» de la fila de la Store (pregunta antes).</summary>
    private void StoreInstall_Click(object sender, RoutedEventArgs e) => CheckRunner.Current.Enqueue(CheckRunner.StoreInstall);

    /// <summary>«Hacer el chequeo» del grupo del estado del equipo.</summary>
    private void RunGroup_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CheckGroup group) CheckRunner.Current.Enqueue(group.Key);
    }

    private void RunAll_Click(object sender, RoutedEventArgs e) => ChecksState.Current.RunAll();

    /// <summary>Una fila de la lista de comprobaciones: lleva a donde se hace esa comprobación.</summary>
    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CheckItem { Target: var target }) return;
        if (target.Open is { } open) open();
        else if (target.Section is { } section) TabRequest.Open(this, section, target.Tab);
    }
}
