using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EricWorkHub;

#region Entry points

internal sealed class ArtCraft : IAppPlatform
{
    private static readonly string CacheDirectory = Path.Combine(ConfigService.SystemCachePath, "craft");
    private static readonly string DescriptionCacheDirectory = Path.Combine(CacheDirectory, "descriptions");
    private static readonly CraftInstallation Installation = new(WriteLog);
    private static readonly CraftDescriptions Descriptions = new(DescriptionCacheDirectory, WriteLog);
    private static readonly CraftManagerService Manager = new(Path.Combine(ConfigService.TemporaryPath, "craft", "setup"), AppVersion.Version,
        Installation.FindLauncher, WriteLog, prepareDescriptions: token => Descriptions.PrepareAsync(token, force: true));

    private static readonly IArtCraftRecentDocuments DefaultRecentDocuments =
        new CraftRecentDocuments(DesktopFolders.GetPath(Environment.SpecialFolder.ApplicationData), Environment.GetEnvironmentVariable);
    private readonly IArtCraftRecentDocuments _recentDocuments;
    private readonly string? _windowsRecentDirectory;

    public ArtCraft() : this(DefaultRecentDocuments) { }
    internal ArtCraft(IArtCraftRecentDocuments recentDocuments, string? windowsRecentDirectory = null)
    {
        _recentDocuments = recentDocuments;
        _windowsRecentDirectory = windowsRecentDirectory;
    }

    public AppPlatformInfo Info { get; } = new("artcraft", 10, "AppsTabArtCraft", DescriptionKey: "AppsTabArtCraftDescription");

    public string? ApplicationName(string key) => CraftInstallation.Products.FirstOrDefault(app => key == "craft:" + app.Id)?.Name;

    public string? DirectoryDocumentApplication(RecentItem item) =>
        item.AppKeys.FirstOrDefault(key => key == "craft:photocraft");

    public Task<AppPlatformDetection> DetectApplicationsAsync(CancellationToken token) =>
        Task.Run(() =>
        {
            var apps = Descriptions.Apply(Installation.Detect(token), token)
                .OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
                .Select(app => new DetectedApp("craft:" + app.Id, app.Name, app.Description, [new(AppTargetKind.Executable, app.Executable)]))
                .ToArray();
            return new AppPlatformDetection(apps, []);
        }, token);

    public async Task<AppPlatformManagerResult> OpenManagerAsync(CancellationToken token, IProgress<AppPlatformProgress> progress)
    {
        using var operation = LogService.StartOperation("Craft", "OpenCraftManager");
        var result = await Manager.RunAsync(token, new AppPlatformManagerProgress(progress, stage => stage switch
        {
            ApplicationManagerStage.VerifyingInstaller => "CraftManagerVerifying",
            ApplicationManagerStage.Installing => "CraftManagerInstalling",
            _ => "CraftManagerDownloading"
        }));
        LogService.Write("Craft", $"Craft manager result={result}", level: result == ArtCraftManagerResult.Failed ? LogService.LogLevel.Error : LogService.LogLevel.Info);
        return result switch
        {
            ArtCraftManagerResult.Installed => new(Text.T("CraftManagerInstalled"), AppPlatformMessageKind.Success),
            ArtCraftManagerResult.RestartRequired => new(Text.T("CraftManagerRestartRequired")),
            ArtCraftManagerResult.Busy => new(Text.T("CraftManagerBusy")),
            ArtCraftManagerResult.Failed => new(Text.T("CraftManagerFailed"), AppPlatformMessageKind.Error),
            _ => new()
        };
    }

    public IEnumerable<AppPlatformRecentSource> GetRecentSources(AppSettings settings, IReadOnlyList<DetectedApp> apps, CancellationToken token)
    {
        var windowsTimes = new Lazy<IReadOnlyDictionary<string, DateTimeOffset>>(() => ReadWindowsTimes(settings, token));
        foreach (var app in apps.Where(app => app.IsInstalled && CraftRecentDocuments.Supports(app.Key)))
        {
            token.ThrowIfCancellationRequested();
            string name = Text.F("AppRecent", app.Name);
            yield return new(app.Key, name, (output, _, cancellation) =>
            {
                var result = _recentDocuments.Read(app, cancellation);
                foreach (var document in result.Documents)
                {
                    if (string.Equals(Path.GetDirectoryName(document.Path), DescriptionCacheDirectory, StringComparison.OrdinalIgnoreCase)) continue;
                    bool directory = (document.AppKey, DocumentLocation.Extension(document.Path))
                        is ("craft:photocraft", ".pcraft") or ("craft:anicraft", ".xfl");
                    bool hasWindowsTime = windowsTimes.Value.TryGetValue(DocumentLocation.Identity(document.Path), out var recordedAt);
                    if (!Recent.TryCreate(document.Path, document.AppKey, name, hasWindowsTime ? recordedAt : null, out var item,
                        allowDirectory: directory, sourceOrder: document.SourceOrder)) continue;
                    var recent = item!;
                    if (hasWindowsTime)
                        recent = recent with
                        {
                            TimeKind = DocumentTimeKind.Recorded,
                            Source = name + Text.T("ListSeparator") + Text.T("SourceWindows")
                        };
                    output.Add(recent);
                }
                return result.Status != ArtCraftRecentStatus.Unavailable;
            });
        }
    }

    private IReadOnlyDictionary<string, DateTimeOffset> ReadWindowsTimes(AppSettings settings, CancellationToken token)
    {
        var matches = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        try
        {
            foreach (var (target, recordedAt) in WindowsRecentLinks.Read(settings, token, _windowsRecentDirectory))
                if (DocumentLocation.TryParse(target, out var path, out var cloud) && !cloud)
                    matches.TryAdd(DocumentLocation.Identity(path), recordedAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogService.Write("Craft", "Windows recent timestamps unavailable", ex, level: LogService.LogLevel.Debug);
        }
        return matches;
    }

    private static void WriteLog(string message, Exception? error) =>
        LogService.Write("Craft", message, error, level: error == null ? LogService.LogLevel.Info : LogService.LogLevel.Debug);

#region Text

    private static readonly Lazy<IReadOnlyDictionary<string, Dictionary<string, string>>> LocalText = new(() => Text.ReadYaml(PlatformTextYaml));
    public IReadOnlyDictionary<string, Dictionary<string, string>> TextResources => LocalText.Value;

    private const string PlatformTextYaml = """
        Zh-CN:
          AppsTabArtCraft: ArtCraft
          AppsTabArtCraftDescription: ArtCraft 创作工具套件
          CraftManagerDownloading: 正在下载 ArtCraft Launcher 安装包
          CraftManagerVerifying: 正在校验 ArtCraft Launcher 安装包
          CraftManagerInstalling: 正在安装 ArtCraft Launcher
          CraftManagerInstalled: ArtCraft Launcher 已安装，再次唤起管理器即可打开。
          CraftManagerRestartRequired: ArtCraft Launcher 已安装，重新启动 Windows 后即可打开。
          CraftManagerBusy: 正在处理 ArtCraft Launcher 安装，请稍候。
          CraftManagerFailed: 无法打开或安装 ArtCraft Launcher，请检查网络或稍后重试，详情见日志。
        EN:
          AppsTabArtCraft: ArtCraft
          AppsTabArtCraftDescription: ArtCraft creative tools
          CraftManagerDownloading: Downloading the ArtCraft Launcher installer
          CraftManagerVerifying: Verifying the ArtCraft Launcher installer
          CraftManagerInstalling: Installing ArtCraft Launcher
          CraftManagerInstalled: ArtCraft Launcher is installed. Open the manager again to launch it.
          CraftManagerRestartRequired: ArtCraft Launcher is installed. Restart Windows to open it.
          CraftManagerBusy: ArtCraft Launcher is being installed. Please wait.
          CraftManagerFailed: Could not open or install ArtCraft Launcher. Check your connection or try again later. See the log for details.
        """;

#endregion

}

#endregion

#region Installation detection

internal sealed record CraftApplication(string Id, string Name, string Executable, string Description = "");

internal sealed record CraftProduct(string Id, string Name, string Publisher = CraftInstallation.Publisher,
    string? FormerId = null, string? FormerName = null)
{
    public string[] Executables { get; } = FormerId == null ? [Id + ".exe"] : [Id + ".exe", FormerId + ".exe"];
    public string[] Names { get; } = FormerName == null ? [Name] : [Name, FormerName];
}

internal sealed class CraftInstallation(Action<string, Exception?> log)
{
    internal const string Publisher = "Learning Machines LLC";
    internal const string LauncherName = "ArtCraft Launcher";
    internal static readonly CraftProduct Launcher = new("artcraft-launcher", LauncherName);
    internal static readonly CraftProduct[] Products =
    [
        new("photocraft", "PhotoCraft"), new("vectorcraft", "VectorCraft"), new("filmcraft", "FilmCraft"),
        new("lightcraft", "LightCraft"), new("pdfcraft", "PdfCraft", FormerId: "printcraft", FormerName: "PrintCraft"),
        new("effectcraft", "EffectCraft"), new("anicraft", "AniCraft"), new("designcraft", "DesignCraft"),
        new("figcraft", "FigCraft"), new("soundcraft", "SoundCraft"), new("wordcraft", "WordCraft"),
        new("deckcraft", "DeckCraft"), new("cadcraft", "CADCraft"), new("gridcraft", "GridCraft"),
        new("texturecraft", "TextureCraft"), new("materialcraft", "MaterialCraft"), new("craft-anything", "Craft Anything"),
        new("solidcraft", "SolidCraft", "SolidCraft contributors"), new("mailcraft", "MailCraft", "MailCraft contributors")
    ];

    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\";
    private static readonly string Local = DesktopFolders.GetPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string[] UserRoots = [Path.Combine(Local, "Programs")];
    private static readonly string[] MachineRoots = new[] { Environment.GetEnvironmentVariable("ProgramW6432"),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
        .OfType<string>().Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private sealed record Registration(CraftProduct Product, Version? Version, string? Executable);

    public IReadOnlyList<CraftApplication> Detect(CancellationToken token)
    {
        var registrations = ReadRegistrations([.. Products, Launcher], token);
        string? launcher = ResolveLauncher(registrations);
        string? launcherFolder = Path.GetDirectoryName(launcher);
        var manifest = launcherFolder != null && File.Exists(Path.Combine(launcherFolder, "portable.txt"))
            ? ReadManifest(Path.Combine(launcherFolder, "ArtCraftLauncherData", "data", "installed.json"))
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var normalManifest = ReadManifest(Path.Combine(Local, LauncherName, "installed.json"));
        var result = new List<CraftApplication>();
        foreach (var product in Products)
        {
            token.ThrowIfCancellationRequested();
            string? executable = ManifestExecutable(manifest, product) ?? ManifestExecutable(normalManifest, product)
                ?? ResolveRegistration(product, registrations);
            if (executable == null) continue;
            result.Add(new(product.Id, product.Name, executable));
        }
        if (result.Count != 0) log($"Craft application discovery complete installed={result.Count}", null);
        return result;
    }

    public string? FindLauncher(CancellationToken token) => ResolveLauncher(ReadRegistrations([Launcher], token));

    private string? ResolveLauncher(List<Registration> registrations)
    {
        string? registered = ResolveRegistration(Launcher, registrations) ?? CandidatePaths(Launcher).FirstOrDefault();
        if (registered != null) return registered;
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName(Launcher.Id);
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.SessionId == current.SessionId && ExecutableAt(process.MainModule?.FileName, Launcher) is { } portable
                        && File.Exists(Path.Combine(Path.GetDirectoryName(portable)!, "portable.txt"))) return portable;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                { log("Running portable Craft Launcher unavailable", ex); }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        return null;
    }

    private List<Registration> ReadRegistrations(CraftProduct[] products, CancellationToken token)
    {
        var result = new List<Registration>();
        foreach (var (hive, view) in RegistryScopes)
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = OpenKey(root, Uninstall);
            foreach (string key in uninstall?.GetSubKeyNames() ?? [])
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(key, "B", out _)) continue;
                using var entry = OpenKey(uninstall!, key);
                string? name = entry?.GetValue("DisplayName") as string;
                string? publisher = entry?.GetValue("Publisher") as string;
                var product = products.FirstOrDefault(app => app.Publisher == publisher && app.Names.Contains(name));
                if (product == null) continue;
                var version = ParseVersion(entry?.GetValue("DisplayVersion") as string);
                string? executable = InFolder(entry?.GetValue("InstallLocation") as string, product)
                    ?? RegisteredPaths(root, product).FirstOrDefault()
                    ?? InRoots(product, hive == RegistryHive.CurrentUser ? UserRoots : MachineRoots).FirstOrDefault();
                result.Add(new(product, version, executable));
            }
        }
        return result;
    }

    private static readonly (RegistryHive Hive, RegistryView View)[] RegistryScopes =
        [(RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default)];

    private string? ResolveRegistration(CraftProduct product, List<Registration> registrations)
    {
        var newest = registrations.Where(entry => entry.Product == product).OrderByDescending(entry => entry.Version).FirstOrDefault();
        if (newest == null || newest.Executable != null) return newest?.Executable;
        var paths = CandidatePaths(product).ToArray();
        return paths.FirstOrDefault(path => newest.Version != null && ParseVersion(FileVersionInfo.GetVersionInfo(path).ProductVersion) == newest.Version)
            ?? paths.FirstOrDefault();
    }

    private static Version? ParseVersion(string? value) => Version.TryParse(value?.Split('-', '+')[0], out var version)
        ? new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)) : null;

    private IEnumerable<string> CandidatePaths(CraftProduct product)
    {
        foreach (var (hive, view) in RegistryScopes)
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            foreach (string path in RegisteredPaths(root, product)) yield return path;
        }
        foreach (string path in InRoots(product, [.. UserRoots, .. MachineRoots])) yield return path;
    }

    private IEnumerable<string> RegisteredPaths(RegistryKey root, CraftProduct product)
    {
        using var productKey = OpenKey(root, @"SOFTWARE\" + product.Name);
        if (InFolder(productKey?.GetValue("InstallDir") as string, product) is { } known) yield return known;
        if (product == Launcher)
        {
            using var publisherKey = OpenKey(root, $@"SOFTWARE\{Publisher}\{LauncherName}");
            if (InFolder(publisherKey?.GetValue("InstallDir") as string, product) is { } launcher) yield return launcher;
        }
        foreach (string executable in product.Executables)
        {
            using var appPath = OpenKey(root, AppPaths + executable);
            if (ExecutableAt(appPath?.GetValue(null) as string, product) is { } path) yield return path;
        }
    }

    private static IEnumerable<string> InRoots(CraftProduct product, string[] roots)
    {
        var folders = roots.Select(root => Path.Combine(root, "ArtCraft"));
        if (product == Launcher)
            foreach (string folder in folders)
                if (InFolder(Path.Combine(folder, "Launcher"), product) is { } path) yield return path;
        foreach (string folder in folders.Concat(roots))
        foreach (string name in product.Names)
            if (InFolder(Path.Combine(folder, name), product) is { } path) yield return path;
    }

    private RegistryKey? OpenKey(RegistryKey root, string name)
    {
        try { return root.OpenSubKey(name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log("Craft registry entry unavailable", ex);
            return null;
        }
    }

    internal Dictionary<string, string> ReadManifest(string file)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 4 * 1024 * 1024) return paths;
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("apps", out var apps)
                || apps.ValueKind != JsonValueKind.Object) return paths;
            foreach (var app in apps.EnumerateObject())
                if (app.Value.ValueKind == JsonValueKind.Object && app.Value.TryGetProperty("path", out var path)
                    && path.ValueKind == JsonValueKind.String && path.GetString() is { } executable) paths[app.Name] = executable;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        { log("Craft installation manifest unavailable", ex); }
        return paths;
    }

    internal static string? ManifestExecutable(IReadOnlyDictionary<string, string> paths, CraftProduct product) =>
        ExecutableAt(paths.GetValueOrDefault(product.Id), product)
        ?? (product.FormerId != null ? ExecutableAt(paths.GetValueOrDefault(product.FormerId), product) : null);

    private static string? InFolder(string? folder, CraftProduct product)
    {
        folder = LocalPath(folder);
        return folder == null ? null : product.Executables.Select(name => ExecutableAt(Path.Combine(folder, name), product)).FirstOrDefault(path => path != null);
    }

    internal static string? ExecutableAt(string? path, CraftProduct product)
    {
        path = LocalPath(path);
        if (path == null || !product.Executables.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)) return null;
        try { return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    private static string? LocalPath(string? value)
    {
        string? path = value?.Trim().Trim('"');
        if (path?.StartsWith(@"\\?\", StringComparison.Ordinal) == true) path = path[4..];
        if (path == null || path.Length < 3 || path[1] != ':' || !char.IsAsciiLetter(path[0]) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (ArgumentException) { return null; }
    }
}

#endregion

#region Application descriptions

internal sealed class CraftDescriptions(string cacheDirectory, Action<string, Exception?> log, HttpClient? http = null, CultureInfo? uiCulture = null)
{
    private const string Revision = "59e3f27f9e27a5b71f4798f60ae35c186b94b315";
    private const string English = "en", SimplifiedChinese = "zh-CN", TraditionalChinese = "zh-TW";
    private const int MaximumCatalogBytes = 512 * 1024;
    private static readonly HashSet<string> ProductIds = CraftInstallation.Products.Select(product => product.Id).ToHashSet(StringComparer.Ordinal);
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = MaximumCatalogBytes
    };
    private readonly string _language = LanguageFor(uiCulture ?? CultureInfo.CurrentUICulture);
    private readonly object _sync = new();
    private bool _cacheChecked;
    private IReadOnlyDictionary<string, string>? _descriptions;
    private Task? _fetch;
    private long _retryAfter;

    public IReadOnlyList<CraftApplication> Apply(IReadOnlyList<CraftApplication> apps, CancellationToken token)
    {
        if (apps.Count == 0) return apps;
        _ = PrepareAsync(token);
        IReadOnlyDictionary<string, string>? descriptions;
        lock (_sync) descriptions = _descriptions;
        if (descriptions == null) return apps;
        return apps.Select(app => app with { Description = descriptions.GetValueOrDefault(app.Id, string.Empty) }).ToArray();
    }

    public Task PrepareAsync(CancellationToken token, bool force = false)
    {
        lock (_sync)
        {
            if (_fetch is { IsCompleted: false }) return _fetch;
            if (token.IsCancellationRequested) return Task.CompletedTask;
            string catalogLocale = _language == English ? SimplifiedChinese : _language;
            if (!_cacheChecked)
            {
                _descriptions = ReadCache(catalogLocale);
                if (_language == English && _descriptions == null) _descriptions = ReadCache(TraditionalChinese);
                _cacheChecked = true;
            }
            if (_descriptions != null || (!force && Environment.TickCount64 < _retryAfter)) return Task.CompletedTask;
            _retryAfter = Environment.TickCount64 + 300_000;
            return _fetch = DownloadAsync(catalogLocale, token);
        }
    }

    private string CacheFile(string language) => Path.Combine(cacheDirectory, $"{Revision}-{language}.tsv");

    private IReadOnlyDictionary<string, string>? ReadCache(string language)
    {
        try
        {
            var file = new FileInfo(CacheFile(language));
            if (!file.Exists || file.Length > MaximumCatalogBytes) return null;
            var parsed = Parse(File.ReadAllText(file.FullName), _language);
            return parsed.Count == 0 ? null : parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Could not read cached Craft translations locale={language}", ex);
            return null;
        }
    }

    private async Task DownloadAsync(string language, CancellationToken token)
    {
        try
        {
            string source = $"https://raw.githubusercontent.com/storytold/craft-launcher/{Revision}/crates/ui-egui/src/i18n/{language}.tsv";
            string body = await (http ?? Client).GetStringAsync(source, token).ConfigureAwait(false);
            if (Encoding.UTF8.GetByteCount(body) > MaximumCatalogBytes) throw new InvalidDataException("Official Craft catalog exceeds its size limit");
            var parsed = Parse(body, _language);
            if (parsed.Count == 0) throw new InvalidDataException("No matching official Craft descriptions");
            string file = CacheFile(language);
            string pending = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(cacheDirectory);
                await File.WriteAllTextAsync(pending, body, token).ConfigureAwait(false);
                File.Move(pending, file, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { log("Could not cache Craft translations", ex); }
            finally
            {
                try { File.Delete(pending); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { log("Could not clean up the temporary Craft translation file", ex); }
            }
            lock (_sync) _descriptions = parsed;
            log($"Official Craft descriptions loaded locale={language} count={parsed.Count}", null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (_sync) _retryAfter = 0;
        }
        catch (Exception ex)
        {
            log($"Official Craft descriptions unavailable locale={language}", ex);
        }
    }

    internal static string LanguageFor(CultureInfo culture)
    {
        if (Text.DetectSystemLanguage(culture) != Text.ChineseLanguage) return English;
        bool traditional = culture.Name.Contains("-Hant", StringComparison.OrdinalIgnoreCase)
            || (!culture.Name.Contains("-Hans", StringComparison.OrdinalIgnoreCase)
                && (culture.Name.EndsWith("-HK", StringComparison.OrdinalIgnoreCase)
                    || culture.Name.EndsWith("-MO", StringComparison.OrdinalIgnoreCase)
                    || culture.Name.EndsWith("-TW", StringComparison.OrdinalIgnoreCase)));
        return traditional ? TraditionalChinese : SimplifiedChinese;
    }

    internal static Dictionary<string, string> Parse(string tsv, string language)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StringReader(tsv);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            if (fields.Length != 3 || !ProductIds.Contains(fields[0]) || !IsDescription(fields[1])) continue;
            string description = language != English && IsDescription(fields[2]) ? fields[2] : fields[1];
            result.TryAdd(fields[0], description);
        }
        return result;
    }

    private static bool IsDescription(string value) =>
        value.Length is > 0 and <= 240 && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}

#endregion

#region Launcher management

internal enum ArtCraftManagerResult { Opened, Installed, RestartRequired, Busy, Cancelled, Failed }

internal sealed class CraftManagerService(string directory, string clientVersion, Func<CancellationToken, string?> findLauncher,
    Action<string, Exception?> log, HttpClient? http = null, Action<ProcessStartInfo>? start = null,
    Func<ProcessStartInfo, CancellationToken, Task<int>>? runInstaller = null, Func<CancellationToken, Task>? prepareDescriptions = null)
{
    private const string Repository = "storytold/craft-launcher";
    private const int MaximumReleaseBytes = 512 * 1024;
    private const long MaximumInstallerBytes = 128L * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = http ?? Client;
    private readonly Action<ProcessStartInfo> _start = start ?? Start;

    internal sealed record Installer(Uri Uri, byte[] Sha256, long Size);

    public async Task<ArtCraftManagerResult> RunAsync(CancellationToken token, IProgress<ApplicationManagerProgress>? progress = null)
    {
        if (!await _gate.WaitAsync(0, token)) return ArtCraftManagerResult.Busy;
        try
        {
            if (await TryOpenLauncherAsync(token)) return ArtCraftManagerResult.Opened;
            if (Distribution.IsStoreBuild)
            {
                await Task.Run(() => _start(new($"https://github.com/{Repository}") { UseShellExecute = true }), token);
                log("Official ArtCraft Launcher page opened", null);
                return ArtCraftManagerResult.Opened;
            }
            Directory.CreateDirectory(directory);
            using var lease = OpenLease();
            if (lease == null) return ArtCraftManagerResult.Busy;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            progress?.Report(new(ApplicationManagerStage.DownloadingInstaller));
            string path = Path.Combine(directory, "ArtCraftLauncher.msi");
            string partial = path + ".part";
            try
            {
                File.Delete(partial);
                var installer = await GetLatestAsync(timeout.Token);
                await DownloadAsync(installer, partial, progress, timeout.Token);
                if (await TryOpenLauncherAsync(token)) return ArtCraftManagerResult.Opened;
                token.ThrowIfCancellationRequested();
                File.Move(partial, path, true);
                progress?.Report(new(ApplicationManagerStage.Installing));
                var command = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory
                };
                foreach (string argument in new[] { "/i", path, "/qn", "/norestart" }) command.ArgumentList.Add(argument);
                Task descriptions = prepareDescriptions?.Invoke(token) ?? Task.CompletedTask;
                int exitCode = await (runInstaller ?? RunInstallerAsync)(command, token);
                if (exitCode is 0 or 1641 or 3010) await descriptions;
                log($"Silent ArtCraft Launcher installation ended exitCode={exitCode}", null);
                return exitCode switch
                {
                    0 => ArtCraftManagerResult.Installed,
                    1641 or 3010 => ArtCraftManagerResult.RestartRequired,
                    1602 => ArtCraftManagerResult.Cancelled,
                    _ => ArtCraftManagerResult.Failed
                };
            }
            finally
            {
                try { File.Delete(partial); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { log("Partial installer cleanup deferred", ex); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            log("User cancelled ArtCraft Launcher setup", null);
            return ArtCraftManagerResult.Cancelled;
        }
        catch (Exception ex)
        {
            log("ArtCraft Launcher open or install failed", ex);
            return ArtCraftManagerResult.Failed;
        }
        finally { _gate.Release(); }
    }

    private Task<bool> TryOpenLauncherAsync(CancellationToken token) => Task.Run(() =>
    {
        string? path = findLauncher(token);
        token.ThrowIfCancellationRequested();
        if (path == null) return false;
        _start(new(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! });
        log("Installed ArtCraft Launcher opened", null);
        return true;
    }, token);

    private async Task<Installer> GetLatestAsync(CancellationToken token)
    {
        using var request = CreateRequest(new($"https://api.github.com/repos/{Repository}/releases/latest"));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        await CopyAsync(input, output, MaximumReleaseBytes, null, null, token);
        output.Position = 0;
        using var json = await JsonDocument.ParseAsync(output, cancellationToken: token);
        return SelectInstaller(json.RootElement, RuntimeInformation.OSArchitecture);
    }

    internal static Installer SelectInstaller(JsonElement release, Architecture architecture)
    {
        string platform = architecture switch
        {
            Architecture.X64 => "x64", Architecture.Arm64 => "arm64", Architecture.X86 => "x86",
            _ => throw new PlatformNotSupportedException()
        };
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()
            || !Regex.IsMatch(tag, @"\Av[0-9]{1,8}\.[0-9]{1,8}\.[0-9]{1,8}\z"))
            throw new InvalidDataException("Expected a stable ArtCraft Launcher release");
        string name = $"artcraft-launcher-{tag[1..]}-windows-{platform}.msi";
        var uri = new Uri($"https://github.com/{Repository}/releases/download/{tag}/{name}");
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name) continue;
            string? digest = asset.GetProperty("digest").GetString();
            long size = asset.GetProperty("size").GetInt64();
            if (asset.GetProperty("browser_download_url").GetString() != uri.AbsoluteUri || size is <= 0 or > MaximumInstallerBytes
                || digest == null || !Regex.IsMatch(digest, @"\Asha256:[0-9a-fA-F]{64}\z"))
                throw new InvalidDataException("ArtCraft Launcher asset has invalid release metadata");
            return new(uri, Convert.FromHexString(digest[7..]), size);
        }
        throw new InvalidDataException("No ArtCraft Launcher MSI for this Windows architecture");
    }

    private async Task DownloadAsync(Installer installer, string file, IProgress<ApplicationManagerProgress>? progress, CancellationToken token)
    {
        Uri uri = installer.Uri;
        for (int redirects = 0; redirects <= 4; redirects++)
        {
            using var request = CreateRequest(uri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (response.Headers.Location == null || !IsAssetRedirect(new Uri(uri, response.Headers.Location)))
                    throw new InvalidDataException("ArtCraft download redirected outside GitHub release storage");
                uri = new Uri(uri, response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != installer.Size)
                throw new InvalidDataException("ArtCraft installer length differs from release metadata");
            await using var input = await response.Content.ReadAsStreamAsync(token);
            await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int lastPercent = -1;
            void ReportBytes(long downloaded)
            {
                int percent = (int)(100 * downloaded / installer.Size);
                if (percent == lastPercent) return;
                lastPercent = percent;
                progress?.Report(new(ApplicationManagerStage.DownloadingInstaller, percent));
            }
            ReportBytes(0);
            long size = await CopyAsync(input, output, installer.Size, hash, ReportBytes, token);
            progress?.Report(new(ApplicationManagerStage.VerifyingInstaller));
            if (size != installer.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), installer.Sha256))
                throw new InvalidDataException("ArtCraft installer SHA-256 or length differs from release metadata");
            return;
        }
        throw new HttpRequestException("Too many ArtCraft installer redirects");
    }

    internal static bool IsAssetRedirect(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    private HttpRequestMessage CreateRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("EricWorkHub/" + clientVersion);
        return request;
    }

    private FileStream? OpenLease()
    {
        try { return new(Path.Combine(directory, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private static void Start(ProcessStartInfo info) { using var process = Process.Start(info); }

    private static async Task<int> RunInstallerAsync(ProcessStartInfo command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(command) ?? throw new InvalidOperationException("Windows Installer did not start");
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static async Task<long> CopyAsync(Stream input, Stream output, long maximum, IncrementalHash? hash, Action<long>? transferred, CancellationToken token)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, token)) != 0)
        {
            total += count;
            if (total > maximum) throw new InvalidDataException("ArtCraft response exceeded its size limit");
            hash?.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            transferred?.Invoke(total);
        }
        return total;
    }
}

#endregion

#region Recent documents

internal interface IArtCraftRecentDocuments
{
    ArtCraftRecentResult Read(DetectedApp application, CancellationToken token);
}

internal enum ArtCraftRecentStatus { Success, Unsupported, NotInstalled, Unavailable }
internal sealed record ArtCraftRecentDocument(string AppKey, string Path, int SourceOrder);
internal sealed record ArtCraftRecentResult(ArtCraftRecentStatus Status, IReadOnlyList<ArtCraftRecentDocument> Documents);

internal sealed class CraftRecentDocuments(string roamingDirectory, Func<string, string?> environment) : IArtCraftRecentDocuments
{
    private const string AppKeyPrefix = "craft:";
    private const int MaximumSettingsBytes = 8 * 1024 * 1024;
    private const int MaximumRecords = 256;
    private const int MaximumPathLength = 32767;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly string[] PortableText = ["portable.txt"];
    private sealed record SettingsFile(string Name, Func<string, string?[]> ReadPaths);
    private sealed record Profile(string Directory, SettingsFile[] Files, string? Override = null, string? Disabled = null,
        string? PortableDirectory = null, string[]? PortableMarkers = null, string? LegacyDirectory = null, bool IgnoreEmptyOverride = false);

    private static readonly IReadOnlyDictionary<string, Profile> Profiles = new Dictionary<string, Profile>(StringComparer.Ordinal)
    {
        ["photocraft"] = new("PhotoCraft", [new("config.toml", ReadPhotoCraftToml), Json("preferences.json", "fileHandling.recentFiles")],
            Override: "PHOTOCRAFT_CONFIG_DIR", PortableDirectory: "PhotoCraftData", PortableMarkers: ["portable.txt", "PhotoCraft.portable"], IgnoreEmptyOverride: true),
        ["vectorcraft"] = new("VectorCraft", [Json("ui.json", "recent_files")],
            Override: "VECTORCRAFT_CONFIG_DIR", Disabled: "VECTORCRAFT_NO_PREFS", PortableDirectory: "VectorCraftData",
            PortableMarkers: ["portable.txt", "VectorCraft.portable"], LegacyDirectory: "DrawCraft"),
        ["filmcraft"] = new("FilmCraft", [Json("preferences.json", "general.recentProjects")],
            Override: "FILMCRAFT_DATA_DIR", PortableDirectory: "data", PortableMarkers: PortableText, IgnoreEmptyOverride: true),
        ["pdfcraft"] = new(EframeDirectory("PdfCraft"), [new("app.ron", ReadPdfCraft)],
            PortableDirectory: "PdfCraftData", PortableMarkers: ["portable.txt", "PdfCraft.portable"], LegacyDirectory: EframeDirectory("PrintCraft")),
        ["effectcraft"] = new("EffectCraft", [Json("prefs.json", "recentProjects")],
            Override: "EFFECTCRAFT_CONFIG_DIR", PortableDirectory: "EffectCraftData", PortableMarkers: ["portable.txt", "EffectCraft.portable"]),
        ["anicraft"] = new("AniCraft", [Json("prefs.json", "recent", entryPath: "path")],
            PortableDirectory: "data", PortableMarkers: ["anicraft-portable"]),
        ["designcraft"] = new("DesignCraft", [Json("prefs.json", "recentFiles")],
            Override: "DESIGNCRAFT_CONFIG_DIR", Disabled: "DESIGNCRAFT_NO_PREFS", PortableDirectory: "DesignCraftData", PortableMarkers: PortableText),
        ["figcraft"] = new("FigCraft", [new("state.json", ReadFigCraft)],
            Override: "FIGCRAFT_CONFIG_DIR", PortableDirectory: "config", PortableMarkers: ["portable"]),
        ["soundcraft"] = new("SoundCraft", [Json("ui.json", "recent_sessions")],
            Override: "SOUNDCRAFT_CONFIG_DIR", PortableDirectory: "SoundCraftData", PortableMarkers: PortableText),
        ["wordcraft"] = new("WordCraft", [Json("ui.json", "recent")],
            Override: "WORDCRAFT_PROFILE_DIR", Disabled: "WORDCRAFT_NO_PREFS", IgnoreEmptyOverride: true),
        ["deckcraft"] = new("DeckCraft", [Json("ui.json", "recent")], Disabled: "DECKCRAFT_NO_PREFS"),
        ["cadcraft"] = new(EframeDirectory("ai.storyteller.cadcraft"), [new("app.ron", ReadCadCraft)]),
        ["gridcraft"] = new("GridCraft", [Json("ui.json", "recent")], Disabled: "GRIDCRAFT_NO_PREFS"),
        ["texturecraft"] = new(EframeDirectory("TextureCraft"), [Json("ui.json", "recent"), new("app.ron", ReadTextureCraft)],
            Disabled: "TEXTURECRAFT_NO_PREFS"),
        ["materialcraft"] = new(EframeDirectory("MaterialCraft"), [new("app.ron", ReadMaterialCraft)], Disabled: "MATERIALCRAFT_NO_PREFS"),
        ["solidcraft"] = new(EframeDirectory("SolidCraft"), [new("app.ron", ReadSolidCraft)], Override: "SOLIDCRAFT_SETTINGS_DIR")
    };

    public ArtCraftRecentResult Read(DetectedApp application, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string key = application.Key;
        if (!TryGetProfile(key, out var profile)) return new(ArtCraftRecentStatus.Unsupported, []);
        if (!application.IsInstalled) return new(ArtCraftRecentStatus.NotInstalled, []);
        try
        {
            string? executable = application.Targets.FirstOrDefault(target => target.Kind == AppTargetKind.Executable)?.Value;
            foreach (string directory in GetProfileDirectories(profile!, executable))
            foreach (var source in profile!.Files)
            {
                token.ThrowIfCancellationRequested();
                string? content = ReadSettings(Path.Combine(directory, source.Name));
                if (content == null) continue;
                return new(ArtCraftRecentStatus.Success, ToDocuments(key, source.ReadPaths(content), token));
            }
            return new(ArtCraftRecentStatus.Success, []);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException
            or FormatException or JsonException or DecoderFallbackException or RegexMatchTimeoutException)
        {
            LogService.Write("Craft", $"Recent documents unavailable app={key} error={ex.GetType().Name}", level: LogService.LogLevel.Debug);
            return new(ArtCraftRecentStatus.Unavailable, []);
        }
    }

    internal static bool Supports(string key) => TryGetProfile(key, out _);

    private static bool TryGetProfile(string key, out Profile? profile)
    {
        profile = null;
        return key.StartsWith(AppKeyPrefix, StringComparison.Ordinal) && Profiles.TryGetValue(key[AppKeyPrefix.Length..], out profile);
    }

    private IEnumerable<string> GetProfileDirectories(Profile profile, string? executable)
    {
        if (profile.Disabled is { } disabled && environment(disabled) != null) yield break;
        if (profile.Override is { } variable && environment(variable) is { } selected
            && (!profile.IgnoreEmptyOverride || selected.Length != 0))
        {
            if (Path.IsPathFullyQualified(selected)) yield return selected;
            else if (selected.Length != 0) throw new FormatException("Craft settings directory must be absolute");
            yield break;
        }
        if (executable != null && Path.GetDirectoryName(executable) is { } executableDirectory
            && profile.PortableMarkers is { } markers)
        {
            string? portableRoot = markers.Any(marker => File.Exists(Path.Combine(executableDirectory, marker))) ? executableDirectory : null;
            if (portableRoot == null && markers.Contains("anicraft-portable")
                && Path.GetFileName(executableDirectory) == "bin" && Path.GetDirectoryName(executableDirectory) is { } parent
                && File.Exists(Path.Combine(parent, "anicraft-portable"))) portableRoot = parent;
            if (portableRoot != null)
            {
                yield return Path.Combine(portableRoot, profile.PortableDirectory!);
                yield break;
            }
        }
        if (!Path.IsPathFullyQualified(roamingDirectory)) yield break;
        yield return Path.Combine(roamingDirectory, profile.Directory);
        if (profile.LegacyDirectory != null) yield return Path.Combine(roamingDirectory, profile.LegacyDirectory);
    }

    private static string EframeDirectory(string appId) => Path.Combine(appId, "data");

    private static string? ReadSettings(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long size = stream.Length;
            if (size > MaximumSettingsBytes) throw new InvalidDataException("Craft settings exceed their size limit");
            byte[] bytes = new byte[(int)size];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new IOException("Craft settings changed while reading");
            return Utf8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static IReadOnlyList<ArtCraftRecentDocument> ToDocuments(string appKey, string?[] paths, CancellationToken token)
    {
        var documents = new List<ArtCraftRecentDocument>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < paths.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (paths[index] is not { Length: > 0 and <= MaximumPathLength } value
                || value.Any(char.IsControl) || !DocumentLocation.TryParse(value, out var path, out var cloud) || cloud) continue;
            try { path = Path.GetFullPath(path); }
            catch (ArgumentException) { continue; }
            if (seen.Add(path.TrimEnd(Path.DirectorySeparatorChar))) documents.Add(new(appKey, path, index));
        }
        return documents;
    }

    private static SettingsFile Json(string file, string field, string? entryPath = null) =>
        new(file, text => ReadJson(text, field, entryPath));

    private static string?[] ReadJson(string text, string field, string? entryPath = null)
    {
        using var document = JsonDocument.Parse(text);
        return ReadPaths(document.RootElement, field, entryPath) ?? [];
    }

    private static string?[]? ReadPaths(JsonElement value, string field, string? entryPath = null)
    {
        foreach (string key in field.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object) throw new FormatException("Invalid Craft settings object");
            if (!value.TryGetProperty(key, out value)) return null;
        }
        if (value.ValueKind != JsonValueKind.Array) throw new FormatException("Invalid Craft recent documents list");
        return value.EnumerateArray().Take(MaximumRecords).Select(entry =>
        {
            if (entryPath != null && (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty(entryPath, out entry))) return null;
            return entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;
        }).ToArray();
    }

    private static string?[] ReadFigCraft(string text)
    {
        using var document = JsonDocument.Parse(text);
        return ReadPaths(document.RootElement, "prefs.recent_files") ?? ReadPaths(document.RootElement, "recents") ?? [];
    }

    private static string?[] ReadPdfCraft(string text) => ReadEframeJson(text, "pdfcraft", "recent", "path", "printcraft");
    private static string?[] ReadCadCraft(string text) => ReadEframeJson(text, "cadcraft.prefs", "recentFiles");
    private static string?[] ReadSolidCraft(string text) => ReadEframeJson(text, "solidcraft.prefs", "recent");
    private static string[] ReadMaterialCraft(string text) => ReadEframeRon(text, "ui");

    private static string?[] ReadTextureCraft(string text)
    {
        var storage = new HistoryText(text, ron: true).ReadRonMap();
        if (storage.TryGetValue("ui.json", out var json)) return ReadJson(json, "recent");
        return storage.TryGetValue("ui", out var ron) ? new HistoryText(ron, ron: true).ReadRonRecent() : [];
    }

    private static string?[] ReadEframeJson(string text, string key, string field, string? entryPath = null, string? legacyKey = null)
    {
        var storage = new HistoryText(text, ron: true).ReadRonMap();
        var payload = storage.GetValueOrDefault(key) ?? (legacyKey == null ? null : storage.GetValueOrDefault(legacyKey));
        return payload == null ? [] : ReadJson(payload, field, entryPath);
    }

    private static string[] ReadEframeRon(string text, string key) =>
        new HistoryText(text, ron: true).ReadRonMap().TryGetValue(key, out var payload)
            ? new HistoryText(payload, ron: true).ReadRonRecent() : [];

    private static readonly Regex PhotoCraftSection = new(@"^[ \t]*\[fileHandling\][ \t]*(?:#[^\r\n]*)?\r?$", RegexOptions.Multiline, TimeSpan.FromMilliseconds(250));
    private static readonly Regex TomlSection = new(@"^[ \t]*\[+[A-Za-z0-9_'""]", RegexOptions.Multiline, TimeSpan.FromMilliseconds(250));
    private static readonly Regex PhotoCraftRecent = new(@"^[ \t]*recentFiles[ \t]*=[ \t]*", RegexOptions.Multiline, TimeSpan.FromMilliseconds(250));

    private static string[] ReadPhotoCraftToml(string text)
    {
        var section = PhotoCraftSection.Match(text);
        if (!section.Success) return [];
        int start = section.Index + section.Length;
        var next = TomlSection.Match(text, start);
        int end = next.Success ? next.Index : text.Length;
        var field = PhotoCraftRecent.Match(text, start, end - start);
        if (!field.Success) return [];
        return new HistoryText(text[(field.Index + field.Length)..end], ron: false).ReadStringArray();
    }

    private sealed class HistoryText(string text, bool ron)
    {
        private int _index;

        public string[] ReadStringArray()
        {
            Expect('[');
            var values = new List<string>();
            while (!Take(']'))
            {
                string value = ReadString();
                if (values.Count < MaximumRecords) values.Add(value);
                if (Take(']')) break;
                Expect(',');
            }
            return values.ToArray();
        }

        public Dictionary<string, string> ReadRonMap()
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            Expect('{');
            while (!Take('}'))
            {
                string key = ReadString();
                Expect(':');
                if (!values.TryAdd(key, ReadString())) throw new FormatException("Duplicate eframe settings key");
                if (Take('}')) break;
                Expect(',');
            }
            ExpectEnd();
            return values;
        }

        public string[] ReadRonRecent()
        {
            string[] values = [];
            Expect('(');
            while (!Take(')'))
            {
                SkipTrivia();
                int start = _index;
                while (_index < text.Length && (char.IsAsciiLetterOrDigit(text[_index]) || text[_index] == '_')) _index++;
                if (_index == start) throw new FormatException("Invalid RON field");
                bool recent = text.AsSpan(start, _index - start).SequenceEqual("recent");
                Expect(':');
                if (recent) values = ReadStringArray();
                else SkipRonValue(')', 0);
                if (Take(')')) break;
                Expect(',');
            }
            ExpectEnd();
            return values;
        }

        private void SkipRonValue(char end, int depth)
        {
            if (depth > 64) throw new FormatException("RON settings nesting limit exceeded");
            SkipTrivia();
            while (_index < text.Length && text[_index] != end && (depth != 0 || text[_index] != ','))
            {
                char current = text[_index];
                switch (current)
                {
                    case '"':
                    case '\'':
                        _ = ReadString();
                        break;
                    case '(':
                    case '[':
                    case '{':
                        _index++;
                        char closing = current == '(' ? ')' : current == '[' ? ']' : '}';
                        SkipRonValue(closing, depth + 1);
                        Expect(closing);
                        break;
                    case ')':
                    case ']':
                    case '}':
                        throw new FormatException("Mismatched RON delimiter");
                    default:
                        _index++;
                        break;
                }
                SkipTrivia();
            }
        }

        private string ReadString()
        {
            SkipTrivia();
            if (_index == text.Length || text[_index] is not ('"' or '\'')) throw new FormatException("Expected a Craft settings string");
            char quote = text[_index++];
            var value = new StringBuilder();
            while (_index < text.Length)
            {
                char current = text[_index++];
                if (current == quote) return value.ToString();
                if (current != '\\' || (!ron && quote == '\'')) value.Append(current);
                else ReadEscape(value);
            }
            throw new FormatException("Unterminated Craft settings string");
        }

        private void ReadEscape(StringBuilder value)
        {
            if (_index == text.Length) throw new FormatException("Unterminated Craft settings escape");
            char escaped = text[_index++];
            switch (escaped)
            {
                case 'u' when ron:
                    if (_index == text.Length || text[_index++] != '{') throw new FormatException("Invalid RON Unicode escape");
                    int end = text.IndexOf('}', _index);
                    int digits = end - _index;
                    if (digits is < 1 or > 6) throw new FormatException("Invalid RON Unicode escape");
                    ReadHex(value, digits);
                    _index++;
                    break;
                case 'u': ReadHex(value, 4); break;
                case 'U' when !ron: ReadHex(value, 8); break;
                case 'x' when ron: ReadHex(value, 2); break;
                default:
                    value.Append(escaped switch
                    {
                        '"' => '"', '\'' => '\'', '\\' => '\\', 'n' => '\n', 'r' => '\r', 't' => '\t',
                        '0' when ron => '\0', 'b' => '\b', 'f' => '\f',
                        _ => throw new FormatException("Invalid Craft settings escape")
                    });
                    break;
            }
        }

        private void ReadHex(StringBuilder value, int length)
        {
            if (text.Length - _index < length
                || !int.TryParse(text.AsSpan(_index, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int scalar)
                || !Rune.TryCreate(scalar, out var rune)) throw new FormatException("Invalid Craft settings Unicode escape");
            value.Append(rune.ToString());
            _index += length;
        }

        private bool Take(char expected)
        {
            SkipTrivia();
            if (_index == text.Length || text[_index] != expected) return false;
            _index++;
            return true;
        }

        private void Expect(char expected)
        {
            if (!Take(expected)) throw new FormatException("Unexpected Craft settings delimiter");
        }

        private void ExpectEnd()
        {
            SkipTrivia();
            if (_index != text.Length) throw new FormatException("Unexpected data after Craft settings");
        }

        private void SkipTrivia()
        {
            while (_index < text.Length)
            {
                if (char.IsWhiteSpace(text[_index])) { _index++; continue; }
                if (ron || text[_index] != '#') break;
                while (_index < text.Length && text[_index] != '\n') _index++;
            }
        }
    }
}

#endregion
