using Microsoft.UI.Xaml.Media;
using OpenStore.Core.Services;

namespace OpenStore.App.Services;

/// <summary>
/// Deterministic monogram colours. Kept in one place so the card grid and the details
/// header give the same app the same tile colour.
/// </summary>
public static class MonogramPalette
{
    public static SolidColorBrush BrushFor(string name) =>
        new(FromHsl(IconService.HueFor(name), 0.30, 0.34));

    private static Windows.UI.Color FromHsl(double h, double s, double l)
    {
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = l - c / 2;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return Windows.UI.Color.FromArgb(255, (byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}
