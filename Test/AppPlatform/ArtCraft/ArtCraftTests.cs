using EricWorkHub;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed class ArtCraftTests : IPlatformRegression
{
    public async Task RunAsync(string root, Action<bool, string> check)
    {
        check(AppPlatformCatalog.Default.Platforms.Any(platform => platform is ArtCraft), "the ArtCraft source registers its own platform");
        check(Text.T("AppsTabArtCraft") == "ArtCraft" && !Text.TryGet("ArtCraftDescription_photocraft", out _)
            && Text.TryGet(Text.ChineseLanguage, "CraftManagerInstalling", out var chineseText) && chineseText == "正在安装 ArtCraft Launcher"
            && Text.TryGet(Text.EnglishLanguage, "CraftManagerInstalling", out var englishText) && englishText == "Installing ArtCraft Launcher",
            "the host resolves ArtCraft text from its platform");
        string fixture = Path.Combine(root, "craft");
        Directory.CreateDirectory(fixture);
        string previousName = Path.Combine(fixture, "PrintCraft.exe");
        string otherExe = Path.Combine(fixture, "other.exe");
        string staleExe = Path.Combine(fixture, "pdfcraft.exe");
        File.WriteAllBytes(previousName, [1]);
        CheckRecent(fixture, previousName, check);
        File.WriteAllBytes(otherExe, [1]);
        File.WriteAllBytes(staleExe, []);
        string manifest = Path.Combine(fixture, "installed.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new { apps = new Dictionary<string, object>
        {
            ["pdfcraft"] = new { path = staleExe }, ["printcraft"] = new { path = previousName }, ["photocraft"] = new { path = otherExe }
        } }));
        var installation = new CraftInstallation((_, _) => { });
        var apps = installation.ReadManifest(manifest);
        check(CraftInstallation.ManifestExecutable(apps, CraftInstallation.Products.Single(app => app.Id == "pdfcraft")) == previousName
            && CraftInstallation.ManifestExecutable(apps, CraftInstallation.Products.Single(app => app.Id == "photocraft")) == null,
            "Craft manifest resolves former install names and rejects empty or mismatched executables");
        check(CraftDescriptions.LanguageFor(CultureInfo.GetCultureInfo("zh-HK")) == "zh-TW"
            && CraftDescriptions.LanguageFor(CultureInfo.GetCultureInfo("zh-SG")) == "zh-CN"
            && CraftDescriptions.LanguageFor(CultureInfo.GetCultureInfo("es-MX")) == "en"
            && CraftDescriptions.LanguageFor(CultureInfo.GetCultureInfo("ko-KR")) == "en",
            "Craft descriptions follow the application's Chinese or English language selection");
        var chinese = CultureInfo.GetCultureInfo("zh-CN");
        string descriptionCache = Path.Combine(fixture, "description-fixture-cache");
        string translations = "unknown\tUnrecognized\t未识别\nphotocraft\tFixture editor\t官方测试说明\nphotocraft\tFixture detail\t不应替代简介\n";
        CraftApplication[] sampleApps = [new("photocraft", "PhotoCraft", previousName)];
        var descriptions = CraftDescriptions.Parse(translations, "zh-CN");
        check(descriptions.Count == 1 && descriptions["photocraft"] == "官方测试说明", "official Craft TSV uses the first tagline for supported product IDs");
        int descriptionRequests = 0;
        using var descriptionServer = new HttpClient(new Handler(request =>
        {
            descriptionRequests++;
            check(request.RequestUri?.AbsolutePath.EndsWith("/zh-CN.tsv", StringComparison.Ordinal) == true,
                "Chinese Craft descriptions request the official locale catalog");
            return new(HttpStatusCode.OK) { Content = new StringContent(translations) };
        }));
        var onlineDescriptions = new CraftDescriptions(descriptionCache, (_, _) => { }, descriptionServer, chinese);
        await onlineDescriptions.PrepareAsync(default);
        int offlineRequests = 0;
        using var offlineDescriptions = new HttpClient(new Handler(_ => { offlineRequests++; throw new HttpRequestException("Offline fixture"); }));
        var cachedDescriptions = new CraftDescriptions(descriptionCache, (_, _) => { }, offlineDescriptions, chinese);
        check(descriptionRequests == 1 && cachedDescriptions.Apply(sampleApps, default).Single().Description == "官方测试说明"
            && Directory.GetFiles(descriptionCache, "*.tsv").Length == 1 && Directory.GetFiles(descriptionCache, "*.tmp").Length == 0,
            "downloaded official descriptions are reused on the first refresh while offline");
        var englishDescriptions = new CraftDescriptions(descriptionCache, (_, _) => { }, offlineDescriptions, CultureInfo.GetCultureInfo("es-MX"));
        check(englishDescriptions.Apply(sampleApps, default).Single().Description == "Fixture editor" && offlineRequests == 0,
            "English and Chinese descriptions are selected from the same official cache");
        var missingDescriptions = new CraftDescriptions(Path.Combine(fixture, "uncached-descriptions"), (_, _) => { }, offlineDescriptions, chinese);
        await missingDescriptions.PrepareAsync(default);
        var uncachedApp = missingDescriptions.Apply(sampleApps, default).Single();
        check(offlineRequests == 1 && uncachedApp.Description.Length == 0
            && new DetectedApp(uncachedApp.Id, uncachedApp.Name, uncachedApp.Description, []).ToolTipText == uncachedApp.Name,
            "offline without a cache shows only the application name");

        string launcher = Path.Combine(fixture, "artcraft-launcher.exe");
        ProcessStartInfo? ran = null;
        using var disconnected = new HttpClient(new Handler(_ => throw new InvalidOperationException("No network should be used")));
        var installed = new CraftManagerService(Path.Combine(fixture, "unused-setup"), AppVersion.Version, _ => launcher,
            (_, _) => { }, disconnected, info => ran = info);
        check(await installed.RunAsync(default) == ArtCraftManagerResult.Opened && ran?.FileName == launcher
            && !Directory.Exists(Path.Combine(fixture, "unused-setup")), "installed Craft Launcher opens directly without an installer request");

        byte[] payload = [4, 3, 2, 1];
        string architecture = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        string name = $"artcraft-launcher-0.19.2-windows-{architecture}.msi";
        string url = "https://github.com/storytold/craft-launcher/releases/download/v0.19.2/" + name;
        var metadata = new { tag_name = "v0.19.2", draft = false, prerelease = false, assets = new[]
        {
            new { name, browser_download_url = url, digest = "sha256:" + Convert.ToHexString(SHA256.HashData(payload)), size = payload.Length }
        } };
        byte[] served = payload;
        int requests = 0;
        var cdn = new Uri("https://release-assets.githubusercontent.com/fixture");
        using var network = new HttpClient(new Handler(request =>
        {
            requests++;
            if (request.RequestUri!.Host == "api.github.com")
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(metadata)) };
            if (request.RequestUri.AbsoluteUri == url)
                return new(HttpStatusCode.Redirect) { Headers = { Location = cdn } };
            if (request.RequestUri == cdn) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(served) };
            throw new InvalidOperationException("Unexpected request");
        }));
        string installer = Path.Combine(fixture, "ArtCraftLauncher.msi");
        string? installedPath = null;
        ran = null;
        ProcessStartInfo? installCommand = null;
        var installing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installerExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string installationCache = Path.Combine(fixture, "installation-descriptions");
        int installationDescriptionRequests = 0;
        using var installationDescriptionServer = new HttpClient(new Handler(_ =>
        {
            if (++installationDescriptionRequests == 1) throw new HttpRequestException("Offline before installation");
            return new(HttpStatusCode.OK) { Content = new StringContent(translations) };
        }));
        var installationDescriptions = new CraftDescriptions(installationCache, (_, _) => { }, installationDescriptionServer, chinese);
        await installationDescriptions.PrepareAsync(default);
        var manager = new CraftManagerService(fixture, AppVersion.Version, _ => installedPath, (_, _) => { }, network, info => ran = info,
            (command, _) => { installCommand = command; installing.TrySetResult(); return installerExit.Task; },
            token => installationDescriptions.PrepareAsync(token, force: true));
        var stages = new List<ApplicationManagerProgress>();
        var pending = manager.RunAsync(default, new ReportProgress<ApplicationManagerProgress>(stages.Add));
        try
        {
            await installing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(!pending.IsCompleted && ran == null && installCommand is { UseShellExecute: false, CreateNoWindow: true }
                && Path.GetFileName(installCommand.FileName) == "msiexec.exe"
                && installCommand.ArgumentList.SequenceEqual(new[] { "/i", installer, "/qn", "/norestart" })
                && requests == 3 && File.ReadAllBytes(installer).SequenceEqual(payload),
                "missing Craft Launcher verifies the official architecture MSI, runs silent setup and waits for Windows Installer");
            check(stages.Any(update => update is { Stage: ApplicationManagerStage.DownloadingInstaller, Percent: 100 })
                && stages[^2].Stage == ApplicationManagerStage.VerifyingInstaller && stages[^1].Stage == ApplicationManagerStage.Installing,
                "Craft installation reports download percentage, verification and installation in order");
        }
        finally { installerExit.TrySetResult(0); }
        check(await pending == ArtCraftManagerResult.Installed && ran == null, "silent install finishes without opening Craft Launcher");
        check(installationDescriptionRequests == 2 && Directory.GetFiles(installationCache, "*.tsv").Length == 1,
            "a successful Launcher installation fills the official description cache after an earlier offline attempt");
        installedPath = launcher;
        check(await manager.RunAsync(default) == ArtCraftManagerResult.Opened && ran?.FileName == launcher && requests == 3,
            "the next manager invocation opens the installed launcher without downloading again");
        installedPath = null;
        ran = null;
        installCommand = null;
        served = [1, 2, 3, 4];
        check(await manager.RunAsync(default) == ArtCraftManagerResult.Failed && installCommand == null && ran == null && !File.Exists(installer + ".part")
            && File.ReadAllBytes(installer).SequenceEqual(payload), "a bad Craft MSI hash cannot launch or overwrite the previously verified cache");
    }

    private static void CheckRecent(string fixture, string executable, Action<bool, string> check)
    {
        string roaming = Path.Combine(fixture, "recent-profiles");
        string windowsRecent = Path.Combine(fixture, "windows-recent");
        string wordProfile = Path.Combine(roaming, "WordCraft");
        string photoProfile = Path.Combine(roaming, "PhotoCraft");
        string solidProfile = Path.Combine(roaming, "SolidCraft", "data");
        foreach (string directory in new[] { wordProfile, photoProfile, solidProfile, windowsRecent }) Directory.CreateDirectory(directory);

        string firstText = Path.Combine(fixture, "Z-newer.txt");
        string secondText = Path.Combine(fixture, "A-older.txt");
        string shellText = Path.Combine(fixture, "shell.txt");
        string missingText = Path.Combine(fixture, "missing.txt");
        string project = Path.Combine(fixture, "project.pcraft");
        string solidFile = Path.Combine(fixture, "design.solidcraft");
        string untimedSolid = Path.Combine(fixture, "older.solidcraft");
        string ownCache = Path.Combine(ConfigService.SystemCachePath, "craft", "descriptions", "catalog.tsv");
        string sameNameElsewhere = Path.Combine(wordProfile, Path.GetFileName(secondText));
        Directory.CreateDirectory(Path.GetDirectoryName(ownCache)!);
        foreach (string file in new[] { firstText, secondText, shellText, solidFile, untimedSolid, sameNameElsewhere, ownCache }) File.WriteAllText(file, "fixture");
        File.SetLastWriteTimeUtc(firstText, DateTime.UtcNow.AddDays(-120));
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(wordProfile, "ui.json"), JsonSerializer.Serialize(new { recent = new[] { firstText, secondText, shellText, missingText, ownCache } }));
        File.WriteAllText(Path.Combine(photoProfile, "preferences.json"), JsonSerializer.Serialize(new { fileHandling = new { recentFiles = new[] { project } } }));

        long solidSeconds = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds();
        var solidPrefs = JsonSerializer.Serialize(new
        {
            recent = new[] { solidFile, untimedSolid },
            recent_opened_at = new Dictionary<string, long> { [solidFile] = solidSeconds, [untimedSolid] = solidSeconds }
        });
        static string RonString(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        File.WriteAllText(Path.Combine(solidProfile, "app.ron"), "{ \"solidcraft.prefs\": " + RonString(solidPrefs) + " }");

        var shellTime = DateTimeOffset.FromUnixTimeSeconds(solidSeconds + 3600);
        foreach (string file in new[] { shellText, solidFile, sameNameElsewhere })
        {
            string link = Path.Combine(windowsRecent, Path.GetFileName(file) + ".url");
            File.WriteAllText(link, "[InternetShortcut]\r\nURL=" + new Uri(file).AbsoluteUri);
            File.SetLastWriteTimeUtc(link, shellTime.UtcDateTime);
        }

        DetectedApp[] apps =
        [
            new("craft:wordcraft", "WordCraft", "", [new(AppTargetKind.Executable, executable)]),
            new("craft:photocraft", "PhotoCraft", "", [new(AppTargetKind.Executable, executable)]),
            new("craft:solidcraft", "SolidCraft", "", [new(AppTargetKind.Executable, executable)])
        ];
        var platform = new ArtCraft(new CraftRecentDocuments(roaming, _ => null), windowsRecent);
        var settings = new AppSettings();
        var externalSource = new AppPlatformRecentSource("external-documents", "External source", (output, _, _) =>
        {
            output.AddRange(Enumerable.Range(1, 60).Select(index =>
                new RecentItem($"Document {index}", $"https://example.com/{index}.docx", DateTimeOffset.UtcNow.AddMinutes(-index), "external-editor", "External source", true)));
            return true;
        });
        var installed = apps.Select(app => app.Key).Append("external-editor").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = Recent.GetItems(settings, installed, platform.GetRecentSources(settings, apps, default).Append(externalSource), default);
        var craftItems = result.Items.Where(item => item.App != "external-editor").ToArray();
        check(result is { Items.Count: 66, Warnings.Count: 0 } && craftItems.All(item => item.Location != missingText && item.Location != ownCache),
            "ArtCraft records coexist with other sources and exclude missing files and the private catalog cache");
        check(craftItems.Single(item => item.Location == solidFile) is { TimeKind: DocumentTimeKind.Recorded } solid
            && solid.Timestamp == shellTime && solid.Source.Contains(Text.T("SourceWindows"))
            && craftItems.Single(item => item.Location == untimedSolid) is { TimeKind: DocumentTimeKind.Modified } modifiedSolid
            && modifiedSolid.Timestamp == File.GetLastWriteTimeUtc(untimedSolid),
            "SolidCraft uses the Windows visit when available and falls back to the file modification time");
        check(craftItems.Single(item => item.Location == shellText) is { App: "craft:wordcraft", TimeKind: DocumentTimeKind.Recorded } shell
            && shell.Timestamp == shellTime && shell.Source.Contains(Text.T("SourceWindows"))
            && craftItems.Where(item => item.App == "craft:wordcraft" && item.TimeKind == DocumentTimeKind.Modified).Select(item => item.Location)
                .SequenceEqual([firstText, secondText]),
            "Windows matches full ArtCraft paths while unmatched records display their modification time in upstream order");
        check(craftItems.Single(item => item.Location == project) is { AllowDirectory: true } bundle
            && LaunchService.ForDocument(bundle.Location, bundle.AllowDirectory).FileName == project
            && platform.DirectoryDocumentApplication(bundle) == "craft:photocraft",
            "directory-based ArtCraft projects remain valid click targets");
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond(request));
    }
}
