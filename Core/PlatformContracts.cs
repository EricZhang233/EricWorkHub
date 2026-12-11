using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Windows.Management.Deployment;

namespace EricWorkHub;

internal enum AppTargetKind { Executable, Package }

internal sealed record AppTarget(AppTargetKind Kind, string Value)
{
    public bool IsAvailable => Kind switch
    {
        AppTargetKind.Executable => AppAvailability.ExecutableExists(Value),
        AppTargetKind.Package => !string.IsNullOrWhiteSpace(Value),
        _ => false
    };
}

internal sealed record DetectedApp(string Key, string Name, string Description, IReadOnlyList<AppTarget> Targets, string? PlatformId = null)
{
    public bool IsInstalled => Targets.Any(target => target.IsAvailable);
    public string ToolTipText => string.IsNullOrWhiteSpace(Description) ? Name : Text.F("AppDescriptionTooltip", Name, Description);
}

internal sealed record AppPlatformInfo(string Id, int Order, string LabelKey, string? EmptyTextKey = null, string? DescriptionKey = null)
{
    public string Label => Text.TryGet(LabelKey, out var label) ? label : LabelKey;
    public string Description => DescriptionKey != null && Text.TryGet(DescriptionKey, out var description) ? description : Label;

    public string Tooltip(bool selected) => selected ? Description + Environment.NewLine + Text.T("PlatformManagerTooltip") : Description;
}
internal sealed record AppPlatformDetection(IReadOnlyList<DetectedApp> Apps, IReadOnlyList<string> Warnings);
internal sealed record ResolvedDocumentLocation(string Target, Uri Resource, bool IsCloud, string IdentityPrefix = "");
internal sealed record AppPlatformRecentSource(string Key, string Name, Func<List<RecentItem>, List<string>, CancellationToken, bool> Read,
    bool PreserveOnFailure = true);
internal sealed record AppPlatformProgress(string Message, double? Percent);
internal enum AppPlatformMessageKind { Info, Success, Error }
internal sealed record AppPlatformManagerResult(string? Message = null, AppPlatformMessageKind Kind = AppPlatformMessageKind.Info);

internal interface IAppPlatform
{
    AppPlatformInfo Info { get; }
    IReadOnlyDictionary<string, Dictionary<string, string>>? TextResources => null;
    Task<AppPlatformDetection> DetectApplicationsAsync(CancellationToken token);
    IEnumerable<AppPlatformRecentSource> GetRecentSources(AppSettings settings, IReadOnlyList<DetectedApp> apps, CancellationToken token);
    Task<AppPlatformManagerResult> OpenManagerAsync(CancellationToken token, IProgress<AppPlatformProgress> progress);
    string? ApplicationName(string key) => null;
    ResolvedDocumentLocation? ParseDocumentLocation(string location) => null;
    string? DocumentKind(RecentItem item) => null;
    string? DirectoryDocumentApplication(RecentItem item) => null;
    bool AllowsRecentWithoutInstalledApplication(string key) => false;
    RecentItem NormalizeRecentDocument(RecentItem item) => item;
}

internal sealed class AppPlatformCatalog
{
    public static AppPlatformCatalog Default { get; } = new(Discover());
    public IReadOnlyList<IAppPlatform> Platforms { get; }

    internal AppPlatformCatalog(IEnumerable<IAppPlatform> platforms) =>
        Platforms = platforms.OrderBy(platform => platform.Info.Order).ThenBy(platform => platform.Info.Id, StringComparer.Ordinal)
            .DistinctBy(platform => platform.Info.Id, StringComparer.Ordinal).ToArray();

    private static IEnumerable<IAppPlatform> Discover()
    {
        foreach (var type in typeof(IAppPlatform).Assembly.DefinedTypes.OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            if (type.IsAbstract || type.ContainsGenericParameters || !typeof(IAppPlatform).IsAssignableFrom(type)
                || type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) == null) continue;
            IAppPlatform? platform;
            try { platform = Activator.CreateInstance(type, nonPublic: true) as IAppPlatform; }
            catch (Exception ex)
            {
                LogService.Write("Platforms", $"Platform unavailable type={type.Name}", ex, level: LogService.LogLevel.Warn);
                continue;
            }
            if (platform != null) yield return platform;
        }
    }

    public IEnumerable<AppPlatformRecentSource> GetRecentSources(AppSettings settings, IReadOnlyList<DetectedApp> apps, CancellationToken token)
    {
        var grouped = apps.ToLookup(app => app.PlatformId, StringComparer.Ordinal);
        foreach (var platform in Platforms)
        {
            token.ThrowIfCancellationRequested();
            var sources = PrepareRecentSources(platform, settings, grouped[platform.Info.Id].ToArray(), token);
            foreach (var source in sources) yield return source with { Key = $"{platform.Info.Id}:{source.Key}" };
        }
    }

    private static IReadOnlyList<AppPlatformRecentSource> PrepareRecentSources(IAppPlatform platform, AppSettings settings,
        IReadOnlyList<DetectedApp> apps, CancellationToken token)
    {
        try { return platform.GetRecentSources(settings, apps, token).ToArray(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return [new("platform", platform.Info.Label, (_, _, _) => throw new InvalidOperationException("Platform sources unavailable", ex))];
        }
    }

    public string ApplicationName(string key) =>
        Platforms.Select(platform => platform.ApplicationName(key)).FirstOrDefault(name => name != null) ?? key;

    public ResolvedDocumentLocation? ParseDocumentLocation(string location) =>
        Platforms.Select(platform => platform.ParseDocumentLocation(location)).FirstOrDefault(resolved => resolved != null);

    public string? DocumentKind(RecentItem item) =>
        Platforms.Select(platform => platform.DocumentKind(item)).FirstOrDefault(kind => kind != null);

    public bool TryGetText(string language, string key, [NotNullWhen(true)] out string? value)
    {
        foreach (var platform in Platforms)
            if (platform.TextResources?.TryGetValue(language, out var resources) == true && resources.TryGetValue(key, out value)) return true;
        value = null;
        return false;
    }

    public bool AllowsRecentWithoutInstalledApplication(string key) =>
        Platforms.Any(platform => platform.AllowsRecentWithoutInstalledApplication(key));

    public RecentItem NormalizeRecentDocument(RecentItem item)
    {
        foreach (var platform in Platforms) item = platform.NormalizeRecentDocument(item);
        return item;
    }
}

#region Manager progress

internal enum ApplicationManagerStage { DownloadingInstaller, VerifyingInstaller, Installing }
internal sealed record ApplicationManagerProgress(ApplicationManagerStage Stage, double? Percent = null);

internal sealed class AppPlatformManagerProgress(IProgress<AppPlatformProgress> progress, Func<ApplicationManagerStage, string> textKey)
    : IProgress<ApplicationManagerProgress>
{
    public void Report(ApplicationManagerProgress value) => progress.Report(new(Text.T(textKey(value.Stage)), value.Percent));
}

#endregion

#region Application availability

internal static class AppAvailability
{
    public static bool ExecutableExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try { return new FileInfo(path).Length > 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogService.Write("Apps", "Executable metadata unavailable", ex, level: LogService.LogLevel.Debug);
            return false;
        }
    }

    public static async Task<bool> LaunchPackageEntryAsync(string appUserModelId)
    {
        int separator = appUserModelId.IndexOf('!');
        if (separator <= 0 || separator == appUserModelId.Length - 1) return false;
        string family = appUserModelId[..separator];
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser(string.Empty, family))
            {
                if (package.IsFramework || package.IsResourcePackage || !package.Status.VerifyIsOK()) continue;
                var entries = await package.GetAppListEntriesAsync();
                foreach (var entry in entries)
                    if (entry.AppUserModelId.Equals(appUserModelId, StringComparison.Ordinal)) return await entry.LaunchAsync();
            }
        }
        catch (Exception ex) { LogService.Write("Apps", "Package launch entry unavailable", ex, level: LogService.LogLevel.Warn); }
        return false;
    }
}

#endregion
