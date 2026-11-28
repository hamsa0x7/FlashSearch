using System;
using System.Windows;
using System.Windows.Media;

namespace FlashSearch.App;

internal static class ThemeManager
{
    public const string MidnightSlate = "Midnight Slate";
    public const string ObsidianAmber = "Obsidian Amber";
    public const string SystemAuto = "System (Auto)";

    public static void ApplyTheme(string? themeName)
    {
        var resources = Application.Current?.Resources;
        if (resources is null) return;

        if (string.Equals(themeName, SystemAuto, StringComparison.OrdinalIgnoreCase))
        {
            var sysTheme = Wpf.Ui.Appearance.ApplicationThemeManager.GetSystemTheme();
            bool isDarkSystem = sysTheme != Wpf.Ui.Appearance.SystemTheme.Light;
            themeName = isDarkSystem ? ObsidianAmber : MidnightSlate;
        }

        bool isObsidian = string.Equals(themeName, ObsidianAmber, StringComparison.OrdinalIgnoreCase);

        if (isObsidian)
        {
            resources["WindowMicaOverlay"] = new SolidColorBrush(ColorFromHex("#F5121316"));
            resources["CardBackgroundDefault"] = new SolidColorBrush(ColorFromHex("#FF1B1C20"));
            resources["CardBackgroundSubtle"] = new SolidColorBrush(ColorFromHex("#FF16171A"));
            resources["CardBorderSubtle"] = new SolidColorBrush(ColorFromHex("#FF2A2C32"));
            resources["CardBorderDashed"] = new SolidColorBrush(ColorFromHex("#FF3B3E47"));

            resources["SearchBoxBackground"] = new SolidColorBrush(ColorFromHex("#FF18191D"));
            resources["SearchBoxBorder"] = new SolidColorBrush(ColorFromHex("#FF2E3038"));
            resources["SearchBoxFocusBorder"] = new SolidColorBrush(ColorFromHex("#FFD99B38"));

            resources["SearchResultFileName"] = new SolidColorBrush(ColorFromHex("#FFF4F4F5"));
            resources["SearchResultPath"] = new SolidColorBrush(ColorFromHex("#FFA1A1AA"));
            resources["SearchResultDate"] = new SolidColorBrush(ColorFromHex("#FF8A8A94"));
            resources["SearchResultSize"] = new SolidColorBrush(ColorFromHex("#FFD4D4D8"));

            resources["RowHoverBrush"] = new SolidColorBrush(ColorFromHex("#12FFFFFF"));
            resources["RowSelectedBrush"] = new SolidColorBrush(ColorFromHex("#24D99B38"));
            resources["RowSelectedBorder"] = new SolidColorBrush(ColorFromHex("#FFD99B38"));

            resources["FluentAccentBlue"] = new SolidColorBrush(ColorFromHex("#FFD99B38"));
            resources["FluentAccentCyan"] = new SolidColorBrush(ColorFromHex("#FFF59E0B"));
        }
        else
        {
            var overlay = new RadialGradientBrush
            {
                Center = new Point(0.72, 0.42),
                RadiusX = 0.92,
                RadiusY = 1.05
            };
            overlay.GradientStops.Add(new GradientStop(ColorFromHex("#D81C2840"), 0.0));
            overlay.GradientStops.Add(new GradientStop(ColorFromHex("#E6151E30"), 0.45));
            overlay.GradientStops.Add(new GradientStop(ColorFromHex("#F20F1624"), 1.0));
            resources["WindowMicaOverlay"] = overlay;

            resources["CardBackgroundDefault"] = new SolidColorBrush(ColorFromHex("#CC182334"));
            resources["CardBackgroundSubtle"] = new SolidColorBrush(ColorFromHex("#BF141E2E"));
            resources["CardBorderSubtle"] = new SolidColorBrush(ColorFromHex("#FF2B3E58"));
            resources["CardBorderDashed"] = new SolidColorBrush(ColorFromHex("#FF3E5472"));

            resources["SearchBoxBackground"] = new SolidColorBrush(ColorFromHex("#E0141E2E"));
            resources["SearchBoxBorder"] = new SolidColorBrush(ColorFromHex("#FF47607D"));
            resources["SearchBoxFocusBorder"] = new SolidColorBrush(ColorFromHex("#FF38BDF8"));

            resources["SearchResultFileName"] = new SolidColorBrush(ColorFromHex("#FFFFFFFF"));
            resources["SearchResultPath"] = new SolidColorBrush(ColorFromHex("#FFA7B5C8"));
            resources["SearchResultDate"] = new SolidColorBrush(ColorFromHex("#FF8798B0"));
            resources["SearchResultSize"] = new SolidColorBrush(ColorFromHex("#FFD7DFE9"));

            resources["RowHoverBrush"] = new SolidColorBrush(ColorFromHex("#14FFFFFF"));
            resources["RowSelectedBrush"] = new SolidColorBrush(ColorFromHex("#FF1C304B"));
            resources["RowSelectedBorder"] = new SolidColorBrush(ColorFromHex("#FF38BDF8"));

            resources["FluentAccentBlue"] = new SolidColorBrush(ColorFromHex("#FF0078D4"));
            resources["FluentAccentCyan"] = new SolidColorBrush(ColorFromHex("#FF38BDF8"));
        }
    }

    private static Color ColorFromHex(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
