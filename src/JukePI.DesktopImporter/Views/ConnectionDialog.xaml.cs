using System.Windows;
using JukePI.DesktopImporter.Helpers;
using JukePI.DesktopImporter.ViewModels;

namespace JukePI.DesktopImporter.Views;

public partial class ConnectionDialog : Window
{
    private readonly CloudConnectionViewModel _connection;

    public ConnectionDialog(CloudConnectionViewModel connection)
    {
        InitializeComponent();
        WindowDarkModeHelper.ApplyDarkTitleBar(this);
        _connection = connection;
        DataContext = connection;

        ServerUrlBox.Text = connection.ServerUrl;
        TokenBox.Password = connection.ImporterToken;
        DisconnectButton.Visibility = connection.IsConnected || !string.IsNullOrWhiteSpace(connection.ServerUrl)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
        ConnectButton.IsEnabled = false;
        ConnectButton.Content = _connection.L["Connection.ConnectingButton"];

        try
        {
            var ok = await _connection.SaveAndConnectAsync(ServerUrlBox.Text, TokenBox.Password);
            if (ok)
            {
                DialogResult = true;
                Close();
            }
            else
            {
                ErrorText.Text = string.IsNullOrWhiteSpace(_connection.ConnectionError)
                    ? _connection.L["Connection.ConnectFailedFallback"]
                    : _connection.ConnectionError;
                ErrorBanner.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            ConnectButton.IsEnabled = true;
            ConnectButton.Content = _connection.L["Connection.ConnectSaveButton"];
        }
    }

    private void OnDisconnectClick(object sender, RoutedEventArgs e)
    {
        _connection.Disconnect();
        DialogResult = false;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
