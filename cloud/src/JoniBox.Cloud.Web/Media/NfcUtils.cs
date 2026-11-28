using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace JoniBox.Cloud.Web.Media;

/// <summary>
/// Shared NFC serial number parsing and normalization utilities matching jonibox/nfc_utils.py
/// and desktop/src/shared/nfcUtils.ts.
/// </summary>
public static partial class NfcUtils
{
    [GeneratedRegex(@"^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){6}$")]
    private static partial Regex Nfc7ByteSeparatedRegex();

    [GeneratedRegex(@"^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){9}$")]
    private static partial Regex Nfc10ByteSeparatedRegex();

    [GeneratedRegex(@"^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){3}$")]
    private static partial Regex Nfc4ByteSeparatedRegex();

    [GeneratedRegex(@"^04[0-9A-Fa-f]{12}$")]
    private static partial Regex Nfc7ByteContiguousRegex();

    [GeneratedRegex(@"[:\-\s]+")]
    private static partial Regex SeparatorSplitRegex();

    public static byte[]? ExtractNfcSerialBytes(string? rawTag)
    {
        var text = (rawTag ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (Nfc7ByteSeparatedRegex().IsMatch(text) ||
            Nfc10ByteSeparatedRegex().IsMatch(text) ||
            Nfc4ByteSeparatedRegex().IsMatch(text))
        {
            var parts = SeparatorSplitRegex().Split(text);
            var bytes = new byte[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                bytes[i] = byte.Parse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return bytes;
        }

        if (Nfc7ByteContiguousRegex().IsMatch(text))
        {
            var bytes = new byte[7];
            for (var i = 0; i < 7; i++)
            {
                bytes[i] = byte.Parse(text.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return bytes;
        }

        return null;
    }

    public static bool IsNfcToolsSerial(string? rawTag) => ExtractNfcSerialBytes(rawTag) is not null;

    /// <summary>
    /// Convert a 7-byte, 10-byte, or separated 4-byte NFC hex serial into the SimpleMFRC522 decimal ID.
    /// Existing JoniBox decimal IDs (e.g. '584191175012') and custom identifiers are returned stripped unchanged.
    /// </summary>
    public static string NormalizeTagId(string? rawTag)
    {
        var text = (rawTag ?? string.Empty).Trim();
        var uidBytes = ExtractNfcSerialBytes(text);
        if (uidBytes is null)
        {
            return text;
        }

        byte[] fiveBytes;
        if (uidBytes.Length is 7 or 10)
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
            return text;
        }

        var num = BigInteger.Zero;
        foreach (var byteVal in fiveBytes)
        {
            num = (num * 256) + byteVal;
        }

        return num.ToString(CultureInfo.InvariantCulture);
    }
}
