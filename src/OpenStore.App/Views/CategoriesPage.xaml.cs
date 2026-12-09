using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OpenStore.App.ViewModels;

namespace OpenStore.App.Views;

public sealed partial class CategoriesPage : Page
{
    public CategoriesPage()
    {
        InitializeComponent();
    }

    public CategoriesViewModel ViewModel => (CategoriesViewModel)DataContext;

    private void OnCategoryTapped(object sender, TappedRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CategoryTile tile)
        {
            ViewModel.SelectCategoryCommand.Execute(tile);
        }
    }
}
