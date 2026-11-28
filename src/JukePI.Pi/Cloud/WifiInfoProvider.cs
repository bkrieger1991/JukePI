using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using JukePI.Shared.Dtos;

namespace JukePI.Pi.Cloud;

/// <summary>
/// Non-blocking WiFi and local IP telemetry helper (10s cached).
/// </summary>
public static partial class WifiInfoProvider
{
    private const double CacheTtlSeconds = 10.0;
    private static readonly object CacheLock = new();
    private static WifiStatusDto? _cached;
    private static long _cachedAtTicks;

    [GeneratedRegex(@"ESSID:""([^""]*)""")]
    private static partial Regex EssidRegex();

    [GeneratedRegex(@"Signal level=\s*(-?\d+)\s*dBm", RegexOptions.IgnoreCase)]
    private static partial Regex SignalDbmRegex();

    [GeneratedRegex(@"Link Quality=(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex QualityRegex();

    public static int DbmToPercent(int signalDbm)
    {
        if (signalDbm <= -100) return 0;
        if (signalDbm >= -50) return 100;
        return (int)Math.Round(2.0 * (signalDbm + 100));
    }

    public static WifiStatusDto GetWifiStatus(bool forceRefresh = false)
    {
        lock (CacheLock)
        {
            var nowTicks = Environment.TickCount64;
            if (!forceRefresh && _cached is not null && (nowTicks - _cachedAtTicks) < CacheTtlSeconds * 1000.0)
                return Clone(_cached);

            var status = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? ReadNonLinuxStatus()
                : ReadLinuxWifiStatus();

            _cached = status;
            _cachedAtTicks = nowTicks;
            return Clone(status);
        }
    }

    private static WifiStatusDto ReadNonLinuxStatus()
    {
        var ip = DetectLocalIp();
        return new WifiStatusDto
        {
            Connected = !string.IsNullOrEmpty(ip),
            Ssid = string.Empty,
            SignalDbm = null,
            SignalPercent = null,
            IpAddress = ip
        };
    }

    private static WifiStatusDto ReadLinuxWifiStatus()
    {
        var ssid = string.Empty;
        int? signalDbm = null;
        int? signalPercent = null;

        var iwgetidOut = RunShortCommand("iwgetid", "-r");
        if (!string.IsNullOrEmpty(iwgetidOut))
            ssid = iwgetidOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;

        var iwconfigOut = RunShortCommand("iwconfig", "wlan0");
        if (!string.IsNullOrEmpty(iwconfigOut))
        {
            if (string.IsNullOrEmpty(ssid))
            {
                var essidMatch = EssidRegex().Match(iwconfigOut);
                if (essidMatch.Success) ssid = essidMatch.Groups[1].Value.Trim();
            }

            var dbmMatch = SignalDbmRegex().Match(iwconfigOut);
            if (dbmMatch.Success && int.TryParse(dbmMatch.Groups[1].Value, out var dbm))
            {
                signalDbm = dbm;
                signalPercent = DbmToPercent(dbm);
            }
            else
            {
                var qualMatch = QualityRegex().Match(iwconfigOut);
                if (qualMatch.Success &&
                    int.TryParse(qualMatch.Groups[1].Value, out var num) &&
                    int.TryParse(qualMatch.Groups[2].Value, out var den))
                {
                    signalPercent = Math.Clamp((int)Math.Round(num / (double)Math.Max(1, den) * 100.0), 0, 100);
                }
            }
        }

        if (!signalDbm.HasValue && File.Exists("/proc/net/wireless"))
        {
            try
            {
                foreach (var line in File.ReadLines("/proc/net/wireless").Skip(2))
                {
                    var colonIdx = line.IndexOf(':');
                    if (colonIdx < 0) continue;
                    var parts = line[(colonIdx + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 &&
                        double.TryParse(parts[2].TrimEnd('.'), CultureInfo.InvariantCulture, out var rawLevel) &&
                        rawLevel < 0)
                    {
                        signalDbm = (int)Math.Round(rawLevel);
                        signalPercent = DbmToPercent(signalDbm.Value);
                        break;
                    }
                }
            }
            catch { }
        }

        var ip = DetectLocalIp();
        return new WifiStatusDto
        {
            Connected = !string.IsNullOrEmpty(ssid) || !string.IsNullOrEmpty(ip),
            Ssid = ssid,
            SignalDbm = signalDbm,
            SignalPercent = signalPercent,
            IpAddress = ip
        };
    }

    private static string DetectLocalIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 80);
            if (socket.LocalEndPoint is IPEndPoint ep)
                return ep.Address.ToString();
        }
        catch { }

        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            var ip = host.AddressList.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
            if (ip is not null) return ip.ToString();
        }
        catch { }

        return string.Empty;
    }

    private static string RunShortCommand(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc is null) return string.Empty;
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(1000))
            {
                try { proc.Kill(); } catch { }
                return string.Empty;
            }
            return proc.ExitCode == 0 ? stdout.Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static WifiStatusDto Clone(WifiStatusDto src) => new()
    {
        Connected = src.Connected,
        Ssid = src.Ssid,
        SignalDbm = src.SignalDbm,
        SignalPercent = src.SignalPercent,
        IpAddress = src.IpAddress
    };
}
