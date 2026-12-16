using Microsoft.Win32;
using System.Text.Json;

namespace EricWorkHub;

internal sealed record AppSettings
{
    public bool UseInstalledAppsOnly { get; init; } = true;
    public int MaxCacheItems { get; init; } = 200;
    public int CacheMaxAgeDays { get; init; } = 90;
}

internal enum DocumentOpeningMode { SelectedPlatform, WindowsDefault }

internal static class ConfigService
{
    internal const string RegistryPath = InstallationPaths.RegistryRoot;
    private const string PreferencesValue = "InterfacePreferences";
    private sealed record StoredPreferences(DocumentOpeningMode DocumentOpening = DocumentOpeningMode.SelectedPlatform);

    internal static string? CachePathOverride { get; set; }
    public static string SystemCachePath => CachePathOverride ?? InstallationPaths.CacheDirectory;
    internal static string LogFailurePath => Path.Combine(InstallationPaths.CacheDirectory, "log-error.txt");
    public static AppSettings Settings { get; } = new();
    public static DocumentOpeningMode DocumentOpening { get; private set; }
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            DocumentOpening = ReadDocumentOpening(key?.GetValue(PreferencesValue) as string);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogService.Write("Config", "Document opening preference unavailable; default applied", ex, level: LogService.LogLevel.Warn);
        }
        LogService.Write("Config", "Automatic document sources initialized; installed applications only");
    }

    internal static DocumentOpeningMode ReadDocumentOpening(string? value)
    {
        var saved = value == null ? null : JsonSerializer.Deserialize<StoredPreferences>(value);
        return saved != null && Enum.IsDefined(saved.DocumentOpening) ? saved.DocumentOpening : DocumentOpeningMode.SelectedPlatform;
    }

    public static bool TrySaveDocumentOpening(DocumentOpeningMode mode)
    {
        if (mode == DocumentOpening) return true;
        try
        {
            string value = JsonSerializer.Serialize(new StoredPreferences(mode));
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue(PreferencesValue, value);
            DocumentOpening = mode;
            LogService.Write("Config", $"Document opening preference saved mode={mode}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogService.Write("Config", "Document opening preference save failed", ex, level: LogService.LogLevel.Warn);
            return false;
        }
    }
}
