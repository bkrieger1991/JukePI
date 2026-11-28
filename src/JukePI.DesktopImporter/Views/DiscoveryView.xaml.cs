using System.Windows.Controls;
using System.Windows.Input;
using JukePI.DesktopImporter.ViewModels;

namespace JukePI.DesktopImporter.Views;

public partial class DiscoveryView : UserControl
{
    public DiscoveryView()
    {
        InitializeComponent();
    }

    private void OnMusicSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is DiscoveryViewModel vm && vm.SearchMusicCommand.CanExecute(null))
        {
            vm.SearchMusicCommand.Execute(null);
        }
    }

    private void OnAudioSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is DiscoveryViewModel vm && vm.SearchAudiobooksCommand.CanExecute(null))
        {
            vm.SearchAudiobooksCommand.Execute(null);
        }
    }

    private void OnLinkKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is DiscoveryViewModel vm && vm.LoadDirectLinkCommand.CanExecute(null))
        {
            vm.LoadDirectLinkCommand.Execute(null);
        }
    }
}
