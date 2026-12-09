using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStore.App.ViewModels;
using OpenStore.Core.Updates;

namespace OpenStore.App.Views;

public sealed partial class UpdatesPage : Page
{
    public UpdatesPage()
    {
        InitializeComponent();
    }

    public UpdatesViewModel ViewModel => (UpdatesViewModel)DataContext;

    private void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is { } update) ViewModel.UpdateCommand.Execute(update);
    }

    private void OnIgnoreClick(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is { } update) ViewModel.IgnoreCommand.Execute(update);
    }

    private void OnDetailsClick(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is { } update) ViewModel.OpenDetailsCommand.Execute(update);
    }

    private static AppUpdate? Item(object sender) =>
        (sender as FrameworkElement)?.DataContext as AppUpdate;
}
