using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStore.Core.Services;

namespace OpenStore.App.Views;

/// <summary>Activity feed dialog: install, update and download events with timestamps.</summary>
public sealed partial class NotificationsDialog : ContentDialog
{
    public NotificationsDialog()
    {
        InitializeComponent();
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var notifications = App.Services.GetRequiredService<NotificationService>();
        var items = await notifications.GetRecentAsync(40);

        ItemsHost.Children.Clear();
        if (items.Count == 0)
        {
            ItemsHost.Children.Add(new TextBlock
            {
                Text = "No activity yet. Installs, updates and downloads will appear here.",
                Style = (Style)Application.Current.Resources["SecondaryText"],
                Margin = new Thickness(0, 12, 0, 0),
            });
            return;
        }

        foreach (var item in items)
        {
            var glyph = item.Kind.Contains("error") ? "\uEA39" : item.Kind.Contains("success") ? "\uE73E" : "\uE7C3";
            var colorKey = item.Kind.Contains("error") ? "ErrorBrush" : item.Kind.Contains("success") ? "SuccessBrush" : "TextSecondaryBrush";

            var row = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 6, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new FontIcon
            {
                FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["IconFont"],
                Glyph = glyph,
                FontSize = 14,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[colorKey],
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 0, 0),
            });

            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock
            {
                Text = item.Title,
                Style = (Style)Application.Current.Resources["CardTitle"],
                TextWrapping = TextWrapping.Wrap,
            });
            text.Children.Add(new TextBlock
            {
                Text = item.Message,
                Style = (Style)Application.Current.Resources["SecondaryText"],
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            var time = new TextBlock
            {
                Text = RelativeTime(item.CreatedAt),
                Style = (Style)Application.Current.Resources["CaptionText"],
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 0, 0),
            };
            Grid.SetColumn(time, 2);
            row.Children.Add(time);

            ItemsHost.Children.Add(row);
        }
    }

    private static string RelativeTime(DateTimeOffset time)
    {
        var delta = DateTimeOffset.Now - time;
        if (delta.TotalMinutes < 1) return "now";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes}m";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours}h";
        return $"{(int)delta.TotalDays}d";
    }

    private async void OnMarkAllRead(object sender, RoutedEventArgs e)
    {
        await App.Services.GetRequiredService<NotificationService>().MarkAllReadAsync();
        Hide();
    }
}
