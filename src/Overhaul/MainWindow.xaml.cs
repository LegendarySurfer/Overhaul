using System.Windows;
using System.Windows.Controls;

namespace Overhaul;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    public void Navigate(Section section) => NavList.SelectedItem = section;

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Nunca dejar el menú sin sección seleccionada (Ctrl+clic la deselecciona).
        if (NavList.SelectedItem is null && e.RemovedItems.Count > 0)
        {
            NavList.SelectedItem = e.RemovedItems[0];
            return;
        }
        PageScroller?.ScrollToTop();
    }
}
