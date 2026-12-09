using Microsoft.UI.Xaml.Controls;
using OpenStore.App.ViewModels;

namespace OpenStore.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
    }

    public SettingsViewModel ViewModel => (SettingsViewModel)DataContext;
}
