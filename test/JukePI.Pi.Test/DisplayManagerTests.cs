using JukePI.Pi.Core;
using Xunit;

namespace JukePI.Pi.Test;

public class DisplayManagerTests
{
    [Fact]
    public void TryParseCmdlineVideoMode_ParsesCvt60HzToken()
    {
        const string cmdline =
            "console=tty3 root=PARTUUID=1234-02 rootfstype=ext4 quiet splash video=HDMI-A-1:800x480M@60";

        var ok = DisplayManager.TryParseCmdlineVideoMode(cmdline, out var mode);

        Assert.True(ok);
        Assert.Equal("HDMI-A-1", mode.Output);
        Assert.Equal(800, mode.Width);
        Assert.Equal(480, mode.Height);
        Assert.Equal("60", mode.RefreshHz);
        Assert.True(mode.UseCvt);
        Assert.Equal("800x480@60Hz", mode.ToWlrRandrModeSpec());
    }

    [Fact]
    public void TryParseCmdlineVideoMode_ParsesNonCvtWithOptions()
    {
        const string cmdline = "quiet video=HDMI-A-2:800x480@66.08,margin_bottom=0 splash";

        var ok = DisplayManager.TryParseCmdlineVideoMode(cmdline, out var mode);

        Assert.True(ok);
        Assert.Equal("HDMI-A-2", mode.Output);
        Assert.Equal(800, mode.Width);
        Assert.Equal(480, mode.Height);
        Assert.Equal("66.08", mode.RefreshHz);
        Assert.False(mode.UseCvt);
        Assert.Equal("800x480@66.08Hz", mode.ToWlrRandrModeSpec());
    }

    [Fact]
    public void TryParseCmdlineVideoMode_ReturnsFalseWhenAbsent()
    {
        const string cmdline = "console=tty3 quiet splash loglevel=3";

        var ok = DisplayManager.TryParseCmdlineVideoMode(cmdline, out _);

        Assert.False(ok);
    }
}
