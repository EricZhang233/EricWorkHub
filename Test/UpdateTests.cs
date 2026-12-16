using EricWorkHub;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;

internal static class UpdateTests
{
    private const string Repository = "https://github.com/EricZhang233/EricWorkHub";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        byte[] content = "Installer fixture"u8.ToArray();
        string digest = "sha256:" + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        const int size = 17;
        var published = DateTimeOffset.Parse("2026-11-10T10:23:41Z");
        object Asset(string version, string? hash, string? url = null, string state = "uploaded") => new
        {
            name = $"EricWorkHub_Setup_{version}.exe",
            state,
            browser_download_url = url ?? InstallerUrl(version),
            size,
            digest = hash
        };
        object Release(string version, object? asset, bool preview = false, bool draft = false, string body = "# Changes") => new
        {
            tag_name = "v" + version, name = "Release " + version, body, draft, prerelease = preview, published_at = published,
            assets = asset == null ? [] : new[] { asset }
        };

        Uri cdn = new("https://release-assets.githubusercontent.com/fixture");
        var catalog = new[]
        {
            Release("3.0.0", Asset("3.0.0", digest), preview: true),
            Release("2.9.0", Asset("2.9.0", digest), draft: true),
            Release("2.8.0", Asset("2.8.0", digest), body: "[NO-RELEASE]"),
            Release("2.7.1", Asset("2.7.1", digest), body: "[build-in-progress]"),
            Release("2.7.0", Asset("2.7.0", null)),
            Release("2.6.0", Asset("2.6.0", digest, "https://example.org/setup.exe")),
            Release("2.5.0", Asset("2.5.0", digest, state: "open")),
            Release("2.4.0", new { name = "EricWorkHub_2.4.0.zip", size, digest }),
            Release("2.3.0", Asset("2.3.0", digest)),
            Release("1.0.0", Asset("1.0.0", digest))
        };
        using var handler = new Responses(uri => uri.Host switch
        {
            "api.github.com" => new(HttpStatusCode.OK) { Content = JsonContent.Create(catalog) },
            "github.com" => new(HttpStatusCode.Redirect) { Headers = { Location = cdn } },
            _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
        });
        using var client = new HttpClient(handler);
        var updates = new UpdateService(client);
        var history = await updates.GetHistoryAsync(false, default);
        check(history.Count == 7 && history[0].Preview && history[^1].PublishedAt == published &&
            history[0].Notes == "# Changes", "update history includes preview and legacy notes, omitting drafts and blocked releases");
        var package = UpdateService.Check(history, new Version(1, 0, 0)).Release?.Package;
        check(package?.Version == new Version(2, 3, 0) && package.Digest == digest
            && UpdateService.Check(history, package.Version) is { Release: null, PackageUnavailable: true },
            "updater selects a newer stable canonical EXE with GitHub SHA-256");
        check(UpdateService.Check(history, new Version(3, 0, 0)) is { Release: null, PackageUnavailable: false },
            "updater distinguishes the current version from a missing installer for a newer release");
        var currentOnly = history.Where(release => release.Version <= new Version(1, 0, 0));
        check(UpdateService.Check(currentOnly, new Version(1, 0, 0)) is { Release: null, CurrentRelease.Package: { } repair }
            && repair.Version == new Version(1, 0, 0) && repair.Digest == digest
            && UpdateService.Check(history, new Version(2, 7, 0)).CurrentRelease?.Package == null
            && UpdateService.Check(history, new Version(2, 4, 0)).CurrentRelease?.Package == null,
            "force reinstall requires the verified EXE for the exact installed release");
        var installed = new Version(2, 3, 0);
        var newer = new Version(2, 4, 0);
        var older = new Version(1, 0, 0);
        check(InstallOperationPolicy.CanApply(InstallOperation.Upgrade, installed, newer)
            && !InstallOperationPolicy.CanApply(InstallOperation.Upgrade, installed, installed)
            && InstallOperationPolicy.CanApply(InstallOperation.Reinstall, installed, installed)
            && !InstallOperationPolicy.CanApply(InstallOperation.Reinstall, installed, newer)
            && !InstallOperationPolicy.CanApply(InstallOperation.Reinstall, installed, older),
            "both the application and update worker reject downgrades and cross-version reinstalls");
        const string directory = @"C:\Apps\Eric Work Hub";
        string setupOptions = $"--in-use close --directory \"{directory}\" --sha256 {digest}";
        check(InstallOperationPolicy.SetupArguments(InstallOperation.Reinstall, directory, digest) == $"--quiet --repair {setupOptions}"
            && InstallOperationPolicy.SetupArguments(InstallOperation.Upgrade, directory, digest) == $"--quiet --update {setupOptions}",
            "update worker passes the registered directory and verified digest to ESI repair and upgrade");
        await updates.GetHistoryAsync(false, default);
        check(handler.Requests.Count == 1, "update history reuses the release catalog");
        await updates.GetHistoryAsync(true, default);
        check(handler.Requests.Count == 2, "explicit update check refreshes the release catalog");
        using var destination = new MemoryStream();
        var progress = new List<double>();
        await updates.DownloadAsync(package!, destination, progress.Add, default);
        check(content.AsSpan().SequenceEqual(destination.ToArray()) && progress[^1] == 100 && handler.Requests[^1] == cdn,
            "verified GitHub release download follows the CDN and reports progress");

        async Task<bool> Rejected(Func<Uri, HttpResponseMessage> respond, UpdatePackage? candidate = null)
        {
            using var source = new HttpClient(new Responses(respond));
            using var stream = new MemoryStream();
            try { await new UpdateService(source).DownloadAsync(candidate ?? package!, stream, _ => { }, default); }
            catch (InvalidDataException) { return true; }
            return false;
        }
        check(await Rejected(_ => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.org/setup.exe") } }),
            "updater refuses an untrusted download redirect");
        check(await Rejected(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[content.Length]) }),
            "updater rejects a same-length tampered installer");
        check(await Rejected(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content[..^1]) }),
            "updater rejects an incomplete installer");
        check(await Rejected(_ => throw new InvalidOperationException("Unexpected request"), package! with { Digest = "sha256:invalid" }),
            "updater rejects malformed integrity metadata before making a download request");
    }

    private static string InstallerUrl(string version) => $"{Repository}/releases/download/v{version}/EricWorkHub_Setup_{version}.exe";

    private sealed class Responses(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }
}
