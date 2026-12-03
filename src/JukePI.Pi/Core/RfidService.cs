using System.Device.Gpio;
using System.Device.Spi;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Iot.Device.Mfrc522;
using Iot.Device.Rfid;
using JukePI.Shared.Utils;

namespace JukePI.Pi.Core;

public interface IRfidReader : IDisposable
{
    string ReaderName => GetType().Name;
    bool SupportsRemovalDetection => true;
    string? ReadUidNoBlock();
}

public interface IRfidService
{
    bool TagPresent { get; }
    string? CurrentTagId { get; }
    void Start();
    void Stop();
    void ProcessPollSample(string? rawTagId, double nowSeconds);
    void SimulateTagPlaced(string tagId);
    void SimulateTagRemoved();
}

/// <summary>
/// Hardware RC522 SPI reader using Iot.Device.Bindings (matches SimpleMFRC522 decimal UID contract).
/// </summary>
public sealed class Mfrc522HardwareReader : IRfidReader
{
    private readonly SpiDevice _spi;
    private readonly GpioController _gpio;
    private readonly MfRc522 _mfrc522;

    public Mfrc522HardwareReader(int busId = 0, int chipSelectLine = 0, int pinReset = 25)
    {
        var settings = new SpiConnectionSettings(busId, chipSelectLine)
        {
            ClockFrequency = 1_000_000,
            Mode = SpiMode.Mode0
        };
        _spi = SpiDevice.Create(settings);
        _gpio = new GpioController();
        _mfrc522 = new MfRc522(_spi, pinReset, _gpio, shouldDispose: false);
    }

    public string? ReadUidNoBlock()
    {
        if (!_mfrc522.ListenToCardIso14443TypeA(out Data106kbpsTypeA card, TimeSpan.FromMilliseconds(40)))
            return null;

        var uid = card.NfcId;
        if (uid is null || uid.Length == 0)
            return null;

        return ConvertUidBytesToSimpleMfrc522Decimal(uid);
    }

    public static string ConvertUidBytesToSimpleMfrc522Decimal(byte[] uidBytes)
    {
        if (uidBytes.Length == 0) return string.Empty;

        byte[] fiveBytes;
        if (uidBytes.Length >= 7)
        {
            var b0 = uidBytes[0];
            var b1 = uidBytes[1];
            var b2 = uidBytes[2];
            var bcc = (byte)(0x88 ^ b0 ^ b1 ^ b2);
            fiveBytes = [0x88, b0, b1, b2, bcc];
        }
        else if (uidBytes.Length == 4)
        {
            var b0 = uidBytes[0];
            var b1 = uidBytes[1];
            var b2 = uidBytes[2];
            var b3 = uidBytes[3];
            var bcc = (byte)(b0 ^ b1 ^ b2 ^ b3);
            fiveBytes = [b0, b1, b2, b3, bcc];
        }
        else
        {
            fiveBytes = uidBytes;
        }

        var num = BigInteger.Zero;
        foreach (var b in fiveBytes)
            num = (num * 256) + b;

        return num.ToString(CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        _mfrc522.Dispose();
        _spi.Dispose();
        _gpio.Dispose();
    }
}

/// <summary>
/// Non-blocking RC522 RFID polling service with removal debouncing and dev simulation support.
/// </summary>
public sealed class RfidService : IRfidService
{
    public const double MinPollIntervalSeconds = 0.15;

    private readonly Action<string>? _onTagPlaced;
    private readonly Action<string>? _onTagRemoved;
    private readonly double _pollIntervalSeconds;
    private readonly double _removalDebounceSeconds;
    private readonly double _nonRemovalTimeoutSeconds;
    private readonly double _errorBackoffSeconds;
    private readonly Func<IRfidReader?> _readerFactory;

    private IRfidReader? _reader;
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private double _lastSeenTime;

    public bool TagPresent { get; private set; }
    public string? CurrentTagId { get; private set; }
    public string? ActiveReaderName => _reader?.ReaderName;

    public RfidService(
        Action<string>? onTagPlaced = null,
        Action<string>? onTagRemoved = null,
        double pollIntervalSeconds = 0.2,
        double removalDebounceSeconds = 1.2,
        double errorBackoffSeconds = 0.5,
        IRfidReader? reader = null,
        Func<IRfidReader?>? readerFactory = null,
        double nonRemovalTimeoutSeconds = 0.0)
    {
        _onTagPlaced = onTagPlaced;
        _onTagRemoved = onTagRemoved;
        _pollIntervalSeconds = Math.Max(MinPollIntervalSeconds, pollIntervalSeconds);
        _removalDebounceSeconds = Math.Max(0.0, removalDebounceSeconds);
        _nonRemovalTimeoutSeconds = double.IsNaN(nonRemovalTimeoutSeconds) || double.IsInfinity(nonRemovalTimeoutSeconds)
            ? 0.0
            : Math.Clamp(nonRemovalTimeoutSeconds, 0.0, 3600.0);
        _errorBackoffSeconds = Math.Max(0.1, errorBackoffSeconds);
        _reader = reader;
        _readerFactory = readerFactory ?? DefaultReaderFactory;
    }

    private static IRfidReader? DefaultReaderFactory()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;

        try
        {
            if (!File.Exists("/dev/spidev0.0"))
                return null;
            return new Mfrc522HardwareReader();
        }
        catch
        {
            return null;
        }
    }

    public void Start()
    {
        if (_thread is { IsAlive: true })
            return;

        _reader ??= _readerFactory();
        if (_reader is null)
            return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _thread = new Thread(() => PollLoop(token))
        {
            Name = "jukepi-rfid-poller",
            IsBackground = true
        };
        _thread.Start();
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        if (_thread is { IsAlive: true })
            _thread.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        _cts?.Dispose();
        _cts = null;
        _reader?.Dispose();
        _reader = null;
    }

    public void SimulateTagPlaced(string tagId)
    {
        var normalized = NfcUtils.NormalizeTagId(tagId);
        if (string.IsNullOrWhiteSpace(normalized)) return;
        TagPresent = true;
        CurrentTagId = normalized;
        _lastSeenTime = NowUnixSeconds();
        _onTagPlaced?.Invoke(normalized);
    }

    public void SimulateTagRemoved()
    {
        if (!TagPresent) return;
        var removed = CurrentTagId ?? string.Empty;
        TagPresent = false;
        CurrentTagId = null;
        _onTagRemoved?.Invoke(removed);
    }

    public void ProcessPollSample(string? rawTagId, double nowSeconds)
    {
        var tagId = (rawTagId ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(tagId))
        {
            _lastSeenTime = nowSeconds;
            if (!TagPresent || tagId != CurrentTagId)
            {
                TagPresent = true;
                CurrentTagId = tagId;
                _onTagPlaced?.Invoke(tagId);
            }
        }
        else if (TagPresent)
        {
            var supportsRemoval = _reader?.SupportsRemovalDetection ?? true;
            var timeoutSeconds = supportsRemoval ? _removalDebounceSeconds : _nonRemovalTimeoutSeconds;

            if (supportsRemoval || timeoutSeconds > 0.0)
            {
                if (nowSeconds - _lastSeenTime >= timeoutSeconds)
                {
                    TagPresent = false;
                    var removedId = CurrentTagId ?? string.Empty;
                    CurrentTagId = null;
                    _onTagRemoved?.Invoke(removedId);
                }
            }
        }
    }

    private void PollLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var reader = _reader;
            if (reader is null) break;

            try
            {
                var uid = reader.ReadUidNoBlock();
                ProcessPollSample(uid, NowUnixSeconds());
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(_pollIntervalSeconds));
            }
            catch
            {
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(_errorBackoffSeconds));
            }
        }
    }

    private static double NowUnixSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
