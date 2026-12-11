using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Foundation.Collections;
using Windows.Storage;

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
    private static string DesktopDataPath => Path.Combine(Path.GetTempPath(), "eric", "ericworkhub");
    public static string SystemCachePath => CachePathOverride ?? (Distribution.IsStoreBuild ? ApplicationData.Current.LocalCacheFolder.Path : DesktopDataPath);
    internal static string LocalStatePath => CachePathOverride ?? (Distribution.IsStoreBuild ? ApplicationData.Current.LocalFolder.Path : DesktopDataPath);
    internal static string TemporaryPath => CachePathOverride ?? (Distribution.IsStoreBuild ? ApplicationData.Current.TemporaryFolder.Path : DesktopDataPath);
    internal static string LogFailurePath => Path.Combine(Distribution.IsStoreBuild ? TemporaryPath : Path.GetTempPath(), "ericworkhub-log-error.txt");
    internal static IPropertySet PackageSettings => ApplicationData.Current.LocalSettings.Values;
    public static AppSettings Settings { get; } = new();
    public static DocumentOpeningMode DocumentOpening { get; private set; }
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            if (Distribution.IsStoreBuild)
            {
                PackageSettings.TryGetValue(PreferencesValue, out object? value);
                DocumentOpening = ReadDocumentOpening(value as string);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
                DocumentOpening = ReadDocumentOpening(key?.GetValue(PreferencesValue) as string);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException)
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
            if (Distribution.IsStoreBuild) PackageSettings[PreferencesValue] = value;
            else
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
                key.SetValue(PreferencesValue, value);
            }
            DocumentOpening = mode;
            LogService.Write("Config", $"Document opening preference saved mode={mode}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException)
        {
            LogService.Write("Config", "Document opening preference save failed", ex, level: LogService.LogLevel.Warn);
            return false;
        }
    }
}
