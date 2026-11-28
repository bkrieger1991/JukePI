using JukePI.Shared.Utils;

namespace JukePI.Pi.Core;

/// <summary>
/// Thread-safe simulated IRfidReader for local desktop testing without RC522 hardware.
/// Feeds UIDs through the real RfidService polling loop (including 1.2s removal debounce)
/// and supports optional file-based tag injection via JUKEPI_RFID_MOCK_FILE.
/// </summary>
public sealed class SimulatedRfidReader : IRfidReader
{
    private readonly object _lock = new();
    private readonly string? _mockFilePath;
    private readonly Func<double> _clockSeconds;

    private string? _activeUid;
    private double _dropoutUntilSeconds;

    public SimulatedRfidReader(string? mockFilePath = null, Func<double>? clockSeconds = null)
    {
        _mockFilePath = string.IsNullOrWhiteSpace(mockFilePath) ? null : mockFilePath.Trim();
        _clockSeconds = clockSeconds ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
    }

    public string? ActiveUid
    {
        get
        {
            lock (_lock)
            {
                return ReadMockFileUidOrNull() ?? _activeUid;
            }
        }
    }

    public void PlaceTag(string tagId)
    {
        var normalized = NfcUtils.NormalizeTagId(tagId);
        if (string.IsNullOrWhiteSpace(normalized))
            return;

        lock (_lock)
        {
            _activeUid = normalized;
            _dropoutUntilSeconds = 0.0;
        }
    }

    public void RemoveTag()
    {
        lock (_lock)
        {
            _activeUid = null;
            _dropoutUntilSeconds = 0.0;
        }
    }

    public void SimulateDropout(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return;

        lock (_lock)
        {
            if (_activeUid is null && ReadMockFileUidOrNull() is null)
                return;
            _dropoutUntilSeconds = _clockSeconds() + duration.TotalSeconds;
        }
    }

    public string? ReadUidNoBlock()
    {
        lock (_lock)
        {
            if (_dropoutUntilSeconds > 0.0)
            {
                if (_clockSeconds() < _dropoutUntilSeconds)
                    return null;
                _dropoutUntilSeconds = 0.0;
            }

            return ReadMockFileUidOrNull() ?? _activeUid;
        }
    }

    private string? ReadMockFileUidOrNull()
    {
        if (string.IsNullOrEmpty(_mockFilePath) || !File.Exists(_mockFilePath))
            return null;

        try
        {
            var firstLine = File.ReadLines(_mockFilePath).FirstOrDefault();
            var normalized = NfcUtils.NormalizeTagId(firstLine ?? string.Empty);
            return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        // Nothing unmanaged to dispose.
    }
}
