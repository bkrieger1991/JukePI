using System.Windows;
using JukePI.DesktopImporter.Helpers;
using JukePI.DesktopImporter.ViewModels;

namespace JukePI.DesktopImporter.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        WindowDarkModeHelper.ApplyDarkTitleBar(this);
        _viewModel = viewModel;
        DataContext = _viewModel;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
    }

    private void OnOpenConnectionDialogClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ConnectionDialog(_viewModel.Connection)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }
}
