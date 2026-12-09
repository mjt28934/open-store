using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStore.App.ViewModels;
using OpenStore.Core.Models;

namespace OpenStore.App.Views;

public sealed partial class InstalledPage : Page
{
    public InstalledPage()
    {
        InitializeComponent();
    }

    public InstalledViewModel ViewModel => (InstalledViewModel)DataContext;

    private void OnLaunchClick(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is { } app) ViewModel.LaunchCommand.Execute(app);
    }

    private void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is { } app) ViewModel.UninstallCommand.Execute(app);
    }

    private void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is { } app) ViewModel.UpdateCommand.Execute(app);
    }

    private void OnLocationClick(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is { } app) ViewModel.OpenLocationCommand.Execute(app);
    }

    private void OnDetailsClick(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is { } app) ViewModel.OpenDetailsCommand.Execute(app);
    }

    private static InstalledApp? Item(object sender) =>
        (sender as FrameworkElement)?.DataContext as InstalledApp;
}
