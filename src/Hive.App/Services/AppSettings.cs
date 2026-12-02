using System.Text.Json;
using Cordon.Shared.Windows;

namespace Hive.App.Services;

public sealed class AppSettings
{
    public const string DefaultBaseUrl = "https://localhost:5001";
    public const int DefaultTimeoutSeconds = 15;

    private static readonly JsonSerializerOptions SaveJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public string BaseUrl { get; private set; } = DefaultBaseUrl;

    /// <summary>True when the URL came from appsettings.json, user settings, or the Settings page.</summary>
    public bool IsBaseUrlExplicitlyConfigured { get; private set; }

    /// <summary>
    /// Zero-touch provisioning: when no URL was configured explicitly, use the server URL the local agent is
    /// enrolled against. Session-only (never persisted), so re-enrolling the agent elsewhere just works.
    /// </summary>
    public bool TryApplyAgentProvidedBaseUrl(string? agentBaseUrl)
    {
        if (IsBaseUrlExplicitlyConfigured ||
            string.IsNullOrWhiteSpace(agentBaseUrl) ||
            !Uri.TryCreate(agentBaseUrl.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        BaseUrl = uri.ToString().TrimEnd('/');
        return true;
    }
    public int RequestTimeoutSeconds { get; private set; } = DefaultTimeoutSeconds;
    public bool EnableExperimentalTaskbarDocking { get; set; } = false;
    public UiPreferencesSnapshot UiPreferences { get; set; } = new();

    public event EventHandler? PreferencesChanged;

    private static string UserSettingsPath =>
        Path.Combine(DpapiStorageHelper.DefaultAppDataDirectory, "user-settings.json");

    public bool IsCompactDensity =>
        string.Equals(UiPreferences.UiDensity, UiPreferencesSnapshot.DensityCompact, StringComparison.OrdinalIgnoreCase);

    public void UpdateUiPreferences(UiPreferencesSnapshot next)
    {
        UiPreferences = (next ?? new UiPreferencesSnapshot()).Normalize();
        PreferencesChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool TrySetBaseUrl(string? candidateUrl, out string? validationError)
    {
        if (string.IsNullOrWhiteSpace(candidateUrl))
        {
            validationError = "Server URL cannot be empty.";
            return false;
        }

        if (!Uri.TryCreate(candidateUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            validationError = "Enter a valid HTTP or HTTPS LAN URL (for example, https://localhost:5001).";
            return false;
        }

        BaseUrl = uri.ToString().TrimEnd('/');
        IsBaseUrlExplicitlyConfigured = true;
        validationError = null;
        return true;
    }

    public static AppSettings Load()
    {
        var settings = new AppSettings();
        var configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        ApplySettingsFile(settings, configPath);
        ApplySettingsFile(settings, UserSettingsPath);
        return settings;
    }

    public void Save()
    {
        try
        {
            var normalizedUi = UiPreferences.Normalize();
            UiPreferences = normalizedUi;

            var directory = Path.GetDirectoryName(UserSettingsPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var payload = new PersistedAppSettings(
                new PersistedHiveServerSection(
                    // Never persist an agent-provided URL; it must keep tracking the agent's enrollment.
                    IsBaseUrlExplicitlyConfigured ? BaseUrl : null,
                    RequestTimeoutSeconds,
                    EnableExperimentalTaskbarDocking),
                EnableExperimentalTaskbarDocking,
                normalizedUi);

            var json = JsonSerializer.Serialize(payload, SaveJsonOptions);
            var tempPath = $"{UserSettingsPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, UserSettingsPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep in-memory settings active if local user settings cannot be persisted.
        }
    }

    private static void ApplySettingsFile(AppSettings settings, string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            using var stream = File.OpenRead(filePath);
            using var doc = JsonDocument.Parse(stream);

            if (doc.RootElement.TryGetProperty("HiveServer", out var serverSection))
            {
                if (serverSection.TryGetProperty("BaseUrl", out var urlProp) &&
                    urlProp.ValueKind == JsonValueKind.String &&
                    settings.TrySetBaseUrl(urlProp.GetString(), out _) &&
                    string.Equals(settings.BaseUrl, DefaultBaseUrl, StringComparison.OrdinalIgnoreCase))
                {
                    // Earlier builds persisted the built-in default on every save; it is not an explicit choice
                    // and must not block agent-provided server URLs.
                    settings.IsBaseUrlExplicitlyConfigured = false;
                }

                if (serverSection.TryGetProperty("RequestTimeoutSeconds", out var timeoutProp) &&
                    timeoutProp.TryGetInt32(out var timeout) &&
                    timeout is >= 3 and <= 120)
                {
                    settings.RequestTimeoutSeconds = timeout;
                }

                if (serverSection.TryGetProperty("EnableExperimentalTaskbarDocking", out var serverDockProp) &&
                    serverDockProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    settings.EnableExperimentalTaskbarDocking = serverDockProp.GetBoolean();
                }
            }

            if (doc.RootElement.TryGetProperty("EnableExperimentalTaskbarDocking", out var rootDockProp) &&
                rootDockProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.EnableExperimentalTaskbarDocking = rootDockProp.GetBoolean();
            }

            if (doc.RootElement.TryGetProperty("UiPreferences", out _))
            {
                settings.UiPreferences = UiPreferencesSnapshot.FromJsonElement(doc.RootElement);
            }
        }
        catch
        {
            // Fall back to safe LAN defaults if local settings cannot be parsed.
        }
    }

    private sealed record PersistedHiveServerSection(
        string? BaseUrl,
        int RequestTimeoutSeconds,
        bool EnableExperimentalTaskbarDocking);

    private sealed record PersistedAppSettings(
        PersistedHiveServerSection HiveServer,
        bool EnableExperimentalTaskbarDocking,
        UiPreferencesSnapshot UiPreferences);
}
