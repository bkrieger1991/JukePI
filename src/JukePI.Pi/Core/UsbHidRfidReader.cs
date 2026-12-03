using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using JukePI.Shared.Dtos;
using Microsoft.Win32.SafeHandles;

namespace JukePI.Pi.Core;

public sealed class UsbHidRfidReader : IRfidReader
{
    // _IOW('E', 0x90, int) from <linux/input.h>
    private const nuint EviocGrab = 0x40044590u;
    private const short PollIn = 0x0001;

    private static readonly string[] RfidNameKeywords =
    [
        "rfid", "nfc", "card", "reader", "mifare", "sycreader",
        "chafon", "neuftech", "elatec", "idteck", "acr12", "em4100", "ic "
    ];

    private static readonly string[] NonKeyboardKeywords =
    [
        "mouse", "touch", "trackpad", "hdmi", "vc4", "power", "pwr", "gpio", "button", "rotary"
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int LinuxIoctl(int fd, nuint request, int arg);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int LinuxPoll(ref PollFd fds, nuint nfds, int timeoutMs);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint LinuxRead(int fd, byte[] buf, nuint count);

    private readonly SafeFileHandle _handle;
    private readonly int _fd;
    private readonly string _uidFormat;
    private readonly EvdevKeyDecoder _decoder;
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _readThread;
    private volatile bool _grabbed;
    private int _disposed;

    public string ReaderName => $"UsbHid({DevicePath})";
    public bool SupportsRemovalDetection => false;
    public string DevicePath { get; }

    private UsbHidRfidReader(string devicePath, string uidFormat, SafeFileHandle handle)
    {
        DevicePath = devicePath;
        _uidFormat = uidFormat;
        _handle = handle;
        _fd = (int)handle.DangerousGetHandle();
        _decoder = new EvdevKeyDecoder();

        if (LinuxIoctl(_fd, EviocGrab, 1) != 0)
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Failed to acquire EVIOCGRAB on '{devicePath}' (errno {err}).");
        }

        _grabbed = true;
        _readThread = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = $"JukePI-UsbHidRfid-{Path.GetFileName(devicePath)}"
        };
        _readThread.Start();
    }

    public static UsbHidRfidReader? TryOpen(RfidConfigDto config)
    {
        if (!OperatingSystem.IsLinux())
            return null;

        var path = DiscoverDevice(config);
        if (string.IsNullOrEmpty(path))
            return null;

        try
        {
            var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var reader = new UsbHidRfidReader(path, config.UidFormat, handle);
            Console.WriteLine($"[RFID] Opened USB HID reader at '{path}' (uid_format={config.UidFormat}).");
            return reader;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[RFID] Failed to open USB HID reader '{path}': {ex.Message}");
            return null;
        }
    }

    public static string? DiscoverDevice(RfidConfigDto config)
    {
        return DiscoverDevice(
            config,
            pathExists: p => File.Exists(p),
            directoryExists: d => Directory.Exists(d),
            getFiles: (d, pattern) => Directory.GetFiles(d, pattern),
            getDirectories: (d, pattern) => Directory.GetDirectories(d, pattern),
            readFileText: p => File.Exists(p) ? File.ReadAllText(p) : null,
            resolveSymlinkTarget: ResolveEvdevSymlink);
    }

    public static string? DiscoverDevice(
        RfidConfigDto config,
        Func<string, bool> pathExists,
        Func<string, bool> directoryExists,
        Func<string, string, string[]> getFiles,
        Func<string, string, string[]> getDirectories,
        Func<string, string?> readFileText,
        Func<string, string?> resolveSymlinkTarget)
    {
        if (!string.IsNullOrWhiteSpace(config.DevicePath))
            return pathExists(config.DevicePath) ? config.DevicePath : null;

        var candidates = new List<(string DevPath, int Score)>();
        var allowGenericUsbKeyboard = string.Equals(config.Reader, "usb-hid", StringComparison.OrdinalIgnoreCase);

        if (directoryExists("/sys/class/input"))
        {
            foreach (var eventSysDir in getDirectories("/sys/class/input", "event*").OrderBy(p => p, StringComparer.Ordinal))
            {
                var trimmedSysDir = eventSysDir.TrimEnd('/', '\\');
                var eventName = Path.GetFileName(trimmedSysDir);
                var devPath = $"/dev/input/{eventName}";
                if (!pathExists(devPath))
                    continue;

                var vendor = UsbDiscoveryHelpers.NormalizeSysfsHex(readFileText($"{trimmedSysDir}/device/id/vendor"));
                var product = UsbDiscoveryHelpers.NormalizeSysfsHex(readFileText($"{trimmedSysDir}/device/id/product"));
                var bustype = UsbDiscoveryHelpers.NormalizeSysfsHex(readFileText($"{trimmedSysDir}/device/id/bustype"));
                var name = (readFileText($"{trimmedSysDir}/device/name") ?? string.Empty).Trim();
                var evCaps = readFileText($"{trimmedSysDir}/device/capabilities/ev");

                if (!SupportsEvKey(evCaps))
                    continue;

                if (!UsbDiscoveryHelpers.MatchesUsbFilter(config, vendor, product))
                    continue;

                var hasExplicitFilter = !string.IsNullOrEmpty(config.VendorId) || !string.IsNullOrEmpty(config.ProductId);
                var isRfidNamed = UsbDiscoveryHelpers.ContainsAnyKeyword(name, RfidNameKeywords);
                var isExcluded = UsbDiscoveryHelpers.ContainsAnyKeyword(name, NonKeyboardKeywords);
                var isUsb = string.Equals(bustype, "0003", StringComparison.OrdinalIgnoreCase);

                if (hasExplicitFilter)
                {
                    candidates.Add((devPath, 1000));
                    continue;
                }

                if (isRfidNamed)
                {
                    candidates.Add((devPath, isUsb ? 200 : 150));
                    continue;
                }

                if (allowGenericUsbKeyboard && isUsb && !isExcluded)
                {
                    candidates.Add((devPath, 50));
                }
            }
        }

        if (directoryExists("/dev/input/by-id"))
        {
            foreach (var symlink in getFiles("/dev/input/by-id", "*-event-kbd").OrderBy(p => p, StringComparer.Ordinal))
            {
                var linkName = Path.GetFileName(symlink);
                var isRfidLink = UsbDiscoveryHelpers.ContainsAnyKeyword(linkName, RfidNameKeywords);
                if (!isRfidLink && !allowGenericUsbKeyboard)
                    continue;

                if (!string.IsNullOrEmpty(config.VendorId) || !string.IsNullOrEmpty(config.ProductId))
                    continue;

                var target = resolveSymlinkTarget(symlink);
                if (!string.IsNullOrEmpty(target) && pathExists(target))
                {
                    var score = isRfidLink ? 180 : 40;
                    candidates.Add((target, score));
                }
            }
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.DevPath, StringComparer.Ordinal)
            .Select(c => c.DevPath)
            .FirstOrDefault();
    }

    public string? ReadUidNoBlock()
    {
        return _queue.TryDequeue(out var uid) ? uid : null;
    }

    private void ReadLoop()
    {
        var buffer = new byte[256];
        var token = _cts.Token;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var pfd = new PollFd
                {
                    fd = _fd,
                    events = PollIn,
                    revents = 0
                };

                var pollResult = LinuxPoll(ref pfd, 1, 200);
                if (pollResult <= 0)
                    continue;

                if ((pfd.revents & PollIn) == 0)
                    continue;

                var readBytes = LinuxRead(_fd, buffer, (nuint)buffer.Length);
                if (readBytes <= 0)
                {
                    Thread.Sleep(50);
                    continue;
                }

                foreach (var rawLine in _decoder.FeedBytes(buffer.AsSpan(0, (int)readBytes)))
                {
                    var normalized = RfidTagParser.NormalizeRawTag(rawLine, _uidFormat);
                    if (!string.IsNullOrEmpty(normalized))
                        _queue.Enqueue(normalized);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    Console.Error.WriteLine($"[RFID] USB HID read error on '{DevicePath}': {ex.Message}");
                Thread.Sleep(200);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();
        try { _readThread.Join(TimeSpan.FromSeconds(1)); } catch { }

        if (_grabbed)
        {
            try { LinuxIoctl(_fd, EviocGrab, 0); } catch { }
            _grabbed = false;
        }

        _handle.Dispose();
        _cts.Dispose();
    }

    private static string? ResolveEvdevSymlink(string symlinkPath)
    {
        try
        {
            var resolved = File.ResolveLinkTarget(symlinkPath, returnFinalTarget: true);
            if (resolved is not null)
                return Path.GetFullPath(resolved.FullName);
        }
        catch
        {
            // Ignore broken symlinks
        }

        return null;
    }

    private static bool SupportsEvKey(string? evCapabilitiesHex)
    {
        if (string.IsNullOrWhiteSpace(evCapabilitiesHex))
            return false;

        var lastToken = evCapabilitiesHex.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrEmpty(lastToken))
            return false;

        if (!ulong.TryParse(lastToken, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var mask))
            return false;

        // Bit 1 corresponds to EV_KEY (0x01)
        return (mask & 0x2UL) != 0;
    }
}
