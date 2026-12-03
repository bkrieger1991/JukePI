using JukePI.Shared.Dtos;

namespace JukePI.Pi.Core;

public sealed class RfidReaderProbes
{
    public Func<RfidConfigDto, IRfidReader?> TryCreateUsbHid { get; init; } = UsbHidRfidReader.TryOpen;
    public Func<RfidConfigDto, IRfidReader?> TryCreateUsbSerial { get; init; } = UsbSerialRfidReader.TryOpen;
    public Func<IRfidReader?> TryCreateRc522 { get; init; } = TryOpenRc522;
    public Func<string?, IRfidReader?> CreateSimulated { get; init; } = mockFile => new SimulatedRfidReader(mockFile);

    private static IRfidReader? TryOpenRc522()
    {
        try
        {
            return new Mfrc522HardwareReader();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[RFID] RC522 initialization skipped: {ex.Message}");
            return null;
        }
    }
}

public static class RfidReaderFactory
{
    public static IRfidReader? CreateReader(
        RfidConfigDto? config,
        bool enableSimulator = false,
        string? mockFilePath = null,
        RfidReaderProbes? probes = null)
    {
        var effectiveProbes = probes ?? new RfidReaderProbes();
        if (enableSimulator || !string.IsNullOrWhiteSpace(mockFilePath))
            return effectiveProbes.CreateSimulated(mockFilePath);

        var cfg = config ?? new RfidConfigDto();
        cfg.ClampAndNormalize();

        return cfg.Reader switch
        {
            "simulated" => null,
            "rc522" => effectiveProbes.TryCreateRc522(),
            "usb-hid" => effectiveProbes.TryCreateUsbHid(cfg),
            "usb-serial" => effectiveProbes.TryCreateUsbSerial(cfg),
            _ => effectiveProbes.TryCreateUsbHid(cfg)
                 ?? effectiveProbes.TryCreateUsbSerial(cfg)
                 ?? effectiveProbes.TryCreateRc522()
        };
    }
}

internal static class UsbDiscoveryHelpers
{
    public static bool MatchesUsbFilter(RfidConfigDto config, string? vendor, string? product)
    {
        if (!string.IsNullOrEmpty(config.VendorId) &&
            !string.Equals(config.VendorId, vendor, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(config.ProductId) &&
            !string.Equals(config.ProductId, product, StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    public static string? NormalizeSysfsHex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];

        return trimmed.PadLeft(4, '0').ToLowerInvariant();
    }

    public static bool ContainsAnyKeyword(string haystack, string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (haystack.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
