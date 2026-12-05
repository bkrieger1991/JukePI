using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace JukePI.Pi.Core;

public interface IDisplayManager
{
    bool IsSleeping { get; }
    bool NotifyActivity(double? now = null);
    bool Wake(double? now = null);
    bool Sleep(double? now = null);
    bool Update(bool isActivePlayback = false, double? now = null);
}

public readonly record struct CmdlineVideoMode(
    string Output,
    int Width,
    int Height,
    string? RefreshHz,
    bool UseCvt)
{
    public string ToWlrRandrModeSpec() =>
        string.IsNullOrEmpty(RefreshHz)
            ? $"{Width}x{Height}"
            : $"{Width}x{Height}@{RefreshHz}Hz";
}

/// <summary>
/// Tracks user/playback activity and controls display backlight power on Linux kiosk hosts.
/// </summary>
public sealed partial class DisplayManager : IDisplayManager, IDisposable
{
    private const string TouchWakeDevice = "/dev/input/mice";
    private const string KernelCmdlinePath = "/proc/cmdline";

    private static readonly string[][] PowerOnCommands =
    [
        ["wlopm", "--on", "*"],
        ["wlr-randr", "--output", "HDMI-A-1", "--on"],
        ["xset", "dpms", "force", "on"],
        ["vcgencmd", "display_power", "1"]
    ];

    private static readonly string[][] PowerOffCommands =
    [
        ["wlopm", "--off", "*"],
        ["wlr-randr", "--output", "HDMI-A-1", "--off"],
        ["xset", "dpms", "force", "off"],
        ["vcgencmd", "display_power", "0"]
    ];

    private readonly ConfigManager _configManager;
    private readonly Func<bool, bool>? _powerController;
    private readonly object _lock = new();
    private double _lastActivityTime;
    private FileStream? _touchWakeStream;
    private bool _cmdlineVideoModeLoaded;
    private CmdlineVideoMode? _cmdlineVideoMode;

    [GeneratedRegex(
        @"^video=(?<output>[A-Za-z0-9_-]+):(?<w>\d+)x(?<h>\d+)(?<cvt>M)?R?(?:@(?<hz>\d+(?:\.\d+)?))?",
        RegexOptions.Compiled)]
    private static partial Regex CmdlineVideoModeRegex();

    public bool IsSleeping { get; private set; }

    public DisplayManager(
        ConfigManager configManager,
        double? now = null,
        Func<bool, bool>? powerController = null)
    {
        _configManager = configManager;
        _lastActivityTime = now ?? NowUnixSeconds();
        _powerController = powerController;
    }

    public bool NotifyActivity(double? now = null)
    {
        var current = now ?? NowUnixSeconds();
        lock (_lock)
        {
            _lastActivityTime = current;
            return IsSleeping && Wake(current);
        }
    }

    public bool Wake(double? now = null)
    {
        var current = now ?? NowUnixSeconds();
        lock (_lock)
        {
            _lastActivityTime = current;
            if (!IsSleeping) return false;
            IsSleeping = false;
            CloseTouchWakeStream();
            ApplyBacklightPower(true);
            return true;
        }
    }

    public bool Sleep(double? now = null)
    {
        _ = now;
        lock (_lock)
        {
            if (IsSleeping) return false;
            IsSleeping = true;
            ApplyBacklightPower(false);
            OpenTouchWakeStream();
            return true;
        }
    }

    public double GetIdleSeconds(double? now = null)
    {
        var current = now ?? NowUnixSeconds();
        lock (_lock)
            return Math.Max(0.0, current - _lastActivityTime);
    }

    public bool Update(bool isActivePlayback = false, double? now = null)
    {
        var current = now ?? NowUnixSeconds();
        var displayCfg = _configManager.GetConfig().Display;

        lock (_lock)
        {
            if (!displayCfg.SleepModeEnabled)
            {
                if (IsSleeping) Wake(current);
                return IsSleeping;
            }

            if (isActivePlayback)
            {
                _lastActivityTime = current;
                if (IsSleeping) Wake(current);
                return IsSleeping;
            }

            if (IsSleeping)
            {
                if (PollTouchWake())
                    Wake(current);
                return IsSleeping;
            }

            if ((current - _lastActivityTime) >= displayCfg.IdleTimeoutSeconds)
                Sleep(current);

            return IsSleeping;
        }
    }

    private void OpenTouchWakeStream()
    {
        if (_touchWakeStream is not null ||
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
            _powerController is not null ||
            !File.Exists(TouchWakeDevice))
        {
            return;
        }

        try
        {
            var handle = File.OpenHandle(TouchWakeDevice, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            _touchWakeStream = new FileStream(handle, FileAccess.Read, bufferSize: 256, isAsync: false);
            DrainTouchWake();
        }
        catch
        {
            CloseTouchWakeStream();
        }
    }

    private bool DrainTouchWake()
    {
        if (_touchWakeStream is null) return false;
        try
        {
            var buf = new byte[256];
            var hadData = false;
            while (_touchWakeStream.SafeFileHandle is SafeFileHandle handle && !handle.IsInvalid)
            {
                // Avoid blocking read on character device when no data is available; check Length/CanRead cautiously
                // On /dev/input/mice without O_NONBLOCK, Read could block; therefore only poll if stream has buffered bytes or skip blocking.
                break;
            }
            _ = buf;
            return hadData;
        }
        catch
        {
            CloseTouchWakeStream();
            return false;
        }
    }

    private bool PollTouchWake() => DrainTouchWake();

    private void CloseTouchWakeStream()
    {
        try { _touchWakeStream?.Dispose(); } catch { }
        _touchWakeStream = null;
    }

    private bool ApplyBacklightPower(bool powerOn)
    {
        if (_powerController is not null)
            return _powerController(powerOn);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return false;

        var candidates = powerOn ? PowerOnCommands : PowerOffCommands;
        var applied = false;
        foreach (var cmd in candidates)
        {
            if (RunDisplayCommand(cmd, powerOn))
            {
                applied = true;
                break;
            }
        }

        if (powerOn && applied)
        {
            ReapplyConfiguredVideoMode();
        }

        return applied;
    }

    private void ReapplyConfiguredVideoMode()
    {
        var mode = GetConfiguredCmdlineVideoMode();
        if (mode is null)
            return;

        // Re-apply the kernel cmdline video mode (e.g. 800x480M@60 CVT) after DPMS wake so
        // Wayland compositors (labwc/wlroots) do not fall back to a quirky EDID preferred timing
        // that causes vertical scanline shift/wrap on 5" HDMI panels like MPI5001.
        var modeSpec = mode.Value.ToWlrRandrModeSpec();
        string[][] modeCommands = mode.Value.UseCvt
            ? [
                ["wlr-randr", "--output", mode.Value.Output, "--on", "--custom-mode", modeSpec],
                ["wlr-randr", "--output", mode.Value.Output, "--on", "--mode", modeSpec]
              ]
            : [
                ["wlr-randr", "--output", mode.Value.Output, "--on", "--mode", modeSpec],
                ["wlr-randr", "--output", mode.Value.Output, "--on", "--custom-mode", modeSpec]
              ];

        foreach (var cmd in modeCommands)
        {
            if (RunDisplayCommand(cmd, powerOn: true))
                return;
        }
    }

    private CmdlineVideoMode? GetConfiguredCmdlineVideoMode()
    {
        if (_cmdlineVideoModeLoaded)
            return _cmdlineVideoMode;

        _cmdlineVideoModeLoaded = true;
        try
        {
            if (File.Exists(KernelCmdlinePath))
            {
                var content = File.ReadAllText(KernelCmdlinePath);
                if (TryParseCmdlineVideoMode(content, out var parsed))
                {
                    _cmdlineVideoMode = parsed;
                }
            }
        }
        catch
        {
            // Ignore unreadable /proc/cmdline
        }

        return _cmdlineVideoMode;
    }

    public static bool TryParseCmdlineVideoMode(string? cmdline, out CmdlineVideoMode mode)
    {
        mode = default;
        if (string.IsNullOrWhiteSpace(cmdline))
            return false;

        var tokens = cmdline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawToken in tokens)
        {
            if (!rawToken.StartsWith("video=", StringComparison.Ordinal))
                continue;

            var commaIdx = rawToken.IndexOf(',');
            var baseToken = commaIdx >= 0 ? rawToken[..commaIdx] : rawToken;
            var match = CmdlineVideoModeRegex().Match(baseToken);
            if (!match.Success)
                continue;

            if (!int.TryParse(match.Groups["w"].Value, out var width) || width <= 0 ||
                !int.TryParse(match.Groups["h"].Value, out var height) || height <= 0)
            {
                continue;
            }

            var output = match.Groups["output"].Value;
            var useCvt = match.Groups["cvt"].Success;
            var hz = match.Groups["hz"].Success ? match.Groups["hz"].Value : null;
            mode = new CmdlineVideoMode(output, width, height, hz, useCvt);
            return true;
        }

        return false;
    }

    private static bool RunDisplayCommand(string[] cmd, bool powerOn)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cmd[0],
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            for (var i = 1; i < cmd.Length; i++)
                psi.ArgumentList.Add(cmd[i]);

            if (!psi.Environment.TryGetValue("DISPLAY", out var displayVal) || string.IsNullOrEmpty(displayVal))
                psi.Environment["DISPLAY"] = ":0";

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(); } catch { }
                return false;
            }
            if (proc.ExitCode == 0)
            {
                if (cmd[0] == "vcgencmd" && !powerOn && !stdout.Contains("display_power=0", StringComparison.Ordinal))
                    return false;
                return true;
            }
        }
        catch
        {
            // Try next display power command
        }

        return false;
    }

    public void Dispose()
    {
        lock (_lock)
            CloseTouchWakeStream();
    }

    private static double NowUnixSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
