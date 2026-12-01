namespace JukePI.Pi.Core;

/// <summary>
/// Maps UI virtual volume (0..100) through max_hardware_limit (1..100) to protect speaker/ear safety.
/// </summary>
public static class VolumeScaler
{
    public static double VirtualToRealVolume(double virtualVolume, int maxHardwareLimit)
    {
        var clampedVirtual = Math.Clamp(virtualVolume, 0.0, 100.0);
        var clampedLimit = Math.Clamp(maxHardwareLimit, 1, 100);
        return Math.Round(clampedVirtual * (clampedLimit / 100.0), 2);
    }

    public static double RealToVirtualVolume(double realVolume, int maxHardwareLimit)
    {
        var clampedLimit = Math.Clamp(maxHardwareLimit, 1, 100);
        var clampedReal = Math.Clamp(realVolume, 0.0, clampedLimit);
        return Math.Round((clampedReal / clampedLimit) * 100.0, 2);
    }
}
