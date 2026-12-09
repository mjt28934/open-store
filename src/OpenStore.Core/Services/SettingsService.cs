using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Models;

namespace OpenStore.Core.Services;

/// <summary>JSON-backed settings store with debounced atomic writes.</summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly ILogger<SettingsService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AppSettings _current = new();

    public SettingsService(ILogger<SettingsService> logger)
    {
        _logger = logger;
        Load();
    }

    public AppSettings Current => _current;

    public string SettingsPath => Path.Combine(AppSettings.AppDataDirectory, "settings.json");

    public event EventHandler? SettingsChanged;

    private void Load()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.AppDataDirectory);
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                _current = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read settings; using defaults");
            _current = new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _current = settings;
            Directory.CreateDirectory(AppSettings.AppDataDirectory);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var temp = SettingsPath + ".tmp";
            await File.WriteAllTextAsync(temp, json, ct).ConfigureAwait(false);

            // Atomic-ish replace; File.Replace keeps the old copy if the write fails.
            if (File.Exists(SettingsPath))
            {
                File.Replace(temp, SettingsPath, null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, SettingsPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save settings");
            throw;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies a change through a mutation delegate and persists it.</summary>
    public async Task UpdateAsync(Action<AppSettings> mutate, CancellationToken ct = default)
    {
        var clone = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(_current, JsonOptions), JsonOptions)!;
        mutate(clone);
        await SaveAsync(clone, ct).ConfigureAwait(false);
    }

    /// <summary>Writes the live settings instance to disk after in-place edits from the UI.</summary>
    public async Task PersistAsync(CancellationToken ct = default)
    {
        var clone = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(_current, JsonOptions), JsonOptions)!;
        await SaveAsync(clone, ct).ConfigureAwait(false);
    }

    /// <summary>Absolute path of the JSON settings file, for the "open settings folder" action.</summary>
    public string DataDirectory => AppSettings.AppDataDirectory;

    public void NotifyChanged() => SettingsChanged?.Invoke(this, EventArgs.Empty);
}
