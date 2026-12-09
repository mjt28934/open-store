using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenStore.App.Services;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.Controls;

/// <summary>
/// Application card used in grids. Shows real icon art when available and a deterministic
/// monogram tile otherwise, so the grid never falls back to emoji or broken images.
/// Clicking the body opens the details page; the Install button runs the real install.
/// </summary>
public sealed partial class PackageCard : UserControl
{
    public static readonly DependencyProperty PackageProperty = DependencyProperty.Register(
        nameof(Package), typeof(Package), typeof(PackageCard), new PropertyMetadata(null, OnPackageChanged));

    public static readonly DependencyProperty IsInstalledProperty = DependencyProperty.Register(
        nameof(IsInstalled), typeof(bool), typeof(PackageCard), new PropertyMetadata(false, OnStateChanged));

    public static readonly DependencyProperty ShowInstallButtonProperty = DependencyProperty.Register(
        nameof(ShowInstallButton), typeof(bool), typeof(PackageCard), new PropertyMetadata(true, OnStateChanged));

    public static readonly DependencyProperty CompactModeProperty = DependencyProperty.Register(
        nameof(CompactMode), typeof(bool), typeof(PackageCard), new PropertyMetadata(false, OnStateChanged));

    private bool _busy;

    public PackageCard()
    {
        InitializeComponent();
    }

    public Package? Package
    {
        get => (Package?)GetValue(PackageProperty);
        set => SetValue(PackageProperty, value);
    }

    public bool IsInstalled
    {
        get => (bool)GetValue(IsInstalledProperty);
        set => SetValue(IsInstalledProperty, value);
    }

    public bool ShowInstallButton
    {
        get => (bool)GetValue(ShowInstallButtonProperty);
        set => SetValue(ShowInstallButtonProperty, value);
    }

    /// <summary>Shrinks padding for dense list rows.</summary>
    public bool CompactMode
    {
        get => (bool)GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    private static void OnPackageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((PackageCard)d).Refresh();
    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((PackageCard)d).Refresh();

    private void Refresh()
    {
        var package = Package;
        if (package is null) return;

        RootCard.MinHeight = CompactMode ? 96 : 168;
        RootCard.Padding = CompactMode ? new Thickness(12) : new Thickness(16);

        Monogram.Text = IconService.Initials(package.Name);
        MonogramTile.Background = MonogramPalette.BrushFor(package.Name);

        var hasIcon = !string.IsNullOrWhiteSpace(package.IconPath) && File.Exists(package.IconPath);
        IconImage.Visibility = hasIcon ? Visibility.Visible : Visibility.Collapsed;
        MonogramTile.Visibility = hasIcon ? Visibility.Collapsed : Visibility.Visible;
        Monogram.Visibility = hasIcon ? Visibility.Collapsed : Visibility.Visible;

        if (hasIcon)
        {
            try
            {
                IconImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(package.IconPath!));
            }
            catch
            {
                IconImage.Visibility = Visibility.Collapsed;
                MonogramTile.Visibility = Visibility.Visible;
                Monogram.Visibility = Visibility.Visible;
            }
        }

        var installed = IsInstalled || package.IsInstalled ||
                        package.InstallState is InstallState.Installed or InstallState.UpdateAvailable;

        InstallLabel.Text = package.InstallState switch
        {
            InstallState.UpdateAvailable => "Update",
            _ when installed => "Installed",
            _ => "Install",
        };
        InstallButton.Visibility = ShowInstallButton ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.IsEnabled = !installed && !_busy;
        BusyRing.IsActive = _busy;
        BusyRing.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.Visibility = _busy ? Visibility.Collapsed : InstallButton.Visibility;
    }

    private void OnPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        RootCard.Background = (Brush)Application.Current.Resources["CardHoverBrush"];
    }

    private void OnPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        RootCard.Background = (Brush)Application.Current.Resources["CardBrush"];
    }

    private void OnCardTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (Package is null || _busy) return;
        e.Handled = true;
        PackageActions.Open(Package);
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (Package is null || _busy) return;

        var package = Package;
        var isUpdate = package.InstallState == InstallState.UpdateAvailable ||
                       (!string.IsNullOrWhiteSpace(package.InstalledVersion) && package.InstalledVersion != package.Version);

        _busy = true;
        Refresh();
        try
        {
            var result = await PackageActions.InstallAsync(package, isUpdate);
            if (!result.Success && !result.UserCancelled)
            {
                App.Services.GetRequiredService<AppWindowService>().ReportError(
                    new InvalidOperationException(result.Message ?? "The operation did not complete."));
            }
        }
        finally
        {
            _busy = false;
            Refresh();
        }
    }
}
