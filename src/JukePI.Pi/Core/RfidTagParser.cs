using System.Globalization;
using System.Text;
using JukePI.Shared.Utils;

namespace JukePI.Pi.Core;

/// <summary>
/// Normalizes raw tag strings read from USB HID or USB serial RFID readers into
/// the canonical JukePI tag identifier format matching <see cref="Mfrc522HardwareReader"/>
/// and <see cref="NfcUtils.NormalizeTagId"/>.
/// </summary>
public static class RfidTagParser
{
    public static string? NormalizeRawTag(string? raw, string uidFormat = "auto")
    {
        if (string.IsNullOrEmpty(raw))
            return null;

        var cleaned = StripControlChars(raw).Trim();
        if (string.IsNullOrEmpty(cleaned))
            return null;

        var format = (uidFormat ?? "auto").Trim().ToLowerInvariant();
        return format switch
        {
            "decimal" => NormalizeDecimalTag(cleaned),
            "hex" => NormalizeHexTag(cleaned, reverseBytes: false),
            "reverse_hex" => NormalizeHexTag(cleaned, reverseBytes: true),
            _ => NormalizeAutoTag(cleaned)
        };
    }

    private static string NormalizeAutoTag(string cleaned)
    {
        var candidate = StripHexPrefix(cleaned);
        var normalized = NfcUtils.NormalizeTagId(candidate);

        // If NfcUtils left a zero-padded decimal wedge value unchanged, strip leading zeros
        // while keeping a single "0" for an all-zero string.
        if (string.Equals(normalized, candidate, StringComparison.Ordinal) && IsAllAsciiDigits(candidate))
            return TrimLeadingZeros(candidate);

        return normalized;
    }

    private static string NormalizeDecimalTag(string cleaned)
    {
        var sb = new StringBuilder(cleaned.Length);
        foreach (var ch in cleaned)
        {
            if (char.IsAsciiDigit(ch))
                sb.Append(ch);
        }

        if (sb.Length == 0)
            return NfcUtils.NormalizeTagId(cleaned);

        return TrimLeadingZeros(sb.ToString());
    }

    private static string NormalizeHexTag(string cleaned, bool reverseBytes)
    {
        var candidate = StripHexPrefix(cleaned);
        var bytes = TryParseHexBytes(candidate);
        if (bytes is null || bytes.Length == 0)
            return NfcUtils.NormalizeTagId(candidate);

        if (reverseBytes)
            Array.Reverse(bytes);

        if (bytes.Length is 4 or 7 or 10)
            return Mfrc522HardwareReader.ConvertUidBytesToSimpleMfrc522Decimal(bytes);

        var hex = Convert.ToHexString(bytes);
        var normalized = NfcUtils.NormalizeTagId(hex);
        return normalized;
    }

    private static byte[]? TryParseHexBytes(string input)
    {
        var serialBytes = NfcUtils.ExtractNfcSerialBytes(input);
        if (serialBytes is not null)
            return serialBytes;

        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch is ':' or '-' or ' ')
                continue;
            if (!Uri.IsHexDigit(ch))
                return null;
            sb.Append(ch);
        }

        if (sb.Length == 0 || sb.Length % 2 != 0)
            return null;

        return Convert.FromHexString(sb.ToString());
    }

    private static string StripControlChars(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch is '\0' or '\x02' or '\x03' or '\r' or '\n')
                continue;
            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string StripHexPrefix(string input) =>
        input.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? input[2..] : input;

    private static bool IsAllAsciiDigits(string value)
    {
        if (value.Length == 0)
            return false;

        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }

        return true;
    }

    private static string TrimLeadingZeros(string digits)
    {
        var trimmed = digits.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }
}

/// <summary>
/// Stateful decoder for Linux evdev <c>input_event</c> records emitted by USB HID
/// keyboard-emulation RFID readers. Supports both 64-bit (24-byte) and 32-bit (16-byte)
/// kernel event structs.
/// </summary>
public sealed class EvdevKeyDecoder
{
    private const ushort EvKey = 0x01;
    private const int KeyPress = 1;
    private const int KeyRelease = 0;

    private const ushort KeyLeftShift = 42;
    private const ushort KeyRightShift = 54;
    private const ushort KeyEnter = 28;
    private const ushort KeyKpEnter = 96;
    private const ushort KeyTab = 15;
    private const ushort KeyBackspace = 14;
    private const ushort KeyMinus = 12;
    private const ushort KeySemicolon = 39;
    private const ushort KeyDot = 52;
    private const ushort KeySlash = 53;
    private const ushort KeySpace = 57;

    private static readonly Dictionary<ushort, char> UnshiftedKeyMap = new()
    {
        [2] = '1', [3] = '2', [4] = '3', [5] = '4', [6] = '5',
        [7] = '6', [8] = '7', [9] = '8', [10] = '9', [11] = '0',
        [79] = '1', [80] = '2', [81] = '3',
        [75] = '4', [76] = '5', [77] = '6',
        [71] = '7', [72] = '8', [73] = '9', [82] = '0',
        [16] = 'q', [17] = 'w', [18] = 'e', [19] = 'r', [20] = 't',
        [21] = 'y', [22] = 'u', [23] = 'i', [24] = 'o', [25] = 'p',
        [30] = 'a', [31] = 's', [32] = 'd', [33] = 'f', [34] = 'g',
        [35] = 'h', [36] = 'j', [37] = 'k', [38] = 'l',
        [44] = 'z', [45] = 'x', [46] = 'c', [47] = 'v', [48] = 'b',
        [49] = 'n', [50] = 'm',
        [KeyMinus] = '-',
        [KeySemicolon] = ';',
        [KeyDot] = '.',
        [KeySlash] = '/',
        [KeySpace] = ' '
    };

    private readonly int _eventSize;
    private readonly List<byte> _pendingBytes = new(64);
    private readonly StringBuilder _lineBuffer = new(64);
    private bool _leftShift;
    private bool _rightShift;

    public EvdevKeyDecoder(int? eventSizeBytes = null)
    {
        var size = eventSizeBytes ?? (IntPtr.Size == 8 ? 24 : 16);
        if (size is not (16 or 24))
            throw new ArgumentOutOfRangeException(nameof(eventSizeBytes), "Evdev input_event size must be 16 or 24 bytes.");

        _eventSize = size;
    }

    public int EventSizeBytes => _eventSize;

    public IReadOnlyList<string> FeedBytes(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty)
            return [];

        foreach (var b in chunk)
            _pendingBytes.Add(b);

        var lines = new List<string>();
        var consumed = 0;

        while (_pendingBytes.Count - consumed >= _eventSize)
        {
            var timeValSize = _eventSize == 24 ? 16 : 8;
            var offset = consumed + timeValSize;

            var type = (ushort)(_pendingBytes[offset] | (_pendingBytes[offset + 1] << 8));
            var code = (ushort)(_pendingBytes[offset + 2] | (_pendingBytes[offset + 3] << 8));
            var value = _pendingBytes[offset + 4]
                        | (_pendingBytes[offset + 5] << 8)
                        | (_pendingBytes[offset + 6] << 16)
                        | (_pendingBytes[offset + 7] << 24);

            consumed += _eventSize;

            var completed = FeedEvent(type, code, value);
            if (!string.IsNullOrEmpty(completed))
                lines.Add(completed);
        }

        if (consumed > 0)
            _pendingBytes.RemoveRange(0, consumed);

        return lines;
    }

    public string? FeedEvent(ushort type, ushort code, int value)
    {
        if (type != EvKey)
            return null;

        if (code == KeyLeftShift)
        {
            _leftShift = value != KeyRelease;
            return null;
        }

        if (code == KeyRightShift)
        {
            _rightShift = value != KeyRelease;
            return null;
        }

        if (value != KeyPress)
            return null;

        if (code is KeyEnter or KeyKpEnter or KeyTab)
        {
            if (_lineBuffer.Length == 0)
                return null;

            var result = _lineBuffer.ToString().Trim();
            _lineBuffer.Clear();
            return string.IsNullOrEmpty(result) ? null : result;
        }

        if (code == KeyBackspace)
        {
            if (_lineBuffer.Length > 0)
                _lineBuffer.Remove(_lineBuffer.Length - 1, 1);
            return null;
        }

        var shifted = _leftShift || _rightShift;
        if (code == KeySemicolon && shifted)
        {
            AppendChar(':');
            return null;
        }

        if (UnshiftedKeyMap.TryGetValue(code, out var ch))
        {
            if (shifted && ch is >= 'a' and <= 'z')
                ch = char.ToUpperInvariant(ch);
            AppendChar(ch);
        }

        return null;
    }

    public void Reset()
    {
        _pendingBytes.Clear();
        _lineBuffer.Clear();
        _leftShift = false;
        _rightShift = false;
    }

    private void AppendChar(char ch)
    {
        if (_lineBuffer.Length >= 128)
            _lineBuffer.Clear();
        _lineBuffer.Append(ch);
    }
}

/// <summary>
/// Stateful frame parser for USB serial / CDC RFID readers supporting both
/// newline-delimited ASCII payloads and RDM6300 14-byte XOR-verified binary-ASCII frames.
/// </summary>
public sealed class SerialTagStreamParser
{
    private const byte Stx = 0x02;
    private const byte Etx = 0x03;
    private const int Rdm6300FrameLength = 14;
    private const int MaxBufferBytes = 512;

    private readonly List<byte> _buffer = new(64);

    public IReadOnlyList<string> Feed(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return [];

        var results = new List<string>();
        foreach (var b in data)
        {
            if (b == Stx)
            {
                // Flush any accumulated plain text prior to STX, then start framed capture.
                FlushPlainText(results);
                _buffer.Add(Stx);
                continue;
            }

            if (b == Etx)
            {
                if (_buffer.Count > 0 && _buffer[0] == Stx)
                {
                    _buffer.Add(Etx);
                    var frame = TryDecodeStxEtxFrame();
                    if (!string.IsNullOrEmpty(frame))
                        results.Add(frame);
                    _buffer.Clear();
                }
                else
                {
                    FlushPlainText(results);
                }

                continue;
            }

            if (b is (byte)'\r' or (byte)'\n')
            {
                FlushPlainText(results);
                continue;
            }

            if (_buffer.Count >= MaxBufferBytes)
                _buffer.Clear();

            _buffer.Add(b);
        }

        return results;
    }

    public void Reset() => _buffer.Clear();

    private void FlushPlainText(List<string> results)
    {
        if (_buffer.Count == 0)
            return;

        var start = _buffer[0] == Stx ? 1 : 0;
        var text = Encoding.ASCII.GetString(_buffer.ToArray(), start, _buffer.Count - start).Trim();
        _buffer.Clear();

        if (!string.IsNullOrEmpty(text))
            results.Add(text);
    }

    private string? TryDecodeStxEtxFrame()
    {
        // RDM6300: 0x02 + 10 hex payload chars + 2 hex XOR checksum chars + 0x03 (14 bytes total).
        if (_buffer.Count == Rdm6300FrameLength && IsAllAsciiHex(_buffer, 1, 12))
        {
            var payload = Encoding.ASCII.GetString(_buffer.ToArray(), 1, 10);
            var checksumHex = Encoding.ASCII.GetString(_buffer.ToArray(), 11, 2);

            if (!byte.TryParse(checksumHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var expectedChecksum))
                return null;

            byte computed = 0;
            for (var i = 0; i < 10; i += 2)
            {
                var part = payload.AsSpan(i, 2);
                if (!byte.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var partByte))
                    return null;
                computed ^= partByte;
            }

            return computed == expectedChecksum ? payload : null;
        }

        // Generic <STX>...ASCII...<ETX> payload from serial wedge / PN532 adapters.
        if (_buffer.Count > 2)
        {
            var text = Encoding.ASCII.GetString(_buffer.ToArray(), 1, _buffer.Count - 2).Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        return null;
    }

    private static bool IsAllAsciiHex(List<byte> bytes, int start, int length)
    {
        for (var i = 0; i < length; i++)
        {
            if (!Uri.IsHexDigit((char)bytes[start + i]))
                return false;
        }

        return true;
    }
}
