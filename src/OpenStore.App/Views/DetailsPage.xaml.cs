using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OpenStore.App.Services;
using OpenStore.App.ViewModels;
using OpenStore.Core.Services;

namespace OpenStore.App.Views;

public sealed partial class DetailsPage : Page
{
    public DetailsPage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    public DetailsViewModel ViewModel => (DetailsViewModel)DataContext;

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (args.NewValue is not DetailsViewModel viewModel) return;
        viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateIcon(viewModel);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DetailsViewModel.Package)) return;
        if (sender is DetailsViewModel viewModel) UpdateIcon(viewModel);
    }

    /// <summary>
    /// Shows the real icon when the source provided one and a deterministic monogram tile
    /// otherwise, so the header is never an empty square.
    /// </summary>
    private void UpdateIcon(DetailsViewModel viewModel)
    {
        var package = viewModel.Package;
        if (package is null) return;

        Monogram.Text = IconService.Initials(package.Name);
        MonogramTile.Background = MonogramPalette.BrushFor(package.Name);

        var hasIcon = !string.IsNullOrWhiteSpace(package.IconPath) && File.Exists(package.IconPath);
        if (hasIcon)
        {
            try
            {
                IconImage.Source = new BitmapImage(new Uri(package.IconPath!));
            }
            catch
            {
                hasIcon = false;
            }
        }

        IconImage.Visibility = hasIcon ? Visibility.Visible : Visibility.Collapsed;
        MonogramTile.Visibility = hasIcon ? Visibility.Collapsed : Visibility.Visible;
        Monogram.Visibility = hasIcon ? Visibility.Collapsed : Visibility.Visible;
    }
}
