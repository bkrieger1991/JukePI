using System.Diagnostics;
using System.Runtime.InteropServices;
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

/// <summary>
/// Tracks user/playback activity and controls display backlight power on Linux kiosk hosts.
/// </summary>
public sealed class DisplayManager : IDisplayManager, IDisposable
{
    private const string TouchWakeDevice = "/dev/input/mice";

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
        foreach (var cmd in candidates)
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
                if (proc is null) continue;
                var stdout = proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(1500))
                {
                    try { proc.Kill(); } catch { }
                    continue;
                }
                if (proc.ExitCode == 0)
                {
                    if (cmd[0] == "vcgencmd" && !powerOn && !stdout.Contains("display_power=0", StringComparison.Ordinal))
                        continue;
                    return true;
                }
            }
            catch
            {
                // Try next display power command
            }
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
