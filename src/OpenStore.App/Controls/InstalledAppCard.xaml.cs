using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OpenStore.Core.Models;

namespace OpenStore.App.Controls;

/// <summary>
/// Compact installed-app row with real actions. The parent page supplies the handlers so
/// this control stays free of view-model coupling.
/// </summary>
public sealed partial class InstalledAppCard : UserControl
{
    public static readonly DependencyProperty AppProperty = DependencyProperty.Register(
        nameof(App), typeof(InstalledApp), typeof(InstalledAppCard), new PropertyMetadata(null, OnAppChanged));

    public InstalledAppCard()
    {
        InitializeComponent();
    }

    public event EventHandler<InstalledApp>? LaunchRequested;
    public event EventHandler<InstalledApp>? UninstallRequested;
    public event EventHandler<InstalledApp>? UpdateRequested;
    public event EventHandler<InstalledApp>? DetailsRequested;

    public InstalledApp? App
    {
        get => (InstalledApp?)GetValue(AppProperty);
        set => SetValue(AppProperty, value);
    }

    private static void OnAppChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((InstalledAppCard)d).Refresh();

    private void Refresh()
    {
        var app = App;
        if (app is null) return;

        NameText.Text = app.Name;
        MetaText.Text = $"{app.VersionDisplay} · {app.SizeDisplay}";
        SourceText.Text = app.SourceLabel;
        Monogram.Text = app.Initials;
        MonogramTile.Background = new SolidColorBrush(FromHsl(HueFor(app.Name), 0.30, 0.34));

        var iconPath = app.IconPath;
        var hasIcon = !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath);
        IconImage.Visibility = hasIcon ? Visibility.Visible : Visibility.Collapsed;
        MonogramTile.Visibility = hasIcon ? Visibility.Collapsed : Visibility.Visible;
        Monogram.Visibility = hasIcon ? Visibility.Collapsed : Visibility.Visible;

        if (hasIcon)
        {
            try { IconImage.Source = new BitmapImage(new Uri(iconPath!)); }
            catch { IconImage.Visibility = Visibility.Collapsed; MonogramTile.Visibility = Visibility.Visible; Monogram.Visibility = Visibility.Visible; }
        }

        UpdateButton.Visibility = app.UpdateAvailable && !string.IsNullOrWhiteSpace(app.PackageId)
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateLabel.Text = app.LatestVersion is { Length: > 0 } latest ? $"Update to {latest}" : "Update";

        LaunchButton.IsEnabled = !string.IsNullOrWhiteSpace(app.ExecutePath);
        LaunchButton.Opacity = LaunchButton.IsEnabled ? 1 : 0.5;
        ToolTipService.SetToolTip(LaunchButton, app.ExecutePath ?? "No executable is registered for this app");
    }

    private void OnLaunch(object sender, RoutedEventArgs e)
    {
        if (App is not null) LaunchRequested?.Invoke(this, App);
    }

    private void OnUninstall(object sender, RoutedEventArgs e)
    {
        if (App is not null) UninstallRequested?.Invoke(this, App);
    }

    private void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (App is not null) UpdateRequested?.Invoke(this, App);
    }

    private void OnDetails(object sender, RoutedEventArgs e)
    {
        if (App is not null) DetailsRequested?.Invoke(this, App);
    }

    private static int HueFor(string name)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name));
        return hash[0] * 360 / 256;
    }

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
