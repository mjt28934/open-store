using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using OpenStore.App.Services;
using OpenStore.App.ViewModels;
using OpenStore.Core.Models;

namespace OpenStore.App.Views;

/// <summary>
/// The shell window. Hosts the sidebar, global search and page frame. Page view models are
/// created through the navigation service and cached per tab so switching back keeps state.
/// </summary>
public sealed partial class MainWindow
{
    private readonly ShellViewModel _shell;
    private readonly NavigationService _navigation;
    private readonly Dictionary<string, PageViewModel> _viewModels = new(StringComparer.OrdinalIgnoreCase);

    private bool _suppressSelection;

    public MainWindow()
    {
        InitializeComponent();

        _shell = App.Services.GetRequiredService<ShellViewModel>();
        _navigation = App.Services.GetRequiredService<NavigationService>();

        RootGrid.DataContext = _shell;
        _navigation.Navigated += OnNavigated;
        _shell.PropertyChanged += OnShellPropertyChanged;

        ExtendsContentIntoTitleBar = true;
        // NavigationView/Frame default to an entrance transition; with the window pinned and
        // resized during startup it can settle at a non-zero offset. Pages are instant anyway.
        ContentFrame.ContentTransitions = null;
        _navigation.Navigate("home");
        SelectNavigationItem("home");

        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        await _shell.InitializeAsync();

        var settings = App.Services.GetRequiredService<OpenStore.Core.Services.SettingsService>();
        App.Services.GetRequiredService<AppWindowService>().ApplyTheme(settings.Current.Theme);

        if (settings.Current.AutoCheckForUpdates)
        {
            _ = _shell.CheckForUpdatesAsync(silent: true);
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.NotificationCount):
                NotificationDot.Visibility = _shell.NotificationCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                break;
            case nameof(ShellViewModel.UpdateCount):
                UpdateBadgeText.Text = _shell.UpdateCount > 0 ? $"Updates ({_shell.UpdateCount})" : "Updates";
                break;
        }
    }

    private void OnNavigated(object? sender, NavigationRequest e)
    {
        SelectNavigationItem(e.Route);
        HostPage(e.Route, e.Parameter);
    }

    private void SelectNavigationItem(string route)
    {
        if (route == "details") return; // the details page keeps the current tab highlighted

        var items = Nav.MenuItems.OfType<NavigationViewItem>()
            .Concat(Nav.FooterMenuItems.OfType<NavigationViewItem>());

        foreach (var item in items)
        {
            if (!string.Equals(item.Tag as string, route, StringComparison.OrdinalIgnoreCase)) continue;
            _suppressSelection = true;
            Nav.SelectedItem = item;
            _suppressSelection = false;
            return;
        }
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressSelection) return;
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            _navigation.Navigate(tag);
        }
    }

    private void HostPage(string route, object? parameter)
    {
        try
        {
            var pageType = _navigation.ResolvePageType(route);

            PageViewModel vm;
            if (route == "details")
            {
                vm = _navigation.CreateViewModel("details", parameter);
            }
            else if (_viewModels.TryGetValue(route, out var cached))
            {
                vm = cached;
                if (vm is DiscoverViewModel discover && parameter is string text && text.Length > 0)
                {
                    discover.SetInitialQuery(text);
                }
            }
            else
            {
                vm = _navigation.CreateViewModel(route, parameter);
                _viewModels[route] = vm;
            }

            var page = (Page)Activator.CreateInstance(pageType)!;
            page.DataContext = vm;
            ContentFrame.Content = page;

            _ = vm.EnsureInitializedAsync();
            UpdateTitle(route, parameter);
        }
        catch (Exception ex)
        {
            App.Services.GetRequiredService<ILogger<MainWindow>>().LogError(ex, "Navigation failed for {Route}", route);
            App.Services.GetRequiredService<AppWindowService>().ReportError(ex);
        }
    }

    private static void UpdateTitle(string route, object? parameter)
    {
        var title = route == "details" && parameter is DetailsRequest request
            ? request.Name ?? "Application"
            : ShellViewModel.TitleFor(route);
        App.Services.GetRequiredService<AppWindowService>().SetTitle($"{title} — Open Store");
    }

    // --- global search ---------------------------------------------------

    private void OnGlobalSearchSubmit(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var text = args.QueryText?.Trim() ?? string.Empty;
        if (text.Length == 0) return;
        if (args.ChosenSuggestion is string suggestion) text = suggestion;
        _navigation.Navigate("discover", text);
    }

    private void OnGlobalSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        var text = sender.Text.Trim();
        if (text.Length < 2)
        {
            sender.ItemsSource = null;
            return;
        }

        _ = SearchSuggestionsAsync(sender, text);
    }

    private async Task SearchSuggestionsAsync(AutoSuggestBox box, string text)
    {
        try
        {
            var catalog = App.Services.GetRequiredService<OpenStore.Core.Services.PackageCatalog>();
            var result = await catalog.SearchAsync(new SearchQuery { Text = text, Limit = 6 });
            box.ItemsSource = result.Packages.Select(p => p.Name).Distinct().ToList();
        }
        catch
        {
            box.ItemsSource = null;
        }
    }

    // --- title bar actions ------------------------------------------------

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        ShellProgress.Visibility = Visibility.Visible;
        try
        {
            await _shell.CheckForUpdatesAsync(silent: false);
        }
        finally
        {
            ShellProgress.Visibility = Visibility.Collapsed;
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void OnNotificationsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new NotificationsDialog
        {
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
        await _shell.RefreshCountsAsync();
    }
}
