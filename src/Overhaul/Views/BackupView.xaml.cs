using System.Windows;
using System.Windows.Controls;
using Overhaul.Services.Backup;

namespace Overhaul.Views;

/// <summary>
/// La sección Backup: Imagen del sistema y Clonar disco. No lee nada al abrirla: los discos se leen al pulsar
/// «Ver los discos» (en las dos pestañas).
/// </summary>
public partial class BackupView : UserControl
{
    public BackupView()
    {
        InitializeComponent();
        TabRequest.Apply(this);
    }

    private async void ImageLoad_Click(object sender, RoutedEventArgs e) => await SystemImageState.Current.LoadAsync();

    private async void ImageCreate_Click(object sender, RoutedEventArgs e) => await SystemImageState.Current.CreateAsync();

    private void ImageOpenFolder_Click(object sender, RoutedEventArgs e) => SystemImageState.Current.OpenResultFolder();

    private async void CloneLoad_Click(object sender, RoutedEventArgs e) => await DiskCloneState.Current.LoadAsync();

    private async void Clone_Click(object sender, RoutedEventArgs e) => await DiskCloneState.Current.CloneAsync();
}
