namespace EricWorkHub;

internal sealed record HubSnapshot(IReadOnlyList<DetectedApp> Apps, IReadOnlyList<RecentItem> Documents, IReadOnlyList<string> Warnings);

internal sealed class HubService
{
    private readonly RefreshGate _gate = new();
    private readonly PlatformApplicationDetection _apps;
    private readonly AppPlatformCatalog _catalog;
    private readonly RecentSourceCache _recent = new();
    private readonly Func<bool, CancellationToken, Task<IReadOnlyList<DetectedApp>>> _detect;
    private readonly Func<IReadOnlyList<DetectedApp>, CancellationToken, Task<RecentResult>> _collect;
    private HubSnapshot _snapshot = new([], [], []);
    public HubSnapshot Snapshot => _snapshot;
    public IReadOnlyList<IAppPlatform> Platforms { get; }

    public HubService(Func<bool, CancellationToken, Task<IReadOnlyList<DetectedApp>>>? detect = null,
        Func<IReadOnlyList<DetectedApp>, CancellationToken, Task<RecentResult>>? collect = null,
        AppPlatformCatalog? platforms = null)
    {
        _catalog = platforms ?? AppPlatformCatalog.Default;
        Platforms = _catalog.Platforms;
        _apps = new(_catalog);
        _detect = detect ?? _apps.DetectAsync;
        _collect = collect ?? ((apps, token) => Task.Run(() =>
        {
            var settings = ConfigService.Settings;
            var installed = apps.Where(app => app.IsInstalled).Select(app => app.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Recent.GetItems(settings, installed, _catalog.GetRecentSources(settings, apps, token), token, _recent, _catalog);
        }, token));
    }

    public async Task<HubSnapshot?> RefreshAsync(bool force, CancellationToken token, Action<HubSnapshot>? applicationsReady = null)
    {
        HubSnapshot? result = null;
        await _gate.RunAsync(force, TimeSpan.FromSeconds(10), async cancellation =>
        {
            using var operation = LogService.StartOperation("Refresh", "RefreshHub");
            try
            {
                var apps = await _detect(force, cancellation);
                cancellation.ThrowIfCancellationRequested();
                var installed = apps.Where(app => app.IsInstalled).Select(app => app.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _snapshot = _snapshot with
                {
                    Apps = apps.Where(app => app.IsInstalled).ToArray(),
                    Documents = RecentSourceCache.Filter(_snapshot.Documents, ConfigService.Settings, installed, cancellation, platforms: _catalog)
                };
                applicationsReady?.Invoke(_snapshot);
                LogService.Write("Refresh", $"Installed applications ready count={_snapshot.Apps.Count}");
                var recent = await _collect(apps, cancellation);
                cancellation.ThrowIfCancellationRequested();
                var warnings = recent.Warnings.ToList();
                warnings.AddRange(_apps.Warnings);
                _snapshot = new(apps.Where(app => app.IsInstalled).ToArray(),
                    recent.AllSourcesFailed && !recent.HasSourceSnapshots ? _snapshot.Documents : recent.Items.ToArray(), warnings.Distinct().ToArray());
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogService.Write("Refresh", "Refresh failed; previous list preserved", ex, level: LogService.LogLevel.Error);
                _snapshot = _snapshot with { Warnings = [Text.T("RefreshFailed")] };
            }
            result = _snapshot;
        }, token);
        return result;
    }
}

#region Application detection

internal sealed class PlatformApplicationDetection(AppPlatformCatalog platforms)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, IReadOnlyList<DetectedApp>> _lastPlatformApps = new(StringComparer.Ordinal);
    private AppPlatformDetection? _cached;
    private long _lastScan;
    public IReadOnlyList<string> Warnings => _cached?.Warnings ?? [];

    public async Task<IReadOnlyList<DetectedApp>> DetectAsync(bool force, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!force && _cached != null && Environment.TickCount64 - _lastScan < 120_000) return _cached.Apps;
            using var operation = LogService.StartOperation("Apps", "DetectInstalled");
            var apps = new List<DetectedApp>();
            var warnings = new List<string>();
            foreach (var platform in platforms.Platforms)
            {
                token.ThrowIfCancellationRequested();
                string id = platform.Info.Id;
                try
                {
                    var result = await platform.DetectApplicationsAsync(token);
                    var discovered = result.Apps.Select(app => app with { PlatformId = id }).ToArray();
                    token.ThrowIfCancellationRequested();
                    _lastPlatformApps[id] = discovered;
                    apps.AddRange(discovered);
                    warnings.AddRange(result.Warnings);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (_lastPlatformApps.TryGetValue(id, out var previous)) apps.AddRange(previous);
                    warnings.Add(Text.F("PlatformDetectionFailed", platform.Info.Label));
                    LogService.Write("Apps", $"Platform detection failed; previous list preserved platform={id}", ex, level: LogService.LogLevel.Warn);
                }
            }
            _cached = new(apps, warnings);
            _lastScan = Environment.TickCount64;
            LogService.Write("Apps", $"Detection complete installed={apps.Count(app => app.IsInstalled)} total={apps.Count}");
            return apps;
        }
        finally { _gate.Release(); }
    }
}

#endregion

#region Refresh scheduling

internal sealed class ForegroundRefreshPolicy
{
    public static TimeSpan Interval => TimeSpan.FromMilliseconds(7500);
    public bool IsForeground { get; private set; }
    public bool IsRefreshing { get; private set; }
    private bool _closed, _focusPending;
    public bool RunTimer => IsForeground && !_closed;

    public bool SetActive(bool active)
    {
        if (_closed) return false;
        bool gained = active && !IsForeground;
        IsForeground = active;
        if (!active) _focusPending = false;
        else if (gained) _focusPending = true;
        return gained;
    }

    public bool TryBegin()
    {
        if (!RunTimer || IsRefreshing) return false;
        IsRefreshing = true;
        _focusPending = false;
        return true;
    }

    public bool Complete()
    {
        IsRefreshing = false;
        return RunTimer && _focusPending;
    }

    public void Close() { _closed = true; IsForeground = false; _focusPending = false; }
}

internal sealed class RefreshGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastSuccess = long.MinValue / 2;

    public async Task<bool> RunAsync(bool force, TimeSpan minimumInterval, Func<CancellationToken, Task> refresh, CancellationToken token)
    {
        if (force) await _gate.WaitAsync(token);
        else if (!await _gate.WaitAsync(0, token)) return false;
        try
        {
            if (!force && Environment.TickCount64 - _lastSuccess < minimumInterval.TotalMilliseconds) return false;
            await refresh(token);
            _lastSuccess = Environment.TickCount64;
            return true;
        }
        finally { _gate.Release(); }
    }
}

#endregion
