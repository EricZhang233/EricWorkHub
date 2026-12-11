using System.Globalization;
using YamlDotNet.Serialization;

namespace EricWorkHub;

internal sealed record Announcement(string Id, string Title, string Body, DateTimeOffset? Time, int Position);

internal sealed class CloudConfig
{
    internal const string Url = "https://raw.githubusercontent.com/EricZhang233/EricWorkHub/main/ServerCfg.yaml";
    private const int Limit = 512 * 1024;
    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = Limit,
        DefaultRequestHeaders = { { "User-Agent", $"EricWorkHub/{AppVersion.Version}" } }
    };
    private readonly HttpClient _client;
    private readonly string _directory;
    private readonly string _stateDirectory;
    private readonly SemaphoreSlim _fetch = new(1);
    private readonly object _readGate = new();
    private readonly Lazy<HashSet<string>> _read;
    private CloudDocument? _document;
    private DateTimeOffset _attemptedAt;
    private DateTimeOffset? _fetchedAt;

    internal CloudConfig(HttpClient? client = null, string? directory = null, string? stateDirectory = null)
    {
        _client = client ?? DefaultClient;
        _directory = directory ?? Path.Combine(ConfigService.SystemCachePath, "cloud");
        _stateDirectory = stateDirectory ?? directory ?? Path.Combine(ConfigService.LocalStatePath, "cloud");
        _read = new(LoadRead);
    }

    internal async Task<CloudSnapshot> RefreshAsync(CancellationToken token)
    {
        using var operation = LogService.StartOperation("Cloud", "Fetch server configuration");
        await _fetch.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var interval = _fetchedAt.HasValue ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(15);
            if (now - _attemptedAt < interval) return Snapshot(now);
            _attemptedAt = now;
            if (_document == null)
            {
                string cached = Path.Combine(_directory, "config.yaml");
                try
                {
                    if (File.Exists(cached) && new FileInfo(cached).Length <= Limit)
                        _document = Parse(await File.ReadAllTextAsync(cached, token).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or YamlDotNet.Core.YamlException)
                { LogService.Write("Cloud", "Stored announcements unavailable", ex, level: LogService.LogLevel.Debug); }
            }
            try
            {
                using var response = await _client.GetAsync(Url, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                string yaml = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                _document = Parse(yaml);
                _fetchedAt = DateTimeOffset.UtcNow;
                try { WriteFile(_directory, "config.yaml", yaml); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { LogService.Write("Cloud", "Announcement cache write failed", ex, level: LogService.LogLevel.Debug); }
                LogService.Write("Cloud", $"Server configuration loaded announcements={_document.Announcements?.Count ?? 0}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or YamlDotNet.Core.YamlException or OperationCanceledException)
            {
                _fetchedAt = null;
                LogService.Write("Cloud", "Server configuration unavailable", ex, level: LogService.LogLevel.Debug);
            }
            return Snapshot(DateTimeOffset.UtcNow);
        }
        finally { _fetch.Release(); }
    }

    internal static CloudDocument Parse(string yaml)
    {
        if (yaml.Length > Limit) throw new InvalidDataException("Server configuration is too large");
        return new DeserializerBuilder().IgnoreUnmatchedProperties().WithDuplicateKeyChecking().Build().Deserialize<CloudDocument>(yaml)
            ?? throw new InvalidDataException("Server configuration is empty");
    }

    private CloudSnapshot Snapshot(DateTimeOffset now)
    {
        Version? minimum = null;
        if (_fetchedAt.HasValue && _document?.ForceUpdate?.MinVersion is { } value
            && Version.TryParse(value.Trim(), out var version) && version.Build >= 0 && version.Revision < 0) minimum = version;
        var announcements = _document?.GetAnnouncements(now, Text.CurrentLanguage == Text.ChineseLanguage) ?? [];
        return new(_fetchedAt, minimum, announcements, _document != null);
    }

    internal bool IsRead(string id) { lock (_readGate) return _read.Value.Contains(id); }

    internal bool MarkRead(string id)
    {
        lock (_readGate)
        {
            if (_read.Value.Contains(id)) return true;
            try
            {
                var ids = LoadRead();
                ids.UnionWith(_read.Value);
                ids.Add(id);
                WriteFile(_stateDirectory, "announcements.read", string.Join('\n', ids.Order(StringComparer.OrdinalIgnoreCase)));
                _read.Value.UnionWith(ids);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogService.Write("Announcement", "Saving read status failed", ex, level: LogService.LogLevel.Warn);
                return false;
            }
        }
    }

    private HashSet<string> LoadRead()
    {
        string path = Path.Combine(_stateDirectory, "announcements.read");
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= Limit)
                return File.ReadLines(path).Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { LogService.Write("Announcement", "Read markers unavailable", ex, level: LogService.LogLevel.Debug); }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private static void WriteFile(string directory, string name, string value)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, value);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

internal sealed record CloudSnapshot(DateTimeOffset? FetchedAt, Version? MinimumVersion,
    IReadOnlyList<Announcement> Announcements, bool HasData)
{
    internal bool RequiresUpdate(Version current, UpdatePackage? package) =>
        MinimumVersion is { } minimum && minimum > current && package != null && package.Version >= minimum;
}

internal sealed class CloudDocument
{
    [YamlMember(Alias = "forceUpdate")] public CloudMinimumVersion? ForceUpdate { get; set; }
    [YamlMember(Alias = "announcements")] public List<CloudAnnouncement?>? Announcements { get; set; }

    internal IReadOnlyList<Announcement> GetAnnouncements(DateTimeOffset now, bool chinese) =>
        (Announcements ?? []).OfType<CloudAnnouncement>()
            .Select(item => item.ToAnnouncement(now, chinese)).OfType<Announcement>()
            .OrderBy(item => item.Position).ThenByDescending(item => item.Time)
            .DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
}

internal sealed class CloudMinimumVersion
{
    [YamlMember(Alias = "minVersion")] public string? MinVersion { get; set; }
}

internal sealed class CloudAnnouncement
{
    [YamlMember(Alias = "id")] public string? Id { get; set; }
    [YamlMember(Alias = "title_cn")] public string? TitleCn { get; set; }
    [YamlMember(Alias = "title_zh")] public string? TitleZh { get; set; }
    [YamlMember(Alias = "title_en")] public string? TitleEn { get; set; }
    [YamlMember(Alias = "body_cn")] public string? BodyCn { get; set; }
    [YamlMember(Alias = "body_zh")] public string? BodyZh { get; set; }
    [YamlMember(Alias = "body_en")] public string? BodyEn { get; set; }
    [YamlMember(Alias = "time")] public string? Time { get; set; }
    [YamlMember(Alias = "position")] public string? Position { get; set; }
    [YamlMember(Alias = "visible")] public bool Visible { get; set; } = true;

    internal Announcement? ToAnnouncement(DateTimeOffset now, bool chinese)
    {
        string? id = Id?.Trim();
        if (!Visible || id is not { Length: > 0 and <= 128 } || id.Any(char.IsControl)) return null;
        DateTimeOffset? date = DateTimeOffset.TryParse(Time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
        if (date > now || (date == null && !string.IsNullOrWhiteSpace(Time))) return null;
        string title = Localize(chinese, TitleEn, TitleCn, TitleZh).Replace('\r', ' ').Replace('\n', ' ');
        if (title.Length == 0) return null;
        int priority = Position?.Trim().ToLowerInvariant() switch { "top" => 0, "bottom" => 2, _ => 1 };
        return new(id, title, Localize(chinese, BodyEn, BodyCn, BodyZh), date, priority);
    }

    private static string Localize(bool chinese, string? en, string? cn, string? zh)
    {
        var values = chinese ? new[] { cn, zh, en } : new[] { en, cn, zh };
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";
    }
}
