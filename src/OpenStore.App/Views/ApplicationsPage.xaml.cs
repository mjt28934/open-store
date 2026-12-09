using Microsoft.UI.Xaml.Controls;
using OpenStore.App.ViewModels;

namespace OpenStore.App.Views;

public sealed partial class ApplicationsPage : Page
{
    public ApplicationsPage()
    {
        InitializeComponent();
    }

    public ApplicationsViewModel ViewModel => (ApplicationsViewModel)DataContext;
}
