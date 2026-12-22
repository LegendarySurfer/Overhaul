using System.Windows;
using System.Windows.Controls;
using Overhaul.Services.Iot;

namespace Overhaul.Views;

/// <summary>
/// Red e IoT › Raspberry Pi: grabar el sistema en una tarjeta microSD. No lee nada al abrirla: la lista oficial y las
/// tarjetas se leen al pulsar «Ver los sistemas». Las contraseñas van de los PasswordBox al estado, sin enlazarlas.
/// </summary>
public partial class RaspberryView : UserControl
{
    public RaspberryView()
    {
        InitializeComponent();
    }

    private static RaspberryState State => RaspberryState.Current;

    private async void Load_Click(object sender, RoutedEventArgs e) => await State.LoadAsync();

    private async void RefreshCards_Click(object sender, RoutedEventArgs e) => await State.RefreshCardsAsync();

    private async void Write_Click(object sender, RoutedEventArgs e)
    {
        await State.WriteAsync();
        // Las contraseñas no se quedan escritas: la próxima tarjeta las vuelve a pedir.
        if (State.HasResult)
        {
            UserPassword.Clear();
            WifiPassword.Clear();
        }
    }

    private void UserPassword_Changed(object sender, RoutedEventArgs e)
    {
        State.Password = UserPassword.Password;
        State.PasswordsChanged();
    }

    private void WifiPassword_Changed(object sender, RoutedEventArgs e)
    {
        State.WifiPassword = WifiPassword.Password;
        State.PasswordsChanged();
    }
}
