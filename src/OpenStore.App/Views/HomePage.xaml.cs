using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStore.App.ViewModels;
using OpenStore.Core.Updates;

namespace OpenStore.App.Views;

public sealed partial class HomePage : Page
{
    public HomePage()
    {
        InitializeComponent();
    }

    public HomeViewModel ViewModel => (HomeViewModel)DataContext;

    private void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AppUpdate update) return;
        var window = App.Services.GetRequiredService<Services.AppWindowService>();
        window.Window?.DispatcherQueue.TryEnqueue(() => ViewModel.ApplyUpdateCommand.Execute(update));
    }
}
