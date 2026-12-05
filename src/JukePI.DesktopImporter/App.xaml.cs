using System.Net.Http;
using System.Windows;
using JukePI.DesktopImporter.Core.Localization;
using JukePI.DesktopImporter.Core.Providers;
using JukePI.DesktopImporter.Core.Services;
using JukePI.DesktopImporter.ViewModels;
using JukePI.DesktopImporter.Views;
using JukePI.Shared.Localization;
using Microsoft.Extensions.DependencyInjection;

namespace JukePI.DesktopImporter;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _serviceProvider?.Dispose();
        base.OnExit(e);
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(_ => new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        });

        services.AddSingleton<IImporterPreferencesStore>(_ => new ImporterPreferencesStore());
        services.AddSingleton<ImporterTranslationSource>();
        services.AddSingleton<ILocalizer>(sp => sp.GetRequiredService<ImporterTranslationSource>());
        services.AddSingleton<ISecretStore>(_ => new SecretStore());
        services.AddSingleton<ICloudTransportClient, CloudTransportClient>();
        services.AddSingleton<IReplayGainService, ReplayGainService>();
        services.AddSingleton<CoverProcessor>();
        services.AddSingleton<MediaDownloader>();
        services.AddSingleton<AlbumPackager>(_ => new AlbumPackager());
        services.AddSingleton<ImportOrchestrator>();

        services.AddSingleton<YtMusicProvider>();
        services.AddSingleton<ArdAudiothekProvider>();
        services.AddSingleton<PodcastProvider>();
        services.AddSingleton<LibriVoxProvider>();
        services.AddSingleton<UniversalLinkProvider>();
        services.AddSingleton<MediaDiscoveryService>();

        services.AddSingleton<CloudConnectionViewModel>();
        services.AddSingleton<DiscoveryViewModel>();
        services.AddSingleton<AlbumDetailViewModel>();
        services.AddSingleton<QueueViewModel>();
        services.AddSingleton<MainViewModel>();

        services.AddSingleton<MainWindow>();
    }
}
