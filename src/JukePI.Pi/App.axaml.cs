using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using JukePI.Pi.UI.ViewModels;
using JukePI.Pi.UI.Views;

namespace JukePI.Pi;

public sealed class App : Application
{
    private JukePiRuntime? _runtime;
    private MainViewModel? _viewModel;
    private RfidSimulatorViewModel? _simulatorViewModel;
    private RfidSimulatorWindow? _simulatorWindow;
    private int _shutdownCompleted;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _runtime = CreateRuntime();
            _viewModel = new MainViewModel(
                _runtime.StateMachine,
                _runtime.CloudClient,
                _runtime.RfidService,
                _runtime.SyncManager);

            if (Program.EnableSimulator)
            {
                _simulatorViewModel = new RfidSimulatorViewModel(
                    _runtime.LibraryScanner,
                    _runtime.StateMachine,
                    _runtime.RfidService,
                    _runtime.SimulatedReader,
                    _runtime.PlaybackBackend);
            }

            var mainWindow = new MainWindow(
                Program.ForceWindowed,
                _simulatorViewModel,
                OpenOrFocusSimulator)
            {
                DataContext = _viewModel
            };

            desktop.MainWindow = mainWindow;

            if (Program.EnableSimulator)
            {
                mainWindow.Opened += (_, _) => OpenOrFocusSimulator(mainWindow);
                mainWindow.Closed += (_, _) => _simulatorWindow?.Close();
            }

            desktop.ShutdownRequested += (_, _) => ShutdownRuntime();
            desktop.Exit += (_, _) => ShutdownRuntime();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                ShutdownRuntime();
                desktop.Shutdown();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownRuntime();

            _runtime.StartAll();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OpenOrFocusSimulator(MainWindow mainWindow)
    {
        if (_runtime is null)
            return;

        if (_simulatorWindow is { IsVisible: true })
        {
            _simulatorWindow.Activate();
            return;
        }

        _simulatorViewModel = new RfidSimulatorViewModel(
            _runtime.LibraryScanner,
            _runtime.StateMachine,
            _runtime.RfidService,
            _runtime.SimulatedReader,
            _runtime.PlaybackBackend);

        _simulatorWindow = new RfidSimulatorWindow
        {
            DataContext = _simulatorViewModel,
            Position = new PixelPoint(mainWindow.Position.X + 820, Math.Max(40, mainWindow.Position.Y))
        };
        _simulatorWindow.Closed += (_, _) =>
        {
            _simulatorWindow = null;
            _simulatorViewModel?.Dispose();
            _simulatorViewModel = null;
        };
        _simulatorWindow.Show();
    }

    private JukePiRuntime CreateRuntime()
    {
        var configManager = new ConfigManager();
        var cfg = configManager.GetConfig();

        var libraryScanner = new LibraryScanner();
        libraryScanner.Scan();

        var preferredBackend = (Environment.GetEnvironmentVariable("JUKEPI_PLAYBACK_BACKEND") ?? string.Empty).Trim();
        var useWindowsBackend = OperatingSystem.IsWindows() &&
                                !string.Equals(preferredBackend, "mpv", StringComparison.OrdinalIgnoreCase);

        IPlaybackBackend playbackBackend = useWindowsBackend
            ? new WindowsPlaybackBackend(
                startupVolume: cfg.Volume.StartupVolume,
                maxHardwareLimit: cfg.Volume.MaxHardwareLimit,
                normalizationConfig: cfg.AudioNormalization)
            : new MpvPlaybackBackend(
                startupVolume: cfg.Volume.StartupVolume,
                maxHardwareLimit: cfg.Volume.MaxHardwareLimit,
                normalizationConfig: cfg.AudioNormalization);

        var displayManager = new DisplayManager(configManager);
        var translations = new UI.PiTranslationSource(configManager);
        var alarmManager = new AlarmManager();
        var announcementManager = new AnnouncementManager(localizer: translations);
        var statisticsManager = new StatisticsManager();
        var spotifyProcessManager = new SpotifyProcessManager();
        var spotifyDaemonClient = new GoLibrespotClient();
        var spotifyBackend = new SpotifyPlaybackBackend(
            spotifyProcessManager,
            spotifyDaemonClient,
            startupVolume: cfg.Volume.StartupVolume,
            maxHardwareLimit: cfg.Volume.MaxHardwareLimit,
            normalizationConfig: cfg.AudioNormalization);

        var stateMachine = new StateMachine(
            configManager,
            libraryScanner,
            playbackBackend,
            displayManager,
            statisticsManager,
            alarmManager,
            announcementManager,
            spotifyBackend: spotifyBackend,
            translations: translations);

        var credentialsStore = new CredentialsStore();
        var commandHandler = new CommandHandler(
            configManager,
            libraryScanner,
            stateMachine,
            alarmManager,
            announcementManager,
            credentialsStore);

        var syncManager = new SyncManager(
            configManager,
            credentialsStore,
            commandHandler);

        var cloudClient = new CloudClient(
            configManager,
            credentialsStore,
            stateMachine,
            alarmManager,
            commandHandler,
            syncManager);

        commandHandler.SyncWakeupCallback = syncManager.TriggerSync;
        commandHandler.EventSender = (action, payload) => cloudClient.SendEvent(action, payload);
        syncManager.EventSender = (action, payload) => cloudClient.SendEvent(action, payload);

        var mockFile = Environment.GetEnvironmentVariable("JUKEPI_RFID_MOCK_FILE");
        var useSimulatedReader = Program.EnableSimulator || !string.IsNullOrWhiteSpace(mockFile);
        var simulatedReader = useSimulatedReader ? new SimulatedRfidReader(mockFile) : null;

        var rfidService = new RfidService(
            onTagPlaced: tagId => stateMachine.OnTagPlaced(tagId),
            onTagRemoved: _ => stateMachine.OnTagRemoved(),
            reader: simulatedReader,
            readerFactory: simulatedReader is null
                ? () => RfidReaderFactory.CreateReader(configManager.GetConfig().Rfid, Program.EnableSimulator, mockFile)
                : null,
            nonRemovalTimeoutSeconds: cfg.Rfid.RemovalTimeoutSeconds);

        return new JukePiRuntime(
            configManager,
            libraryScanner,
            playbackBackend,
            spotifyBackend,
            displayManager,
            stateMachine,
            syncManager,
            cloudClient,
            rfidService,
            simulatedReader);
    }

    private void ShutdownRuntime()
    {
        if (Interlocked.Exchange(ref _shutdownCompleted, 1) != 0)
            return;

        try { _simulatorViewModel?.Dispose(); } catch { }
        try { _viewModel?.Dispose(); } catch { }
        try { _runtime?.StopAll(); } catch { }
    }

    private sealed class JukePiRuntime
    {
        public ConfigManager ConfigManager { get; }
        public LibraryScanner LibraryScanner { get; }
        public IPlaybackBackend PlaybackBackend { get; }
        public SpotifyPlaybackBackend SpotifyBackend { get; }
        public DisplayManager DisplayManager { get; }
        public StateMachine StateMachine { get; }
        public SyncManager SyncManager { get; }
        public CloudClient CloudClient { get; }
        public RfidService RfidService { get; }
        public SimulatedRfidReader? SimulatedReader { get; }

        public JukePiRuntime(
            ConfigManager configManager,
            LibraryScanner libraryScanner,
            IPlaybackBackend playbackBackend,
            SpotifyPlaybackBackend spotifyBackend,
            DisplayManager displayManager,
            StateMachine stateMachine,
            SyncManager syncManager,
            CloudClient cloudClient,
            RfidService rfidService,
            SimulatedRfidReader? simulatedReader)
        {
            ConfigManager = configManager;
            LibraryScanner = libraryScanner;
            PlaybackBackend = playbackBackend;
            SpotifyBackend = spotifyBackend;
            DisplayManager = displayManager;
            StateMachine = stateMachine;
            SyncManager = syncManager;
            CloudClient = cloudClient;
            RfidService = rfidService;
            SimulatedReader = simulatedReader;
        }

        public void StartAll()
        {
            PlaybackBackend.Start();
            SpotifyBackend.Start();
            CloudClient.Start();
            RfidService.Start();
        }

        public void StopAll()
        {
            // Strict reverse dependency shutdown order
            RfidService.Stop();
            CloudClient.Stop();
            StateMachine.Shutdown();
            StateMachine.Translations.Dispose();
            SpotifyBackend.Dispose();
            PlaybackBackend.StopBackend();
            DisplayManager.Dispose();
        }
    }
}
