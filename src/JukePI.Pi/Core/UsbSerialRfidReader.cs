using System.Collections.Concurrent;
using System.IO.Ports;
using JukePI.Shared.Dtos;

namespace JukePI.Pi.Core;

public sealed class UsbSerialRfidReader : IRfidReader
{
    private static readonly string[] PreferredSerialKeywords =
    [
        "rfid", "nfc", "rdm6300", "pn532", "ch340", "ch341", "cp210", "ftdi", "pl2303"
    ];

    private readonly SerialPort _port;
    private readonly string _uidFormat;
    private readonly SerialTagStreamParser _parser = new();
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _readThread;
    private int _disposed;

    public string ReaderName => $"UsbSerial({PortName})";
    public bool SupportsRemovalDetection => false;
    public string PortName { get; }

    private UsbSerialRfidReader(string portName, string uidFormat, SerialPort port)
    {
        PortName = portName;
        _uidFormat = uidFormat;
        _port = port;

        _readThread = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = $"JukePI-UsbSerialRfid-{Path.GetFileName(portName)}"
        };
        _readThread.Start();
    }

    public static UsbSerialRfidReader? TryOpen(RfidConfigDto config)
    {
        var portName = DiscoverPort(config);
        if (string.IsNullOrEmpty(portName))
            return null;

        SerialPort? port = null;
        try
        {
            port = new SerialPort(portName, config.BaudRate, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = 250,
                DtrEnable = true,
                RtsEnable = true
            };
            port.Open();

            var reader = new UsbSerialRfidReader(portName, config.UidFormat, port);
            Console.WriteLine($"[RFID] Opened USB serial reader at '{portName}' (baud={config.BaudRate}, uid_format={config.UidFormat}).");
            return reader;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[RFID] Failed to open USB serial reader '{portName}': {ex.Message}");
            port?.Dispose();
            return null;
        }
    }

    public static string? DiscoverPort(RfidConfigDto config)
    {
        return DiscoverPort(
            config,
            isLinux: OperatingSystem.IsLinux(),
            pathExists: p => File.Exists(p),
            directoryExists: d => Directory.Exists(d),
            getFiles: (d, pattern) => Directory.GetFiles(d, pattern),
            readFileText: p => File.Exists(p) ? File.ReadAllText(p) : null,
            resolveSymlinkTarget: ResolveSerialSymlink,
            getSerialPortNames: () => SerialPort.GetPortNames());
    }

    public static string? DiscoverPort(
        RfidConfigDto config,
        bool isLinux,
        Func<string, bool> pathExists,
        Func<string, bool> directoryExists,
        Func<string, string, string[]> getFiles,
        Func<string, string?> readFileText,
        Func<string, string?> resolveSymlinkTarget,
        Func<string[]> getSerialPortNames)
    {
        if (!string.IsNullOrWhiteSpace(config.DevicePath))
        {
            if (isLinux)
                return pathExists(config.DevicePath) ? config.DevicePath : null;

            return getSerialPortNames().Contains(config.DevicePath, StringComparer.OrdinalIgnoreCase)
                ? config.DevicePath
                : null;
        }

        if (!isLinux)
            return null;

        var hasVidPidFilter = !string.IsNullOrEmpty(config.VendorId) || !string.IsNullOrEmpty(config.ProductId);
        var allowGenericUsbTty = string.Equals(config.Reader, "usb-serial", StringComparison.OrdinalIgnoreCase);
        var candidates = new List<(string PortPath, int Score)>();

        if (directoryExists("/dev/serial/by-id"))
        {
            foreach (var symlink in getFiles("/dev/serial/by-id", "*").OrderBy(p => p, StringComparer.Ordinal))
            {
                var target = resolveSymlinkTarget(symlink);
                if (string.IsNullOrEmpty(target) || !pathExists(target))
                    continue;

                var (vendor, product) = ReadUsbVidPidForTty(target, readFileText);
                if (!UsbDiscoveryHelpers.MatchesUsbFilter(config, vendor, product))
                    continue;

                var linkName = Path.GetFileName(symlink);
                var isPreferred = UsbDiscoveryHelpers.ContainsAnyKeyword(linkName, PreferredSerialKeywords);

                if (hasVidPidFilter)
                    candidates.Add((target, 1000));
                else if (isPreferred || allowGenericUsbTty)
                    candidates.Add((target, isPreferred ? 200 : 100));
            }
        }

        if (directoryExists("/dev"))
        {
            var devNodes = getFiles("/dev", "ttyACM*")
                .Concat(getFiles("/dev", "ttyUSB*"))
                .OrderBy(p => p, StringComparer.Ordinal);

            foreach (var devPath in devNodes)
            {
                var (vendor, product) = ReadUsbVidPidForTty(devPath, readFileText);
                if (!UsbDiscoveryHelpers.MatchesUsbFilter(config, vendor, product))
                    continue;

                if (hasVidPidFilter)
                    candidates.Add((devPath, 900));
                else if (allowGenericUsbTty)
                    candidates.Add((devPath, 50));
            }
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.PortPath, StringComparer.Ordinal)
            .Select(c => c.PortPath)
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
                var count = _port.Read(buffer, 0, buffer.Length);
                if (count <= 0)
                    continue;

                foreach (var frame in _parser.Feed(buffer.AsSpan(0, count)))
                {
                    var normalized = RfidTagParser.NormalizeRawTag(frame, _uidFormat);
                    if (!string.IsNullOrEmpty(normalized))
                        _queue.Enqueue(normalized);
                }
            }
            catch (TimeoutException)
            {
                // Normal poll wakeup
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    Console.Error.WriteLine($"[RFID] USB serial read error on '{PortName}': {ex.Message}");
                Thread.Sleep(200);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();
        try
        {
            if (_port.IsOpen)
                _port.Close();
        }
        catch { }

        try { _readThread.Join(TimeSpan.FromSeconds(1)); } catch { }
        _port.Dispose();
        _cts.Dispose();
    }

    private static (string? Vendor, string? Product) ReadUsbVidPidForTty(string ttyPath, Func<string, string?> readFileText)
    {
        var ttyName = Path.GetFileName(ttyPath);
        if (string.IsNullOrEmpty(ttyName))
            return (null, null);

        // Walk typical sysfs USB interface -> USB device parent levels
        string[] candidateDirs =
        [
            $"/sys/class/tty/{ttyName}/device/../..",
            $"/sys/class/tty/{ttyName}/device/.."
        ];

        foreach (var dir in candidateDirs)
        {
            var vendor = UsbDiscoveryHelpers.NormalizeSysfsHex(readFileText($"{dir}/idVendor"));
            var product = UsbDiscoveryHelpers.NormalizeSysfsHex(readFileText($"{dir}/idProduct"));
            if (!string.IsNullOrEmpty(vendor) || !string.IsNullOrEmpty(product))
                return (vendor, product);
        }

        return (null, null);
    }

    private static string? ResolveSerialSymlink(string symlinkPath)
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
}
