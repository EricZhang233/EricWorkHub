using EricWorkHub;
using System.Net;
using System.Text;

internal static class CloudTests
{
    internal static async Task RunAsync(string fixture, Action<bool, string> check)
    {
        const string yaml = """
            forceUpdate:
              minVersion: "2.0.0"
            announcements:
              - id: bottom
                title_en: Bottom
                position: bottom
              - id: future
                title_en: Scheduled
                time: "9998-01-01T00:00:00Z"
              - id: news
                title_zh: Chinese fixture
                title_en: Recent
                body_en: |
                  First line
                  Second line
                time: "2026-01-01T00:00:00Z"
              - id: hidden
                title_en: Hidden
                visible: false
              - id: pinned
                title_cn: Legacy translation
                position: top
            """;
        var parsed = CloudConfig.Parse(yaml);
        var announcements = parsed.GetAnnouncements(DateTimeOffset.UtcNow, chinese: false);
        check(announcements.Select(item => item.Id).SequenceEqual(["pinned", "news", "bottom"])
            && announcements[0].Title == "Legacy translation" && announcements[1].Body.Contains("First line\nSecond line")
            && parsed.GetAnnouncements(DateTimeOffset.UtcNow, chinese: true)[1].Title == "Chinese fixture",
            "announcement snapshots apply visibility, dates, language fallback, multiline bodies and position");

        string directory = Path.Combine(fixture, "cloud");
        string stateDirectory = Path.Combine(fixture, "cloud-state");
        using var fake = new ResponseHandler(request =>
        {
            if (request.RequestUri?.AbsoluteUri != CloudConfig.Url || request.Headers.Authorization != null)
                throw new InvalidOperationException("Cloud request must use the public configuration without credentials");
            return new(HttpStatusCode.OK) { Content = new StringContent(yaml) };
        });
        using var client = new HttpClient(fake);
        var config = new CloudConfig(client, directory, stateDirectory);
        var online = await config.RefreshAsync(default);
        var current = new Version(1, 0, 0);
        var package = new UpdatePackage(new Version(2, 0, 0), new Uri("https://example.org"), 1, "");
        check(online.RequiresUpdate(current, package) && !online.RequiresUpdate(package.Version, package)
            && !online.RequiresUpdate(current, package with { Version = new Version(1, 9, 0) })
            && !online.RequiresUpdate(current, null), "required update needs a fresh policy and a verified installer meeting the minimum");
        check(!(online with { MinimumVersion = new Version(0, 0, 0) }).RequiresUpdate(current, package),
            "a minimum version below the installed version leaves normal updates optional");
        check(!config.IsRead("news") && config.MarkRead("news"), "opening an announcement records it as read");

        using var offlineClient = new HttpClient(new ResponseHandler(_ => new(HttpStatusCode.ServiceUnavailable)));
        var offlineConfig = new CloudConfig(offlineClient, directory, stateDirectory);
        var offline = await offlineConfig.RefreshAsync(default);
        check(offline.HasData && offline.FetchedAt == null && offline.Announcements.Count == 3
            && !offline.RequiresUpdate(current, package) && offlineConfig.IsRead("NEWS"),
            "offline announcements and read markers survive restart without enforcing a cached required update");
        File.Delete(Path.Combine(directory, "config.yaml"));
        var afterCacheClear = new CloudConfig(offlineClient, directory, stateDirectory);
        check(afterCacheClear.IsRead("NEWS") && !(await afterCacheClear.RefreshAsync(default)).HasData,
            "clearing the announcement cache preserves read markers stored in app state");

        const string sample = "ghp_syntheticFixtureOnly";
        byte[] encrypted = GitHubCredentials.Protect(sample);
        check(!Encoding.UTF8.GetString(encrypted).Contains(sample) && GitHubCredentials.Unprotect(encrypted) == sample
            && GitHubCredentials.IsValid(sample) && !GitHubCredentials.IsValid("value\r\ninvalid"),
            "GitHub tokens are protected for the active Windows user and header injection characters are rejected");
        var authorization = new List<string?>();
        string token = sample;
        using var api = new HttpClient(new ResponseHandler(request =>
        {
            if (request.RequestUri?.Host != "api.github.com") throw new InvalidOperationException("Invalid token destination");
            authorization.Add(request.Headers.Authorization?.Parameter);
            return request.Headers.Authorization != null
                ? new(HttpStatusCode.Unauthorized)
                : new(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
        }));
        var updates = new UpdateService(api, () => token, rejected => { if (rejected == token) token = ""; });
        await updates.GetHistoryAsync(false, default);
        await updates.GetHistoryAsync(false, default);
        check(token.Length == 0 && authorization.SequenceEqual([sample, null]),
            "a rejected release API token is cleared and the anonymous response is cached");
    }

    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }
}
