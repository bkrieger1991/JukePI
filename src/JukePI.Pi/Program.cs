using Avalonia;

namespace JukePI.Pi;

public static class Program
{
    public static bool ForceWindowed { get; private set; }
    public static bool EnableSimulator { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        ForceWindowed = args.Any(a => string.Equals(a, "--windowed", StringComparison.OrdinalIgnoreCase));

        var explicitSim = args.Any(a =>
            string.Equals(a, "--sim", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--mock-rfid", StringComparison.OrdinalIgnoreCase));
        var disableSim = args.Any(a => string.Equals(a, "--no-sim", StringComparison.OrdinalIgnoreCase));

        EnableSimulator = !disableSim && (explicitSim || OperatingSystem.IsWindows());

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions
            {
                RenderingMode = [X11RenderingMode.Egl, X11RenderingMode.Software]
            })
            .WithInterFont()
            .LogToTrace();
}
