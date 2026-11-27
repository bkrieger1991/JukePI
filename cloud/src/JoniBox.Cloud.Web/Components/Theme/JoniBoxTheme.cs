using MudBlazor;

namespace JoniBox.Cloud.Web.Components.Theme;

public static class JoniBoxTheme
{
    public static readonly MudTheme Theme = new()
    {
        PaletteDark = new PaletteDark
        {
            Primary = "#2B7DE9",
            PrimaryLighten = "#4694F5",
            PrimaryDarken = "#1F66C2",
            Secondary = "#7C5CFF",
            Tertiary = "#22C55E",
            Background = "#12151C",
            BackgroundGray = "#161A23",
            Surface = "#1B202B",
            DrawerBackground = "#161A23",
            DrawerText = "#E2E8F0",
            DrawerIcon = "#94A3B8",
            AppbarBackground = "#161A23",
            AppbarText = "#F1F5F9",
            TextPrimary = "#F1F5F9",
            TextSecondary = "#94A3B8",
            TextDisabled = "#64748B",
            ActionDefault = "#94A3B8",
            ActionDisabled = "#475569",
            Divider = "#2E374A",
            DividerLight = "#232A38",
            LinesDefault = "#2E374A",
            TableLines = "#232A38",
            Info = "#4694F5",
            Success = "#22C55E",
            Warning = "#F59E0B",
            Error = "#EF4444"
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "12px",
            DrawerWidthLeft = "268px"
        },
        Typography = new Typography
        {
            Default = new DefaultTypography
            {
                FontFamily = ["system-ui", "-apple-system", "BlinkMacSystemFont", "Segoe UI", "Roboto", "sans-serif"]
            }
        }
    };
}
