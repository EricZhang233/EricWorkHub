using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EricWorkHub;

internal sealed class OperationService
{
    private const string ProjectUrl = "https://github.com/EricZhang233/EricWorkHub";
    private readonly HashSet<string> _opening = new(StringComparer.Ordinal);
    private readonly BoundedCache<string, long> _lastOpened = new(64);
    private readonly object _sync = new();
    private readonly Action<ProcessStartInfo> _start;
    private readonly Func<string, IReadOnlyList<DetectedApp>, string?> _openRegisteredDocument;
    private readonly Func<string, Task<bool>> _launchPackage;
    public OperationService(Action<ProcessStartInfo>? start = null, Func<string, IReadOnlyList<DetectedApp>, string?>? openRegisteredDocument = null,
        Func<string, Task<bool>>? launchPackage = null)
    {
        _start = start ?? LaunchService.Start;
        _openRegisteredDocument = openRegisteredDocument ?? WindowsDocumentAssociations.Open;
        _launchPackage = launchPackage ?? AppAvailability.LaunchPackageEntryAsync;
    }

    public Task<string?> OpenAppAsync(DetectedApp app) => OpenAsync("app:" + app.Key, async () =>
    {
        foreach (var target in app.Targets)
        {
            if (!target.IsAvailable) continue;
            if (target.Kind == AppTargetKind.Executable)
            {
                _start(new(target.Value) { UseShellExecute = true });
                return;
            }
            if (await _launchPackage(target.Value)) return;
        }
        throw new FileNotFoundException(Text.T("MissingApp"));
    }, "OpenFailed");
    public Task<string?> OpenDocumentAsync(RecentItem item, IAppPlatform? platform = null, IReadOnlyList<DetectedApp>? apps = null,
        DocumentOpeningMode mode = DocumentOpeningMode.SelectedPlatform)
    {
        var preferred = mode == DocumentOpeningMode.SelectedPlatform ? platform : null;
        return OpenAsync($"document:{preferred?.Info.Id}:{item.Identity}", () =>
        {
            var fallback = LaunchService.ForDocument(item.Location, item.AllowDirectory);
            if (preferred != null && apps != null && Path.IsPathFullyQualified(fallback.FileName)
                && TryOpenWithPlatform(item, fallback.FileName, preferred, apps)) return;
            _start(fallback);
        }, "OpenFailed");
    }
    public Task<string?> OpenContainingLocationAsync(RecentItem item) => OpenAsync("parent:" + item.Identity, () => DocumentActions.ContainingLocation(item), "OpenFailed");
    public Task<string?> OpenProjectAsync(bool releases) => OpenAsync(releases ? "releases" : "project",
        () => new(releases ? ProjectUrl + "/releases" : ProjectUrl) { UseShellExecute = true }, "OpenWebFailed");
    public Task<string?> OpenNewIssueAsync() => OpenAsync("new-issue",
        () => new(ProjectUrl + "/issues/new") { UseShellExecute = true }, "OpenWebFailed");
    public Task<string?> OpenStorePageAsync() => OpenAsync("store-page",
        () => new("ms-windows-store://pdp/?ProductId=9N7L931G375F") { UseShellExecute = true }, "OpenStorePageFailed");
    public Task<string?> OpenCacheAsync() => OpenAsync("cache", () =>
    {
        string directory = ConfigService.SystemCachePath;
        Directory.CreateDirectory(directory);
        return new(directory) { UseShellExecute = true };
    }, "OpenCacheFailed");

    private bool TryOpenWithPlatform(RecentItem item, string path, IAppPlatform platform, IReadOnlyList<DetectedApp> apps)
    {
        var appsOnTab = apps.Where(app => app.PlatformId == platform.Info.Id && app.IsInstalled)
            .OrderByDescending(app => app.Key == item.App)
            .ThenByDescending(app => item.AppKeys.Contains(app.Key, StringComparer.Ordinal))
            .ToArray();
        if (appsOnTab.Length == 0) return false;

        string? opened = item.AllowDirectory && Directory.Exists(path)
            ? OpenDirectoryDocument(path, platform.DirectoryDocumentApplication(item), appsOnTab)
            : _openRegisteredDocument(path, appsOnTab);
        if (opened == null) return false;
        LogService.Write("Launch", $"Document handed to selected platform app={opened} platform={platform.Info.Id}");
        return true;
    }

    private string? OpenDirectoryDocument(string path, string? key, IReadOnlyList<DetectedApp> apps)
    {
        var app = apps.FirstOrDefault(app => app.Key == key);
        if (app == null) return null;
        foreach (var target in app.Targets)
        {
            if (target.Kind != AppTargetKind.Executable || !target.IsAvailable) continue;
            try
            {
                _start(new ProcessStartInfo(target.Value) { UseShellExecute = false, ArgumentList = { path } });
                return app.Key;
            }
            catch (Exception ex) when (ex is Win32Exception or COMException or IOException or UnauthorizedAccessException)
            {
                LogService.Write("Launch", $"Directory project handler unavailable app={app.Key} error=0x{ex.HResult:X8}", level: LogService.LogLevel.Debug);
            }
        }
        return null;
    }

    private Task<string?> OpenAsync(string key, Func<ProcessStartInfo> create, string error) =>
        OpenAsync(key, () => _start(create()), error);

    private Task<string?> OpenAsync(string key, Action open, string error) => OpenAsync(key, () =>
    {
        open();
        return Task.CompletedTask;
    }, error);

    private async Task<string?> OpenAsync(string key, Func<Task> open, string error)
    {
        lock (_sync)
        {
            if (_opening.Contains(key) || (_lastOpened.TryGet(key, out var last) && Environment.TickCount64 - last < 1000)) return null;
            _opening.Add(key);
        }
        try
        {
            using var operation = LogService.StartOperation("Launch", "Open");
            await Task.Run(open);
            lock (_sync) _lastOpened.Set(key, Environment.TickCount64);
            LogService.Write("Launch", "Open request handed to Windows");
            return null;
        }
        catch (Exception ex)
        {
            LogService.Write("Launch", "Open failed", ex, level: LogService.LogLevel.Error);
            return ex is FileNotFoundException ? ex.Message : Text.T(error);
        }
        finally { lock (_sync) _opening.Remove(key); }
    }
}

internal static class LaunchService
{
    public static ProcessStartInfo ForDocument(string location, bool allowDirectory = false)
    {
        if (!DocumentLocation.TryParse(location, out var target, out var cloud)) throw new ArgumentException(Text.T("UnsupportedDocument"));
        if (!cloud && !DocumentLocation.IsNetwork(target) && DocumentLocation.Availability(target, allowDirectory) == FileAvailability.Missing)
            throw new FileNotFoundException(Text.T("MissingDocument"));
        return new(target) { UseShellExecute = true, ErrorDialog = false };
    }

    public static void Start(ProcessStartInfo info) { using var process = Process.Start(info); }
}
