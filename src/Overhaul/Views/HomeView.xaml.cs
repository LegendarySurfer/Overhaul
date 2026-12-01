using System.Windows;
using System.Windows.Controls;

namespace Overhaul.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Section section } && Window.GetWindow(this) is MainWindow window)
        {
            window.Navigate(section);
        }
    }
}
