using System.Globalization;

namespace EricWorkHub;

internal enum DocumentTimeKind { Accessed, Recorded, Modified, Unknown }

internal sealed record RecentItem(string Title, string Location, DateTimeOffset Timestamp, string App,
    string Source, bool IsCloud, DocumentTimeKind TimeKind = DocumentTimeKind.Accessed, bool IsNetwork = false, string RelatedApps = "", string Revision = "",
    bool AllowDirectory = false, int? SourceOrder = null)
{
    public string Identity => DocumentLocation.Identity(Location);
    public string DisplayLocation => DocumentLocation.Display(Location);
    private string TimestampText => TimeKind == DocumentTimeKind.Unknown ? Text.T("TimeUnknown")
        : Text.T(TimeKind == DocumentTimeKind.Modified ? "TimeModified" : TimeKind == DocumentTimeKind.Recorded ? "TimeRecorded" : "TimeAccessed") + Timestamp.ToLocalTime().ToString(Text.T("TimeFormat"), CultureInfo.CurrentCulture);
    public IEnumerable<string> AppKeys => (string.IsNullOrEmpty(RelatedApps) ? App : RelatedApps).Split(';');
    internal bool UsesSourceOrder => SourceOrder.HasValue && TimeKind is DocumentTimeKind.Modified or DocumentTimeKind.Unknown;
    public string DetailsText => string.Join(Text.T("StatusSeparator"), TimestampText,
        AppPlatformCatalog.Default.ApplicationName(App), DocumentKind);
    private string DocumentKind => IsNetwork ? Text.T("NetworkDocument")
        : AppPlatformCatalog.Default.DocumentKind(this) ?? Text.T(IsCloud ? "CloudDocument" : "LocalDocument");
}

internal sealed record RecentResult(IReadOnlyList<RecentItem> Items, IReadOnlyList<string> Warnings, bool AllSourcesFailed, bool HasSourceSnapshots = false);

internal static class Recent
{
    public static RecentResult GetItems(AppSettings settings, IReadOnlySet<string> installedApps,
        IEnumerable<AppPlatformRecentSource> sources, CancellationToken token, RecentSourceCache? snapshots = null, AppPlatformCatalog? platforms = null)
    {
        using var operation = LogService.StartOperation("Recent", "Collect");
        var items = new List<RecentItem>();
        var warnings = new List<string>();
        snapshots ??= new();
        platforms ??= AppPlatformCatalog.Default;
        var active = new HashSet<string>(StringComparer.Ordinal);
        int failed = 0;
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            if (!active.Add(source.Key)) continue;
            var fresh = new List<RecentItem>();
            bool succeeded = false;
            bool completed = false;
            try { succeeded = source.Read(fresh, warnings, token); completed = true; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                warnings.Add(Text.F("SourceFailed", source.Name));
                LogService.Write("Recent", $"Source failed source={source.Name}", ex, level: LogService.LogLevel.Warn);
            }
            if (!succeeded) failed++;
            var retained = snapshots.Update(source.Key, fresh, succeeded || (!source.PreserveOnFailure && completed), settings.CacheMaxAgeDays);
            items.AddRange(RecentSourceCache.Filter(retained, settings, installedApps, token, platforms: platforms));
            if (!succeeded) LogService.Write("Recent", $"Source snapshot preserved source={source.Key} count={retained.Count}");
        }
        snapshots.Retain(active);
        var merged = Merge(items, platforms).Select(DocumentPreview.Refresh).ToArray();
        LogService.Write("Recent", $"Collect complete candidates={items.Count} items={merged.Length} warnings={warnings.Count}");
        return new(merged, warnings.Distinct().ToArray(), active.Count > 0 && failed == active.Count, true);
    }

    internal static IReadOnlyList<RecentItem> Merge(IEnumerable<RecentItem> candidates, AppPlatformCatalog? platforms = null)
    {
        var merged = new Dictionary<string, RecentItem>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (!DocumentLocation.TryParse(candidate.Location, out _, out _)) continue;
            var item = NormalizeApplication(candidate, platforms);
            if (!merged.TryGetValue(item.Identity, out var previous)) { merged[item.Identity] = item; continue; }
            bool itemVisit = item.TimeKind is DocumentTimeKind.Accessed or DocumentTimeKind.Recorded;
            bool previousVisit = previous.TimeKind is DocumentTimeKind.Accessed or DocumentTimeKind.Recorded;
            var winner = itemVisit != previousVisit ? (itemVisit ? item : previous)
                : item.Timestamp > previous.Timestamp || (item.Timestamp == previous.Timestamp && item.TimeKind < previous.TimeKind) ? item : previous;
            merged[item.Identity] = winner with
            {
                AllowDirectory = previous.AllowDirectory || item.AllowDirectory,
                RelatedApps = string.Join(';', previous.AppKeys.Concat(item.AppKeys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)),
                Source = string.Join(Text.T("ListSeparator"), previous.Source.Split(Text.T("ListSeparator"), StringSplitOptions.None).Concat(item.Source.Split(Text.T("ListSeparator"), StringSplitOptions.None)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            };
        }
        return merged.Values.OrderByDescending(item => item.UsesSourceOrder ? DateTimeOffset.MinValue : item.Timestamp)
            .ThenBy(item => item.UsesSourceOrder ? item.App : "", StringComparer.Ordinal)
            .ThenBy(item => item.UsesSourceOrder ? item.SourceOrder : null)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static RecentItem NormalizeApplication(RecentItem item, AppPlatformCatalog? platforms = null) =>
        (platforms ?? AppPlatformCatalog.Default).NormalizeRecentDocument(item);

    internal static bool TryCreate(string location, string app, string source, DateTimeOffset? accessed, out RecentItem? item,
        bool allowDirectory = false, int? sourceOrder = null)
    {
        item = null;
        if (!DocumentLocation.TryParse(location, out var target, out var cloud)) return false;
        var availability = cloud ? FileAvailability.Available : DocumentLocation.Availability(target, allowDirectory);
        if (availability == FileAvailability.Missing) return false;
        DateTimeOffset? modified = null;
        if (!accessed.HasValue && !cloud && availability == FileAvailability.Available)
        {
            try { modified = File.GetLastWriteTimeUtc(target); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { LogService.Write("Recent", "Document timestamp unavailable", ex, level: LogService.LogLevel.Debug); }
        }
        var timeKind = accessed.HasValue ? DocumentTimeKind.Accessed : modified.HasValue ? DocumentTimeKind.Modified : DocumentTimeKind.Unknown;
        item = NormalizeApplication(new(DocumentLocation.Title(target), target, accessed ?? modified ?? DateTimeOffset.MinValue, app, source, cloud, timeKind, availability == FileAvailability.Network,
            AllowDirectory: allowDirectory, SourceOrder: sourceOrder));
        return true;
    }
}

#region Source snapshots

internal sealed class RecentSourceCache(Func<DateTimeOffset>? clock = null)
{
    private sealed record Snapshot(DateTimeOffset SavedAt, IReadOnlyList<RecentItem> Items);
    private readonly Dictionary<string, Snapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public IReadOnlyList<RecentItem> Update(string key, IReadOnlyList<RecentItem> items, bool succeeded, int? ageDays = null)
    {
        if (succeeded) { _snapshots[key] = new(_clock(), items.ToArray()); return items; }
        if (!_snapshots.TryGetValue(key, out var snapshot)) return [];
        if (snapshot.SavedAt >= _clock().AddDays(-(ageDays ?? ConfigService.Settings.CacheMaxAgeDays))) return snapshot.Items;
        _snapshots.Remove(key);
        return [];
    }

    public void Retain(IReadOnlySet<string> active)
    {
        foreach (string key in _snapshots.Keys.Where(key => !active.Contains(key)).ToArray()) _snapshots.Remove(key);
    }

    internal static IReadOnlyList<RecentItem> Filter(IEnumerable<RecentItem> items, AppSettings settings,
        IReadOnlySet<string> installed, CancellationToken token, DateTimeOffset? now = null, AppPlatformCatalog? platforms = null)
    {
        platforms ??= AppPlatformCatalog.Default;
        var result = new List<RecentItem>();
        var cutoff = (now ?? DateTimeOffset.UtcNow).AddDays(-settings.CacheMaxAgeDays);
        foreach (var candidate in items)
        {
            token.ThrowIfCancellationRequested();
            if (!DocumentLocation.TryParse(candidate.Location, out var target, out var cloud)) continue;
            var item = Recent.NormalizeApplication(candidate, platforms);
            if (item.TimeKind != DocumentTimeKind.Unknown && !item.UsesSourceOrder && item.Timestamp < cutoff) continue;
            if (!cloud && DocumentLocation.Availability(target, item.AllowDirectory) == FileAvailability.Missing) continue;
            var original = item.AppKeys.ToArray();
            var apps = original.Where(app => !settings.UseInstalledAppsOnly || installed.Contains(app)
                || platforms.AllowsRecentWithoutInstalledApplication(app)).Distinct(StringComparer.Ordinal).ToArray();
            if (apps.Length == 0) continue;
            result.Add(apps.SequenceEqual(original, StringComparer.Ordinal) ? item
                : item with { App = apps.Contains(item.App, StringComparer.Ordinal) ? item.App : apps[0], RelatedApps = string.Join(';', apps) });
        }
        return result;
    }
}

#endregion

#region Document previews

internal static class DocumentPreview
{
    public static string Key(RecentItem item) => item.Identity + ":" + item.Timestamp.UtcTicks + ":" + item.Revision
        + (item.IsCloud ? ":" + IconExtension(item) + ":" + item.App : "");

    public static string IconExtension(RecentItem item)
    {
        string extension = DocumentLocation.Extension(item.Location);
        if (!item.IsCloud || IsFileType(extension)) return extension;
        string titleExtension = Path.GetExtension(item.Title).ToLowerInvariant();
        return IsFileType(titleExtension) ? titleExtension : "";
    }

    private static bool IsFileType(string extension) =>
        extension.Length is > 1 and <= 17 && extension.Skip(1).All(char.IsAsciiLetterOrDigit)
        && extension is not (".asp" or ".aspx" or ".cgi" or ".htm" or ".html" or ".jsp" or ".php");

    public static RecentItem Refresh(RecentItem item)
    {
        if (item.IsCloud || item.IsNetwork) return item;
        try
        {
            var file = new FileInfo(item.Location);
            return file.Exists ? item with { Revision = $"{file.LastWriteTimeUtc.Ticks}:{file.Length}" } : item;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Write("Icon", "Document preview metadata unavailable", ex, level: LogService.LogLevel.Debug);
            return item;
        }
    }
}

internal sealed class PreviewRequestState
{
    private string _version = "", _loaded = "";
    private int _generation;
    private bool _pending;

    public void Update(string version)
    {
        if (_version == version) return;
        _version = version;
        _generation++;
        _pending = false;
    }

    public bool TryBegin(out int request)
    {
        request = _generation;
        if (_pending || _loaded == _version) return false;
        _pending = true;
        return true;
    }

    public bool Complete(int request, bool hasImage)
    {
        if (request != _generation) return false;
        _pending = false;
        if (hasImage) _loaded = _version;
        return hasImage;
    }
}

#endregion
