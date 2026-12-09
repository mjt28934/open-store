using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStore.App.ViewModels;

namespace OpenStore.App.Views;

public sealed partial class SourcesPage : Page
{
    public SourcesPage()
    {
        InitializeComponent();
    }

    public SourcesViewModel ViewModel => (SourcesViewModel)DataContext;

    private void OnSourceToggled(object sender, RoutedEventArgs e)
    {
        // Toggled also fires when IsOn is set from the binding after a save. Acting on that
        // would re-enter the command and flip the switch forever (it wrote settings in a loop),
        // so only forward real user changes.
        if (sender is not ToggleSwitch toggle || toggle.DataContext is not SourceRow row) return;
        if (toggle.IsOn == row.IsEnabled) return;
        ViewModel.ToggleCommand.Execute(row);
    }

    private void OnRemoveBucketClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string bucket)
        {
            ViewModel.RemoveBucketCommand.Execute(bucket);
        }
    }
}
