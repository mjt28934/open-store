using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace OpenStore.App.Converters;

/// <summary>Loads an image file path or URL into a BitmapImage, failing quietly when absent.</summary>
public sealed class ImageSourceConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        var source = value as string;
        if (string.IsNullOrWhiteSpace(source)) return null;

        try
        {
            if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                return new BitmapImage(uri) { DecodePixelWidth = 128 };
            }
            if (File.Exists(source))
            {
                return new BitmapImage(new Uri(source)) { DecodePixelWidth = 128 };
            }
        }
        catch
        {
            // A broken icon must never break a card.
        }
        return null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>Collapses an element when the bound value is null, false, or an empty string.</summary>
public sealed class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var visible = value switch
        {
            null => false,
            bool b => b,
            string s => !string.IsNullOrWhiteSpace(s),
            int i => i > 0,
            double d => d > 0,
            _ => true,
        };
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>Shows the element only when the bound value is null or empty (placeholder art).</summary>
public sealed class EmptyToVisibleConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var empty = value is null || (value is string s && string.IsNullOrWhiteSpace(s));
        return empty ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>True shows, false collapses. Handy for boolean view-model flags.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is bool b && b ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility v && v == Visibility.Visible;
}

/// <summary>True collapses, false shows — for "empty state" panels.</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is bool b && b ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>True when the icon path exists, so the monogram fallback can hide itself.</summary>
public sealed class HasIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var path = value as string;
        var exists = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        var invert = string.Equals(parameter as string, "invert", StringComparison.OrdinalIgnoreCase);
        return (exists ^ invert) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>True when the bound busy flag is false — for IsEnabled on buttons during work.</summary>
public sealed class NotBusyConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is not bool busy || !busy;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>Inverts a boolean, for enabling controls that mirror a disabled state.</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => value is bool b ? !b : true;
}

/// <summary>Formats a byte count using the app's compact size units.</summary>
public sealed class BytesConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is long bytes && bytes > 0) return Core.Models.InstalledApp.FormatBytes(bytes);
        return "Unknown";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>Renders a 0..1 or 0..100 progress value as a whole percentage string.</summary>
public sealed class PercentTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is double d) return $"{Math.Clamp(d, 0, 100):0}%";
        return string.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>Shows a relative age such as "2d ago" for an optional timestamp.</summary>
public sealed class RelativeTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not DateTimeOffset time) return string.Empty;
        var delta = DateTimeOffset.Now - time;
        if (delta.TotalMinutes < 1) return "just now";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes}m ago";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours}h ago";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays}d ago";
        return time.ToString("d MMM yyyy");
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>Picks a brush key by source name, so each source gets a stable neutral tag colour.</summary>
public sealed class SourceBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var key = (value as string) switch
        {
            "WinGet" => "SourceWinGetBrush",
            "Microsoft Store" => "SourceStoreBrush",
            "GitHub" => "SourceGitHubBrush",
            "Chocolatey" => "SourceChocolateyBrush",
            "Scoop" => "SourceScoopBrush",
            _ => "SubtleBrush",
        };
        try
        {
            return Application.Current.Resources[key];
        }
        catch
        {
            return new SolidColorBrush(Microsoft.UI.Colors.Gray);
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
