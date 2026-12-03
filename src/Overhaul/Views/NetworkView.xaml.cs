using System.Windows;
using System.Windows.Controls;
using Overhaul.Services.Network;

namespace Overhaul.Views;

public partial class NetworkView : UserControl
{
    public NetworkView()
    {
        InitializeComponent();
        Loaded += (_, _) => NetworkState.Current.LoadNetworks();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await NetworkState.Current.ScanAsync();
}
