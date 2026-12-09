using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStore.App.ViewModels;

namespace OpenStore.App.Views;

public sealed partial class DownloadsPage : Page
{
    public DownloadsPage()
    {
        InitializeComponent();
    }

    public DownloadsViewModel ViewModel => (DownloadsViewModel)DataContext;

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is OperationItem item)
        {
            ViewModel.CancelCommand.Execute(item);
        }
    }
}
