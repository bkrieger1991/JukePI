using System.Numerics;
using System.Text.RegularExpressions;

namespace JoniBox.Importer.Core.Services;

/// <summary>
/// Normalizes NFC/RFID tag UIDs across RC522 (5-byte/decimal) and Android Web NFC (colon-hex) formats.
/// Matches cloud/src/JoniBox.Cloud.Web/Media/NfcUtils.cs and jonibox/nfc_utils.py.
/// </summary>
public static partial class NfcUtils
{
    [GeneratedRegex(@"^[0-9a-fA-F]{2}(?:[:\-\s][0-9a-fA-F]{2})+$")]
    private static partial Regex DelimitedHexRegex();

    [GeneratedRegex(@"^(?:0[xX])?[0-9a-fA-F]+$")]
    private static partial Regex PureHexRegex();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex PureDecimalRegex();

    public static string NormalizeTagId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        if (PureDecimalRegex().IsMatch(trimmed))
        {
            return trimmed.TrimStart('0') is { Length: > 0 } nonZero ? nonZero : "0";
        }

        if (DelimitedHexRegex().IsMatch(trimmed))
        {
            var hexPairs = Regex.Split(trimmed, @"[:\-\s]+");
            var bytes = hexPairs.Select(p => Convert.ToByte(p, 16)).ToArray();
            return BytesToRc522Decimal(bytes);
        }

        if (PureHexRegex().IsMatch(trimmed))
        {
            var hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? trimmed[2..]
                : trimmed;

            if (hex.Length % 2 == 0 && hex.Length >= 8)
            {
                var bytes = Enumerable.Range(0, hex.Length / 2)
                    .Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16))
                    .ToArray();
                return BytesToRc522Decimal(bytes);
            }
        }

        return trimmed;
    }

    private static string BytesToRc522Decimal(byte[] uidBytes)
    {
        // Append MFRC522 BCC (XOR checksum) for 4-byte UIDs or take first 5 bytes as big-endian unsigned integer
        byte[] effective;
        if (uidBytes.Length == 4)
        {
            byte bcc = (byte)(uidBytes[0] ^ uidBytes[1] ^ uidBytes[2] ^ uidBytes[3]);
            effective = [uidBytes[0], uidBytes[1], uidBytes[2], uidBytes[3], bcc];
        }
        else if (uidBytes.Length >= 5)
        {
            effective = uidBytes[..5];
        }
        else
        {
            effective = uidBytes;
        }

        BigInteger value = 0;
        foreach (var b in effective)
        {
            value = (value << 8) | b;
        }
        return value.ToString();
    }
}
