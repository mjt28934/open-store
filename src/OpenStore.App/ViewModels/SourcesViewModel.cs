using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.ViewModels;

/// <summary>
/// Sources page. Probes each integration live (WinGet version, Store source, Chocolatey
/// feed, GitHub rate limit, Scoop install), toggles them, and stores the GitHub token
/// through DPAPI. Nothing here is a static claim about availability.
/// </summary>
public sealed partial class SourcesViewModel : PageViewModel
{
    private readonly PackageCatalog _catalog;
    private readonly SettingsService _settings;
    private readonly OpenStore.Core.Security.SecureTokenStore _tokens;
    private readonly ILogger<SourcesViewModel> _logger;

    public SourcesViewModel(
        PackageCatalog catalog,
        SettingsService settings,
        OpenStore.Core.Security.SecureTokenStore tokens,
        ILogger<SourcesViewModel> logger)
    {
        _catalog = catalog;
        _settings = settings;
        _tokens = tokens;
        _logger = logger;
    }

    public ObservableCollection<SourceRow> Sources { get; } = new();
    public ObservableCollection<string> ScoopBuckets { get; } = new();

    [ObservableProperty]
    private bool _hasCustomBuckets;

    [ObservableProperty]
    private string _githubTokenInput = string.Empty;

    [ObservableProperty]
    private bool _hasStoredToken;

    [ObservableProperty]
    private string _tokenStatus = "No token stored. Anonymous GitHub requests are limited to 60 per hour.";

    [ObservableProperty]
    private string _scoopBucketInput = string.Empty;

    [ObservableProperty]
    private string _summary = "Checking source availability...";

    public override async Task InitializeAsync()
    {
        HasStoredToken = _tokens.HasToken;
        TokenStatus = HasStoredToken
            ? "A token is stored with Windows DPAPI for this user."
            : "No token stored. Anonymous GitHub requests are limited to 60 per hour.";
        ReloadBuckets();
        await RefreshAsync();
    }

    private void ReloadBuckets()
    {
        ScoopBuckets.Clear();
        foreach (var bucket in _settings.Current.CustomScoopBuckets) ScoopBuckets.Add(bucket);
        HasCustomBuckets = ScoopBuckets.Count > 0;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await RunAsync(async () =>
        {
            var rows = new List<SourceRow>();
            foreach (var kind in Enum.GetValues<PackageSourceKind>())
            {
                if (kind == PackageSourceKind.Manual) continue;
                var source = _catalog.GetSource(kind);
                if (source is null) continue;

                try
                {
                    var status = await source.GetStatusAsync();
                    status.IsEnabled = _catalog.IsEnabled(kind);
                    rows.Add(new SourceRow(status, status.IsEnabled));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Status probe failed for {Source}", kind);
                    rows.Add(new SourceRow(new SourceInfo
                    {
                        Kind = kind,
                        Name = source.DisplayName,
                        Description = string.Empty,
                        IsAvailable = false,
                        StatusText = "Unreachable",
                        DetailText = ex.Message,
                    }, _catalog.IsEnabled(kind)));
                }
            }

            Sources.Clear();
            foreach (var row in rows) Sources.Add(row);

            var enabled = rows.Count(r => r.IsEnabled);
            var available = rows.Count(r => r.Info.IsAvailable);
            Summary = $"{enabled} of {rows.Count} sources enabled · {available} reachable right now";
        }, "Probing sources...");
    }

    [RelayCommand]
    private async Task ToggleAsync(SourceRow? row)
    {
        if (row is null) return;
        var enabled = !row.IsEnabled;
        await _settings.UpdateAsync(s =>
        {
            switch (row.Info.Kind)
            {
                case PackageSourceKind.WinGet: s.EnableWinGet = enabled; break;
                case PackageSourceKind.MicrosoftStore: s.EnableMicrosoftStore = enabled; break;
                case PackageSourceKind.Chocolatey: s.EnableChocolatey = enabled; break;
                case PackageSourceKind.GitHub: s.EnableGitHub = enabled; break;
                case PackageSourceKind.Scoop: s.EnableScoop = enabled; break;
            }
        });
        row.IsEnabled = enabled;
        var count = Sources.Count(r => r.IsEnabled);
        Summary = $"{count} of {Sources.Count} sources enabled";
    }

    [RelayCommand]
    private async Task SaveTokenAsync()
    {
        var token = GithubTokenInput.Trim();
        if (token.Length == 0)
        {
            TokenStatus = "Enter a token first, or clear the stored one.";
            return;
        }

        try
        {
            _tokens.SaveToken(token);
            await _settings.UpdateAsync(s => s.UseGitHubToken = true);
            HasStoredToken = true;
            GithubTokenInput = string.Empty;
            TokenStatus = "Token saved with Windows DPAPI for this user.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save GitHub token");
            TokenStatus = "The token could not be stored: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task ClearTokenAsync()
    {
        _tokens.ClearToken();
        await _settings.UpdateAsync(s => s.UseGitHubToken = false);
        HasStoredToken = false;
        TokenStatus = "Token cleared. Anonymous requests are limited to 60 per hour.";
    }

    [RelayCommand]
    private void OpenTokenPage() => OpenUrl("https://github.com/settings/tokens/new?scopes=public_repo&description=Open%20Store");

    [RelayCommand]
    private async Task AddBucketAsync()
    {
        var bucket = ScoopBucketInput.Trim();
        if (bucket.Length == 0) return;
        if (!bucket.Contains('/'))
        {
            TokenStatus = "Buckets are written as owner/repository, for example \"myorg/my-bucket\".";
            return;
        }

        await _settings.UpdateAsync(s =>
        {
            if (!s.CustomScoopBuckets.Contains(bucket, StringComparer.OrdinalIgnoreCase)) s.CustomScoopBuckets.Add(bucket);
        });
        ScoopBucketInput = string.Empty;
        ReloadBuckets();
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task RemoveBucketAsync(string? bucket)
    {
        if (string.IsNullOrWhiteSpace(bucket)) return;
        await _settings.UpdateAsync(s => s.CustomScoopBuckets.RemoveAll(b => string.Equals(b, bucket, StringComparison.OrdinalIgnoreCase)));
        ReloadBuckets();
        await RefreshAsync();
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not open {Url}", url);
        }
    }
}

public sealed partial class SourceRow : ObservableObject
{
    public SourceRow(SourceInfo info, bool enabled)
    {
        Info = info;
        IsEnabled = enabled;
    }

    public SourceInfo Info { get; }

    public string Name => Info.Name;
    public string Description => Info.Description;
    public string StatusText => Info.StatusText ?? (Info.IsAvailable ? "Available" : "Unavailable");
    public string? DetailText => Info.DetailText;
    public string? Version => Info.Version;
    public string Glyph => string.IsNullOrWhiteSpace(Info.Glyph) ? "\uE7B8" : Info.Glyph;
    public bool IsAvailable => Info.IsAvailable;
    public bool IsBuiltIn => Info.IsBuiltIn;
    public string AvailabilityText => Info.IsAvailable ? "Reachable" : "Offline";

    [ObservableProperty]
    private bool _isEnabled;
}
