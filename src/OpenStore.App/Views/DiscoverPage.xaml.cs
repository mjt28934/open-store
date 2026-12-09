using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStore.App.ViewModels;

namespace OpenStore.App.Views;

public sealed partial class DiscoverPage : Page
{
    public DiscoverPage()
    {
        InitializeComponent();
    }

    private DiscoverViewModel ViewModel => (DiscoverViewModel)DataContext;

    private void OnSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceFilter filter }) return;
        if (filter.IsSelected)
        {
            ViewModel.ClearSourcesCommand.Execute(null);
        }
        else
        {
            ViewModel.ToggleSourceCommand.Execute(filter);
        }
    }
}
