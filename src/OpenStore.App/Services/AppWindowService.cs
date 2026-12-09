using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStore.Core.Models;
using OpenStore.App.Views;
using Windows.Graphics;
using Windows.UI;

namespace OpenStore.App.Services;

/// <summary>Owns the main window, theme application, title bar and error surfacing.</summary>
public sealed class AppWindowService
{
    private MainWindow? _window;
    private ContentDialog? _errorDialog;

    public MainWindow? Window => _window;

    public event EventHandler<string>? NavigationRequested;

    public void Attach(MainWindow window)
    {
        _window = window;
        ConfigureTitleBar(window);
        ApplyTheme(Settings.Theme);
    }

    /// <summary>Sets the native window title shown in the taskbar and Alt+Tab.</summary>
    public void SetTitle(string title)
    {
        if (_window is not null) _window.Title = title;
    }

    private static void ConfigureTitleBar(MainWindow window)
    {
        var appWindow = window.AppWindow;
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;

        appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        appWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(24, 255, 255, 255);
        appWindow.TitleBar.ButtonPressedBackgroundColor = Color.FromArgb(40, 255, 255, 255);
        appWindow.TitleBar.ButtonForegroundColor = Color.FromArgb(255, 210, 210, 210);
        appWindow.TitleBar.ButtonHoverForegroundColor = Colors.White;
        appWindow.TitleBar.InactiveForegroundColor = Color.FromArgb(255, 150, 150, 150);

        if (window.Content is FrameworkElement root && root.FindName("AppTitleBar") is UIElement titleBar)
        {
            window.SetTitleBar(titleBar);
        }
    }

    public void ApplyTheme(AppTheme theme)
    {
        if (_window?.Content is FrameworkElement root)
        {
            root.RequestedTheme = theme switch
            {
                AppTheme.Light => ElementTheme.Light,
                AppTheme.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }
    }

    public void Resize(int width, int height)
    {
        if (_window is null) return;
        _window.AppWindow.Resize(new SizeInt32(width, height));
    }

    public void BringToFront()
    {
        if (_window is null) return;
        _window.Activate();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        Win32.SetForegroundWindow(hwnd);
    }

    public void RestoreAndFocus()
    {
        if (_window is null) return;
        if (_window.AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }
        BringToFront();
    }

    /// <summary>Brings the already-running instance to the foreground (second launch).</summary>
    public void FocusExisting() => RestoreAndFocus();

    public Core.Models.AppSettings Settings => App.Services.GetRequiredService<Core.Services.SettingsService>().Current;

    public async void ReportError(Exception exception)
    {
        try
        {
            if (_window?.Content is not FrameworkElement root) return;
            _errorDialog?.Hide();
            _errorDialog = new ContentDialog
            {
                Title = "Something went wrong",
                Content = new TextBlock
                {
                    Text = exception.Message,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 460,
                },
                CloseButtonText = "Dismiss",
                XamlRoot = root.XamlRoot,
                DefaultButton = ContentDialogButton.Close,
            };
            await _errorDialog.ShowAsync();
        }
        catch { /* never throw from an error path */ }
    }

    public void Navigate(string tag, object? parameter = null) => NavigationRequested?.Invoke(this, tag);
}

internal static class Win32
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);
}
