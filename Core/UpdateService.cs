using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using EricSoftServices.Clients;

namespace EricWorkHub;

internal sealed record ReleaseEntry(Version Version, string Name, string Notes, DateTimeOffset? PublishedAt,
    bool Preview, UpdatePackage? Package);

internal sealed record UpdatePackage(Version Version, Uri Url, long Size, string Digest);

internal sealed record UpdateCheck(ReleaseEntry? Release, ReleaseEntry? CurrentRelease, bool PackageUnavailable);

internal sealed class UpdateService
{
    private readonly HttpClient _client;
    private readonly bool _useService;
    private readonly Func<string> _token;
    private readonly Action<string> _rejectedToken;
    private readonly SemaphoreSlim _fetch = new(1);
    private IReadOnlyList<ReleaseEntry>? _releases;
    private DateTimeOffset _fetchedAt;

    private string? _cachedToken;

    internal UpdateService(HttpClient? client = null, Func<string>? token = null, Action<string>? rejectedToken = null)
    {
        _client = client ?? DefaultClient;
        _useService = client == null;
        _token = token ?? (client == null ? () => GitHubCredentials.Token : () => "");
        _rejectedToken = rejectedToken ?? (value => { if (client == null) GitHubCredentials.TrySave("", replaceOnly: value); });
    }

    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
        DefaultRequestHeaders = { { "User-Agent", $"EricWorkHub/{AppVersion.Version}" }, { "X-GitHub-Api-Version", "2022-11-28" } }
    };

    internal static Version CurrentVersion { get; } = Version.Parse(AppVersion.Version);

    internal static bool IsInstalled()
    {
        try
        {
            return InstallationPaths.Find(Environment.ProcessPath)?.Version == CurrentVersion
                && typeof(UpdateService).Assembly.GetManifestResourceInfo(UpdateTransfer.WorkerName) != null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogService.Write("Update", "Installation registration unavailable", ex, level: LogService.LogLevel.Warn);
            return false;
        }
    }

    internal static UpdateCheck Check(IEnumerable<ReleaseEntry> releases, Version current)
    {
        ReleaseEntry? available = null, installed = null;
        bool newer = false;
        foreach (var release in releases)
        {
            if (InstallOperationPolicy.CanApply(InstallOperation.Reinstall, current, release.Version)) installed = release;
            if (release.Preview || !InstallOperationPolicy.CanApply(InstallOperation.Upgrade, current, release.Version)) continue;
            newer = true;
            if (release.Package != null && (available == null || release.Version > available.Version)) available = release;
        }
        return new(available, installed, available == null && newer);
    }

    internal async Task<IReadOnlyList<ReleaseEntry>> GetHistoryAsync(bool refresh, CancellationToken token)
    {
        using var operation = LogService.StartOperation("Update", "Fetch release history");
        var requestedAt = DateTimeOffset.UtcNow;
        await _fetch.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string credential = _token();
            if (_releases != null && _cachedToken == credential && (_fetchedAt >= requestedAt
                || (!refresh && requestedAt - _fetchedAt < TimeSpan.FromMinutes(2))))
                return _releases;

            var entries = new List<ReleaseEntry>();
            for (int page = 1; ; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{UpdateTransfer.Repository}/releases?per_page=100&page={page}");
                if (credential.Length != 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                using var response = _useService && (UpdateClient.IsInstalled || IsInstalled())
                    ? await UpdateClient.ReleasePageAsync("EricWorkHub", page, credential, null, token).ConfigureAwait(false)
                    : await _client.SendAsync(request, token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized && credential.Length != 0)
                {
                    LogService.Write("Update", "GitHub rejected the saved token; retrying anonymously", level: LogService.LogLevel.Warn);
                    _rejectedToken(credential);
                    credential = "";
                    entries.Clear();
                    page = 0;
                    continue;
                }
                response.EnsureSuccessStatusCode();
                var releases = await response.Content.ReadFromJsonAsync<List<Release>>(cancellationToken: token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Missing release history");
                entries.AddRange(releases.Select(ToEntry).OfType<ReleaseEntry>());
                if (releases.Count < 100) break;
            }
            _releases = entries.OrderByDescending(item => item.Version).ToArray();
            _cachedToken = credential;
            _fetchedAt = DateTimeOffset.UtcNow;
            LogService.Write("Update", $"Fetched release history count={entries.Count}");
            return _releases;
        }
        finally { _fetch.Release(); }
    }

    private static ReleaseEntry? ToEntry(Release release)
    {
        if (release.Draft || release.Tag is not string tag || !tag.StartsWith('v')
            || !Version.TryParse(tag[1..], out var version) || version.Revision != -1 || version.Build < 0
            || tag != $"v{version}" || release.Notes?.Contains("[no-release]", StringComparison.OrdinalIgnoreCase) == true
            || release.Notes?.Contains("[build-in-progress]", StringComparison.OrdinalIgnoreCase) == true)
            return null;

        string fileName = $"EricWorkHub_Setup_{version}.exe";
        var expected = UpdateTransfer.InstallerUri(version);
        var asset = release.Assets?.FirstOrDefault(item => item.Name == fileName &&
            item.State == "uploaded" && item.Size is > 0 and <= UpdateTransfer.SizeLimit && UpdateTransfer.ValidDigest(item.Digest)
            && string.Equals(item.Url, expected.AbsoluteUri, StringComparison.Ordinal));
        var package = asset == null ? null : new UpdatePackage(version, expected, asset.Size, asset.Digest!);
        return new(version, string.IsNullOrWhiteSpace(release.Name) ? tag : release.Name, release.Notes ?? "",
            release.PublishedAt, release.Preview, package);
    }

    internal Task DownloadAsync(UpdatePackage package, Stream destination, Action<double> progress, CancellationToken token) =>
        UpdateTransfer.DownloadAsync(_client, package.Url, package.Version, package.Size, package.Digest, destination, progress, token);

    internal async Task HandOffAsync(UpdatePackage package, InstallOperation action, IProgress<(string Key, double? Percent)> progress, CancellationToken token)
    {
        using var operation = LogService.StartOperation("Update", "Prepare installer");
        if (!IsInstalled() || !InstallOperationPolicy.CanApply(action, CurrentVersion, package.Version))
            throw new InvalidOperationException("Requested installation operation does not match the registered version");
        if (!UpdateTransfer.ValidPackage(package.Url, package.Version, package.Size, package.Digest))
            throw new InvalidDataException("Invalid update package metadata");
        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(ConfigService.SystemCachePath, "update", id);
        Directory.CreateDirectory(directory);
        bool handedOff = false;
        try
        {
            string worker = Path.Combine(directory, UpdateTransfer.WorkerName);
            using (var resource = typeof(UpdateService).Assembly.GetManifestResourceStream(UpdateTransfer.WorkerName)
                ?? throw new InvalidDataException("Embedded update worker is missing"))
            using (var output = new FileStream(worker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await resource.CopyToAsync(output, token).ConfigureAwait(false);

            using var pipe = new NamedPipeServerStream(UpdateTransfer.PipeName(id), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var start = new ProcessStartInfo(worker) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in new[] { id, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), package.Version.ToString(),
                package.Size.ToString(CultureInfo.InvariantCulture), action.ToString(), package.Digest })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new IOException("Cannot start update worker");
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(35));
                using (var connectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
                {
                    connectionTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                    var connection = pipe.WaitForConnectionAsync(connectionTimeout.Token);
                    var exited = process.WaitForExitAsync(connectionTimeout.Token);
                    if (await Task.WhenAny(connection, exited).ConfigureAwait(false) == exited && !connection.IsCompletedSuccessfully)
                        throw new IOException("Update worker exited before connecting");
                    await connection.ConfigureAwait(false);
                    connectionTimeout.Cancel();
                }
                if (!UpdateTransfer.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint client) || client != process.Id)
                    throw new IOException("The update worker could not be authenticated");

                using var reader = new StreamReader(pipe, Encoding.ASCII, false, 128, true);
                while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } message)
                {
                    if (message == "READY")
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        await pipe.WriteAsync("PROCEED\n"u8.ToArray(), CancellationToken.None).ConfigureAwait(false);
                        handedOff = true;
                        LogService.Write("Update", $"Installer handoff accepted action={action} target={package.Version} worker={process.Id}");
                        return;
                    }
                    if (message == "VERIFY") progress.Report(("UpdatePreparing", null));
                    else if (message.StartsWith("DOWNLOAD ", StringComparison.Ordinal) &&
                        double.TryParse(message.AsSpan(9), NumberStyles.None, CultureInfo.InvariantCulture, out double percent)
                        && percent is >= 0 and <= 100) progress.Report(("UpdateDownloading", percent));
                    else if (message == "ERROR VERIFY") throw new InvalidDataException("Update worker rejected the installer");
                    else throw new IOException("Update worker stopped before installation");
                }
                throw new IOException("Update worker disconnected before installation");
            }
            finally
            {
                if (!handedOff)
                {
                    pipe.Dispose();
                    try
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { process.Kill(); await process.WaitForExitAsync().ConfigureAwait(false); }
                        catch (InvalidOperationException) { }
                    }
                }
            }
        }
        finally
        {
            if (!handedOff) DeleteStaging(directory);
        }
    }

    private static void DeleteStaging(string directory)
    {
        try
        {
            if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
            File.Delete(Path.Combine(directory, UpdateTransfer.InstallerName));
            File.Delete(Path.Combine(directory, UpdateTransfer.WorkerName));
            Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { LogService.Write("Update", "Update staging cleanup deferred", ex, level: LogService.LogLevel.Debug); }
    }

    internal static (int Code, string Version, InstallOperation Action)? TakeResult()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InstallationPaths.UpdateKey, writable: true);
            if (key?.GetValue("Result") is not string result) return null;
            key.DeleteValue("Result", false);
            string[] parts = result.Split('|');
            if (parts.Length is not (2 or 3) || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out int code)
                || !Version.TryParse(parts[1], out var version)) return null;
            var action = parts.Length == 3 && parts[2] == nameof(InstallOperation.Reinstall) ? InstallOperation.Reinstall : InstallOperation.Upgrade;
            LogService.Write("Update", $"Installer finished action={action} target={version} result={code} running={CurrentVersion}");
            return (code, version.ToString(), action);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogService.Write("Update", "Installer result unavailable", ex, level: LogService.LogLevel.Warn);
            return null;
        }
    }

    internal static void CleanStaging()
    {
        string directory = Path.Combine(ConfigService.SystemCachePath, "update");
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (var stage in new DirectoryInfo(directory).EnumerateDirectories())
            {
                if (Guid.TryParseExact(stage.Name, "N", out _) && stage.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)
                    && (stage.Attributes & FileAttributes.ReparsePoint) == 0)
                    DeleteStaging(stage.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Write("Update", "Update staging cleanup deferred", ex, level: LogService.LogLevel.Debug);
        }
    }

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("body")] string? Notes,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Preview,
        [property: JsonPropertyName("assets")] Asset[]? Assets);

    private sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("browser_download_url")] string? Url,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest);
}
