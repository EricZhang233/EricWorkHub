using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Text;
using Windows.Management.Deployment;

namespace EricWorkHub;

#region Platform

internal sealed class MsOffice : IAppPlatform
{
    private readonly OfficeManagerService _manager = new();
    private readonly EdgeHistoryReader _edge;
    private static readonly string[] OfficeSchemes = ["ms-word", "ms-excel", "ms-powerpoint", "ms-visio", "ms-project", "ms-access", "ms-publisher"];

    public MsOffice() : this(new EdgeHistoryReader()) { }
    internal MsOffice(EdgeHistoryReader edge) => _edge = edge;

    public AppPlatformInfo Info { get; } = new("msoffice", 0, "AppsTabMsOffice", EmptyTextKey: "AppsEmpty", DescriptionKey: "AppsTabMsOfficeDescription");

    public string? ApplicationName(string key) => AppCatalog.Definitions.FirstOrDefault(app => app.Key == key)?.Name;

    public ResolvedDocumentLocation? ParseDocumentLocation(string location)
    {
        if (location.StartsWith("onenote:", StringComparison.OrdinalIgnoreCase))
        {
            var note = DocumentLocation.ParseResource(location[8..]);
            return note == null ? null : new("onenote:" + note.Target, note.Resource, true, "onenote:");
        }

        int colon = location.IndexOf(':');
        if (colon <= 0 || !OfficeSchemes.Contains(location[..colon], StringComparer.OrdinalIgnoreCase)) return null;
        string[] parts = location[(colon + 1)..].Split('|');
        if (parts.Length != 3 || (parts[0] != "ofv" && parts[0] != "ofe") || parts[1] != "u"
            || DocumentLocation.ParseResource(parts[2]) is not { IsCloud: true } resource) return null;
        return resource with { Target = location[..colon].ToLowerInvariant() + ":" + parts[0] + "|u|" + resource.Target };
    }

    public string? DocumentKind(RecentItem item) => item.Location.StartsWith("onenote:", StringComparison.Ordinal) ? Text.T("Notebook") : null;
    public bool AllowsRecentWithoutInstalledApplication(string key) => key == "PDF";

    public RecentItem NormalizeRecentDocument(RecentItem item)
    {
        if (!item.AppKeys.Any(AppCatalog.ApplicationKeys.Contains) || DocumentLocation.Extension(item.Location) != ".txt") return item;
        return item with
        {
            App = AppCatalog.ApplicationKeys.Contains(item.App) ? "Notepad" : item.App,
            RelatedApps = string.Join(';', item.AppKeys.Select(key => AppCatalog.ApplicationKeys.Contains(key) ? "Notepad" : key)
                .Distinct(StringComparer.Ordinal))
        };
    }

    public Task<AppPlatformDetection> DetectApplicationsAsync(CancellationToken token) =>
        Task.Run(async () =>
        {
            var warnings = new List<string>();
            var detector = new OfficeDetector();
            var executables = AppCatalog.Definitions.ToDictionary(app => app.Key, app => detector.Detect(app, token));
            var packaged = await DetectPackagesAsync(warnings, token);
            var apps = AppCatalog.Definitions.Select(app => app.ToDetectedApp(executables[app.Key],
                app.PackageNames.Select(name => packaged.GetValueOrDefault(name)).FirstOrDefault(id => id != null))).ToArray();
            return new AppPlatformDetection(apps, warnings);
        }, token);

    private static async Task<IReadOnlyDictionary<string, string>> DetectPackagesAsync(List<string> warnings, CancellationToken token)
    {
        var packaged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var wanted = AppCatalog.Definitions.SelectMany(app => app.PackageNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var package in new PackageManager().FindPackagesForUser(string.Empty))
            {
                token.ThrowIfCancellationRequested();
                if (!wanted.Contains(package.Id.Name) || package.IsFramework || package.IsResourcePackage) continue;
                try
                {
                    if (!package.Status.VerifyIsOK())
                    {
                        LogService.Write("Apps", $"Package is not available package={package.Id.Name}");
                        continue;
                    }
                    var entries = await package.GetAppListEntriesAsync().AsTask(token);
                    for (int index = 0; index < entries.Count; index++)
                    {
                        if (string.IsNullOrWhiteSpace(entries[index].AppUserModelId)) continue;
                        packaged.TryAdd(package.Id.Name, entries[index].AppUserModelId);
                        break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    warnings.Add(Text.T("PackageEntryFailed"));
                    LogService.Write("Apps", $"Package entry unavailable package={package.Id.Name}", ex, level: LogService.LogLevel.Warn);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            warnings.Add(Text.T("PackageDetectionFailed"));
            LogService.Write("Apps", "Package enumeration failed", ex, level: LogService.LogLevel.Warn);
        }
        return packaged;
    }

    public IEnumerable<AppPlatformRecentSource> GetRecentSources(AppSettings settings, IReadOnlyList<DetectedApp> apps, CancellationToken token) =>
        MsOfficeRecent.Sources(settings, apps.Where(app => app.IsInstalled).Select(app => app.Key).ToHashSet(StringComparer.OrdinalIgnoreCase), _edge, apps, token);

    public async Task<AppPlatformManagerResult> OpenManagerAsync(CancellationToken token, IProgress<AppPlatformProgress> progress)
    {
        var result = await _manager.RunAsync(token, new AppPlatformManagerProgress(progress, stage => stage switch
        {
            ApplicationManagerStage.VerifyingInstaller => "OfficeManagerVerifying",
            ApplicationManagerStage.Installing => "OfficeManagerInstalling",
            _ => "OfficeManagerDownloading"
        }));
        if (result.Process is { } process)
        {
            token.ThrowIfCancellationRequested();
            return OfficeWindowActivator.Activate(process) ? new() : new(Text.T("OfficeManagerRunning"));
        }
        return new(result.Message, result.IsError ? AppPlatformMessageKind.Error : AppPlatformMessageKind.Info);
    }

#region Text

    private static readonly Lazy<IReadOnlyDictionary<string, Dictionary<string, string>>> LocalText = new(() => Text.ReadYaml(PlatformTextYaml));
    public IReadOnlyDictionary<string, Dictionary<string, string>> TextResources => LocalText.Value;

    private const string PlatformTextYaml = """
        Zh-CN:
          AppsTabMsOffice: MsOffice
          AppsTabMsOfficeDescription: Microsoft Office 和 Windows 自带文档工具
          AppsEmpty: 未检测到可用应用，安装后将自动更新。
          AppDescription_Notepad: 纯文本编辑工具
          AppDescription_Paint: 绘图与图片编辑工具
          AppDescription_WordPad: 富文本编辑工具
          AppDescription_Word: 文字处理工具
          AppDescription_Excel: 表格与数据分析工具
          AppDescription_PowerPoint: 演示文稿工具
          AppDescription_Outlook: 邮件与日程工具
          AppDescription_OneNote: 笔记整理工具
          AppDescription_Access: 数据库管理工具
          AppDescription_Publisher: 桌面排版工具
          AppDescription_Teams: 团队沟通与协作工具
          AppDescription_OneDrive: 文件同步与云存储工具
          AppDescription_Copilot: AI 办公助手
          AppDescription_Clipchamp: 视频剪辑工具
          AppDescription_Project: 项目规划与进度管理工具
          AppDescription_Visio: 流程图与图表绘制工具
          AppDescription_Skype: 企业即时通信与会议工具
          PackageEntryFailed: 部分商店应用无法识别，可稍后重新检测。
          PackageDetectionFailed: 商店应用检测暂不可用，传统应用检测仍可使用。
          OfficeManagerDownloading: 正在下载 Office 安装器
          OfficeManagerVerifying: 正在校验 Office 安装器
          OfficeManagerInstalling: Office 安装程序运行中
          OfficeManagerBusy: 正在处理 Office 安装与维护…
          OfficeManagerRunning: Office 安装或维护程序已在运行，请在任务栏切换；不会重复下载安装器。
          OfficeManagerFailed: 无法打开 Office 安装与维护入口。请检查网络或稍后重试，详情见日志。
          EdgeFailed: 'Edge {0} 历史暂不可读，稍后会重试。'
          Notebook: OneNote 笔记
          SourceOffice: Office 最近记录
          SourceCache: Office 最近文件缓存
          SourceEdge: Edge PDF 历史
          SourceJumpList: 应用跳转列表
          AppJumpList: '{0} 跳转列表'
          CacheFailed: 部分 Office 缓存无法读取。
          Cache: Office 缓存
          Notebooks: OneNote 已打开笔记本
          OfficeHistoryLabel: Office
        EN:
          AppsTabMsOffice: MsOffice
          AppsTabMsOfficeDescription: Microsoft Office and Windows document tools
          AppsEmpty: No apps found. This list will update automatically after installation.
          AppDescription_Notepad: Plain text editor
          AppDescription_Paint: Drawing and image editing
          AppDescription_WordPad: Rich text editor
          AppDescription_Word: Word processing
          AppDescription_Excel: Spreadsheets and data analysis
          AppDescription_PowerPoint: Presentations
          AppDescription_Outlook: Email and calendar
          AppDescription_OneNote: Note taking and organization
          AppDescription_Access: Database management
          AppDescription_Publisher: Desktop publishing
          AppDescription_Teams: Team communication and collaboration
          AppDescription_OneDrive: File sync and cloud storage
          AppDescription_Copilot: AI productivity assistant
          AppDescription_Clipchamp: Video editing
          AppDescription_Project: Project planning and scheduling
          AppDescription_Visio: Flowcharts and diagrams
          AppDescription_Skype: Business messaging and meetings
          PackageEntryFailed: Some Microsoft Store apps could not be detected. Try again shortly.
          PackageDetectionFailed: Microsoft Store app detection is temporarily unavailable. Desktop app detection is still available.
          OfficeManagerDownloading: Downloading the Office installer
          OfficeManagerVerifying: Verifying the Office installer
          OfficeManagerInstalling: Office setup is running
          OfficeManagerBusy: Office setup or repair is in progress…
          OfficeManagerRunning: Office setup or repair is already running. Switch to it from the taskbar.
          OfficeManagerFailed: Could not open Office setup or repair. Check your connection or try again later. See the log for details.
          EdgeFailed: 'Could not read Edge history for {0}. We will try again shortly.'
          Notebook: OneNote notebook
          SourceOffice: Office recent items
          SourceCache: Office recent file cache
          SourceEdge: Edge PDF history
          SourceJumpList: App jump list
          AppJumpList: '{0} jump list'
          CacheFailed: Could not read some Office caches.
          Cache: Office cache
          Notebooks: Open OneNote notebooks
          OfficeHistoryLabel: Office
        """;

#endregion

}

#endregion

#region Application detection

internal sealed record OfficeAppDefinition(string Key, string Name, string[] ExeNames, string[] ExtraPaths,
    string[] PackageNames, bool HasRecentDocuments = false, bool PreferPackagedVersion = false)
{
    public DetectedApp ToDetectedApp(string? executable, string? packageId)
    {
        var targets = new List<AppTarget>(2);
        if (!string.IsNullOrWhiteSpace(executable)) targets.Add(new(AppTargetKind.Executable, executable));
        if (!string.IsNullOrWhiteSpace(packageId)) targets.Insert(PreferPackagedVersion ? 0 : targets.Count, new(AppTargetKind.Package, packageId));
        string description = Text.TryGet("AppDescription_" + Key, out var localized) ? localized : Name;
        return new(Key, Name, description, targets);
    }
}

internal static class AppCatalog
{
    public static readonly string[] OfficeVersions = ["16.0", "15.0", "14.0"];
    private static string Local(params string[] parts) => Path.Combine([DesktopFolders.GetPath(Environment.SpecialFolder.LocalApplicationData), .. parts]);
    private static string SystemFile(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), name);
    private static string WordPadPath(Environment.SpecialFolder folder) => Path.Combine(Environment.GetFolderPath(folder), "Windows NT", "Accessories", "wordpad.exe");
    public static readonly OfficeAppDefinition[] Definitions =
    [
        new("Notepad", "Notepad", ["NOTEPAD.EXE"], [SystemFile("notepad.exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe")], ["Microsoft.WindowsNotepad"], PreferPackagedVersion: true),
        new("Paint", "Paint", ["MSPAINT.EXE"], [SystemFile("mspaint.exe")], ["Microsoft.Paint"], PreferPackagedVersion: true),
        new("WordPad", "WordPad", ["WORDPAD.EXE"], [WordPadPath(Environment.SpecialFolder.ProgramFiles), WordPadPath(Environment.SpecialFolder.ProgramFilesX86)], []),
        new("Word", "Word", ["WINWORD.EXE"], [], [], true),
        new("Excel", "Excel", ["EXCEL.EXE"], [], [], true),
        new("PowerPoint", "PowerPoint", ["POWERPNT.EXE"], [], [], true),
        new("Outlook", "Outlook", ["OUTLOOK.EXE"], [], ["Microsoft.OutlookForWindows"], true),
        new("OneNote", "OneNote", ["ONENOTE.EXE"], [], ["Microsoft.Office.OneNote"], true),
        new("Access", "Access", ["MSACCESS.EXE"], [], [], true),
        new("Publisher", "Publisher", ["MSPUB.EXE"], [], [], true),
        new("Teams", "Teams", ["TEAMS.EXE", "MS-TEAMS.EXE"], [Local("Microsoft", "Teams", "current", "Teams.exe")], ["MSTeams", "MicrosoftTeams"]),
        new("OneDrive", "OneDrive", ["ONEDRIVE.EXE"],
            [Local("Microsoft", "OneDrive", "OneDrive.exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
             Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")], []),
        new("Copilot", "Microsoft 365 Copilot", ["M365COPILOT.EXE", "COPILOTOFFICE.EXE"], [], ["Microsoft.MicrosoftOfficeHub"]),
        new("Clipchamp", "Clipchamp", ["CLIPCHAMP.EXE"], [], ["Clipchamp.Clipchamp"]),
        new("Project", "Project", ["WINPROJ.EXE"], [], [], true),
        new("Visio", "Visio", ["VISIO.EXE"], [], [], true),
        new("Skype", "Skype for Business", ["LYNC.EXE"], [], [])
    ];
    internal static readonly IReadOnlySet<string> ApplicationKeys = Definitions.Select(app => app.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static string? FromExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".txt" => "Notepad",
        ".doc" or ".docx" or ".docm" or ".dot" or ".dotx" or ".dotm" or ".rtf" or ".odt" or ".docb" => "Word",
        ".xls" or ".xlsx" or ".xlsm" or ".xlsb" or ".xlt" or ".xltx" or ".xltm" or ".csv" or ".tsv" or ".ods" => "Excel",
        ".ppt" or ".pptx" or ".pptm" or ".pps" or ".ppsx" or ".ppsm" or ".pot" or ".potx" or ".potm" or ".odp" => "PowerPoint",
        ".vsd" or ".vsdx" or ".vsdm" or ".vdx" or ".vss" or ".vssx" or ".vssm" or ".vst" or ".vstx" or ".vstm" => "Visio",
        ".pub" => "Publisher",
        ".mpp" or ".mpt" => "Project",
        ".one" or ".onetoc2" or ".onepkg" => "OneNote",
        ".accdb" or ".mdb" or ".accde" or ".accdr" or ".accdt" or ".mde" or ".adp" or ".ade" => "Access",
        ".msg" or ".eml" or ".oft" or ".ics" or ".vcf" => "Outlook",
        ".clipchamp" => "Clipchamp",
        ".pdf" => "PDF",
        _ => null
    };

    public static bool IsDocument(string target, string? owner = null)
    {
        if (!DocumentLocation.TryParse(target, out _, out _)) return false;
        if (target.StartsWith("onenote:", StringComparison.OrdinalIgnoreCase)) return true;
        string extension = DocumentLocation.Extension(target);
        if (FromExtension(extension) != null) return true;
        return owner switch
        {
            "Paint" => extension is ".png" or ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".bmp" or ".dib" or ".gif" or ".tif" or ".tiff",
            "Clipchamp" => extension is ".mp4" or ".mov" or ".webm" or ".mkv" or ".gif" or ".mp3" or ".wav" or ".m4a",
            _ => false
        };
    }
}

internal sealed class OfficeDetector
{
    private readonly List<string> _roots = [];
    private bool _rootsLoaded;

    public string? Detect(OfficeAppDefinition app, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        foreach (string extra in app.ExtraPaths) if (AppAvailability.ExecutableExists(extra)) return extra;
        foreach (string executable in app.ExeNames)
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            token.ThrowIfCancellationRequested();
            string? candidate = ReadRegistry(hive, view, $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{executable}", "");
            if (AppAvailability.ExecutableExists(candidate)) return candidate;
        }
        LoadRoots();
        foreach (string root in _roots)
        foreach (string executable in app.ExeNames)
        {
            token.ThrowIfCancellationRequested();
            string candidate = Path.Combine(root, executable);
            if (AppAvailability.ExecutableExists(candidate)) return candidate;
        }
        return null;
    }

    private void LoadRoots()
    {
        if (_rootsLoaded) return;
        _rootsLoaded = true;
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            string? installation = ReadRegistry(RegistryHive.LocalMachine, view, @"SOFTWARE\Microsoft\Office\ClickToRun\Configuration", "InstallationPath");
            if (installation != null)
            {
                _roots.Add(Path.Combine(installation, "root", "Office16"));
                _roots.Add(Path.Combine(installation, "Office16"));
            }
            foreach (string version in AppCatalog.OfficeVersions)
            {
                string? root = ReadRegistry(RegistryHive.LocalMachine, view, $@"SOFTWARE\Microsoft\Office\{version}\Common\InstallRoot", "Path");
                if (root != null) _roots.Add(root);
            }
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        foreach (string version in new[] { "Office16", "Office15", "Office14" })
        {
            string programs = Environment.GetFolderPath(folder);
            _roots.Add(Path.Combine(programs, "Microsoft Office", "root", version));
            _roots.Add(Path.Combine(programs, "Microsoft Office", version));
        }
    }

    private static string? ReadRegistry(RegistryHive hive, RegistryView view, string path, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(path);
            return key?.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value) ? value.Trim(' ', '"') : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            LogService.Write("Apps", $"App registration unavailable hive={hive} view={view}", ex, level: LogService.LogLevel.Warn);
            return null;
        }
    }
}

#endregion

#region Recent documents

internal static class MsOfficeRecent
{
    internal static IEnumerable<AppPlatformRecentSource> Sources(AppSettings settings, IReadOnlySet<string> installedApps,
        EdgeHistoryReader edge, IReadOnlyList<DetectedApp> detectedApps, CancellationToken token)
    {
        foreach (var app in AppCatalog.Definitions.Where(app => app.HasRecentDocuments && (!settings.UseInstalledAppsOnly || installedApps.Contains(app.Key))))
        foreach (string version in AppCatalog.OfficeVersions)
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            yield return new($"office:{app.Key}:{version}:{view}", Text.T("SourceOffice"), (output, _, cancellation) =>
            {
                ReadRegistryItems(output, app.Key, version, view, cancellation);
                return true;
            });
        foreach (var folder in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
        {
            string folderPath = DesktopFolders.GetPath(folder);
            if (folderPath.Length == 0) continue;
            string directory = Path.Combine(folderPath, "Microsoft", "Office", "Recent");
            yield return new("cache:" + directory, Text.T("SourceCache"),
                (output, warnings, cancellation) => AddCacheItems(output, settings, installedApps, warnings, cancellation, directory));
        }
        yield return new("windows", Text.T("SourceWindows"), (output, _, cancellation) =>
        {
            output.AddRange(WindowsRecentReader.Read(settings, installedApps, cancellation));
            return true;
        });
        var jumpListApps = detectedApps.Where(app => !settings.UseInstalledAppsOnly || installedApps.Contains(app.Key)).ToArray();
        if (jumpListApps.Length > 0)
        {
            var shortcutIds = JumpListReader.FindAppIds(token);
            foreach (var app in jumpListApps)
            {
                var packageIds = app.Targets.Where(target => target.Kind == AppTargetKind.Package).Select(target => target.Value);
                foreach (string id in (shortcutIds.GetValueOrDefault(app.Key) ?? []).Concat(packageIds).Distinct(StringComparer.Ordinal))
                    yield return new($"jump:{app.Key}:{id}", Text.F("AppJumpList", app.Name), (output, _, cancellation) =>
                    {
                        output.AddRange(JumpListReader.ReadItems(app, id, settings, cancellation));
                        return true;
                    });
            }
        }
        yield return new("edge", Text.T("SourceEdge"), (output, warnings, cancellation) =>
        {
            output.AddRange(edge.Read(settings, warnings, cancellation));
            return !edge.LastReadFailed;
        }, PreserveOnFailure: false);
    }

    private static void ReadRegistryItems(List<RecentItem> items, string app, string version, RegistryView view, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
        using var root = baseKey.OpenSubKey($@"SOFTWARE\Microsoft\Office\{version}\{(app == "Project" ? "MS Project" : app)}");
        using var legacy = root?.OpenSubKey("File MRU");
        AddMruKey(legacy, app, items, token);
        using var accounts = root?.OpenSubKey("User MRU");
        foreach (var account in accounts?.GetSubKeyNames() ?? [])
        {
            token.ThrowIfCancellationRequested();
            using var mru = accounts!.OpenSubKey(account + @"\File MRU");
            AddMruKey(mru, app, items, token);
        }
        AddApplicationKeys(root, app, items, token);
    }

    private static void AddMruKey(RegistryKey? key, string app, List<RecentItem> items, CancellationToken token)
    {
        if (key == null) return;
        foreach (var name in key.GetValueNames())
        {
            token.ThrowIfCancellationRequested();
            string index = name.StartsWith("Item ", StringComparison.OrdinalIgnoreCase) ? name[5..] : name;
            if (!int.TryParse(index, out _) || key.GetValue(name) is not string raw) continue;
            string location = ExtractMruLocation(raw);
            if (location.StartsWith('Z') && DocumentLocation.TryParse(location[1..], out _, out _)) location = location[1..];
            if (!Recent.TryCreate(location, app, Text.T("OfficeHistoryLabel"), ParseMruTimestamp(raw), out var item)) continue;
            items.Add(item!);
        }
    }

    internal static string ExtractMruLocation(string raw)
    {
        int delimiter = raw.IndexOf('*');
        return ((raw.StartsWith('[') || ParseMruTimestamp(raw).HasValue) && delimiter >= 0 ? raw[(delimiter + 1)..] : raw).Trim();
    }

    internal static DateTimeOffset? ParseMruTimestamp(string raw)
    {
        var match = Regex.Match(raw, @"\[T([0-9A-Fa-f]{16})\]|^T([0-9A-Fa-f]{16})(?:\*|$)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        string hex = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) || value <= 0) return null;
        try { return DateTimeOffset.FromFileTime(value); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static void AddApplicationKeys(RegistryKey? root, string app, List<RecentItem> items, CancellationToken token)
    {
        if (root == null) return;
        string[] paths = app switch
        {
            "Access" => ["Settings"],
            "Project" => ["Recent File List", @"Settings\Recent File List"],
            "Visio" => ["Application"],
            "OneNote" => ["OpenNotebooks"],
            _ => []
        };
        foreach (string path in paths)
        {
            using var key = root.OpenSubKey(path);
            if (key == null) continue;
            foreach (string name in key.GetValueNames())
            {
                token.ThrowIfCancellationRequested();
                bool match = app == "OneNote" || System.Text.RegularExpressions.Regex.IsMatch(name, app == "Access" ? @"^MRU\d+$" : app == "Visio" ? @"^LastFile\d+$" : @"^File\s*\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                if (!match || key.GetValue(name) is not string raw) continue;
                AddApplicationRecord(raw, app, items);
            }
        }
    }

    internal static void AddApplicationRecord(string raw, string app, List<RecentItem> items)
    {
        string target = ExtractMruLocation(raw);
        bool notebook = app == "OneNote";
        if (notebook && !target.StartsWith("onenote:", StringComparison.OrdinalIgnoreCase)) target = "onenote:" + target;
        if (!AppCatalog.IsDocument(target, app)) return;
        if (Recent.TryCreate(target, app, notebook ? Text.T("Notebooks") : Text.F("AppRecent", app), ParseMruTimestamp(raw), out var item)) items.Add(item!);
    }

    private static bool AddCacheItems(List<RecentItem> items, AppSettings settings, IReadOnlySet<string> installedApps,
        List<string> warnings, CancellationToken token, string directory)
    {
        var candidates = new List<(string Path, DateTimeOffset Timestamp)>();
        int attempted = 0, successful = 0;
        foreach (string root in new[] { directory })
        {
            if (!SourcePath.Exists(root, true)) continue;
            attempted++;
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string path in Directory.EnumerateFiles(root, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) continue;
                    var time = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
                    if (time >= DateTimeOffset.UtcNow.AddDays(-settings.CacheMaxAgeDays)) candidates.Add((path, time));
                }
                successful++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                warnings.Add(Text.T("CacheFailed"));
                LogService.Write("Recent", "Cache enumeration failed", ex, level: LogService.LogLevel.Warn);
            }
        }
        foreach (var candidate in candidates.OrderByDescending(candidate => candidate.Timestamp).Take(settings.MaxCacheItems))
        {
            token.ThrowIfCancellationRequested();
            string? target = ShortcutReader.Read(candidate.Path);
            if (target == null || !DocumentLocation.TryParse(target, out _, out _)) continue;
            string? app = AppCatalog.FromExtension(DocumentLocation.Extension(target));
            if (app == null || (settings.UseInstalledAppsOnly && app != "PDF" && !installedApps.Contains(app))) continue;
            if (Recent.TryCreate(target, app, Text.T("Cache"), candidate.Timestamp, out var item)) items.Add(item!);
        }
        return attempted == 0 || successful > 0;
    }
}

internal static class WindowsRecentReader
{
    public static IReadOnlyList<RecentItem> Read(AppSettings settings, IReadOnlySet<string> installed, CancellationToken token,
        string? recentDirectory = null, IReadOnlyList<string>? oneDriveRoots = null)
    {
        var roots = oneDriveRoots ?? (installed.Contains("OneDrive") ? OneDriveRoots() : []);
        var result = new List<RecentItem>();
        foreach (var (target, recordedAt) in WindowsRecentLinks.Read(settings, token, recentDirectory))
        {
            if (!AppCatalog.IsDocument(target)) continue;
            string app = target.StartsWith("onenote:", StringComparison.OrdinalIgnoreCase) ? "OneNote" : AppCatalog.FromExtension(DocumentLocation.Extension(target))!;
            bool inOneDrive = roots.Any(root => IsWithin(target, root));
            bool appInstalled = app == "PDF" || installed.Contains(app);
            if (settings.UseInstalledAppsOnly && app == "Notepad" && !appInstalled) continue;
            if (settings.UseInstalledAppsOnly && !appInstalled && !inOneDrive) continue;
            if (Recent.TryCreate(target, app, Text.T("SourceWindows"), recordedAt, out var item))
                result.Add(Recent.NormalizeApplication(item! with
                {
                    App = settings.UseInstalledAppsOnly && !appInstalled && inOneDrive ? "OneDrive" : app,
                    TimeKind = DocumentTimeKind.Recorded,
                    RelatedApps = inOneDrive ? settings.UseInstalledAppsOnly && !appInstalled ? "OneDrive"
                        : string.Join(';', new[] { app, "OneDrive" }.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) : app
                }));
        }
        return result;
    }

    internal static bool IsWithin(string location, string root)
    {
        if (!DocumentLocation.TryParse(location, out var path, out var cloud) || cloud) return false;
        return Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> OneDriveRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            if (Environment.GetEnvironmentVariable(variable) is string path && Path.IsPathFullyQualified(path)) roots.Add(path);
        try
        {
            using var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            foreach (string name in accounts?.GetSubKeyNames() ?? [])
            {
                using var account = accounts!.OpenSubKey(name);
                if (account?.GetValue("UserFolder") is string folder && Path.IsPathFullyQualified(folder)) roots.Add(folder);
            }
        }
        catch (Exception ex) { LogService.Write("Recent", "OneDrive account locations unavailable", ex, level: LogService.LogLevel.Warn); }
        return roots.ToArray();
    }
}

internal static class JumpListReader
{
    public static IReadOnlyDictionary<string, string[]> FindAppIds(CancellationToken token)
    {
        var ids = AppCatalog.Definitions.ToDictionary(app => app.Key, _ => new HashSet<string>(StringComparer.Ordinal));
        foreach (var folder in new[] { Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu })
        {
            string root = DesktopFolders.GetPath(folder);
            if (!Directory.Exists(root)) continue;
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string link in Directory.EnumerateFiles(root, "*.lnk", options))
                {
                    token.ThrowIfCancellationRequested();
                    string? target = ShortcutReader.Read(link);
                    string? executable = target == null ? null : Path.GetFileName(target);
                    var app = AppCatalog.Definitions.FirstOrDefault(app => app.ExeNames.Contains(executable, StringComparer.OrdinalIgnoreCase));
                    if (app == null) continue;
                    try { if (ShellProperties.AppId(link) is { Length: > 0 } id) ids[app.Key].Add(id); }
                    catch (Exception ex) { LogService.Write("Recent", "Shortcut application ID unavailable", ex, level: LogService.LogLevel.Debug); }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { LogService.Write("Recent", "Start menu application ID discovery failed", ex, level: LogService.LogLevel.Warn); }
        }
        return ids.ToDictionary(pair => pair.Key, pair => pair.Value.Order(StringComparer.Ordinal).ToArray());
    }

    internal static IReadOnlyList<RecentItem> ReadItems(DetectedApp app, string id, AppSettings settings, CancellationToken token)
    {
        var items = new List<RecentItem>();
        foreach (string target in ReadTargets(id, settings.MaxCacheItems, token))
        {
            if (!AppCatalog.IsDocument(target, app.Key)) continue;
            string source = DocumentLocation.Extension(target) == ".txt" ? Text.T("SourceJumpList") : Text.F("AppJumpList", app.Name);
            if (Recent.TryCreate(target, app.Key, source, null, out var item)) items.Add(item!);
        }
        return items;
    }

    internal static IReadOnlyList<string> ReadTargets(string appId, int maximum, CancellationToken token)
    {
        object? instance = null;
        IObjectArray? array = null;
        var result = new List<string>();
        try
        {
            instance = new ApplicationDocumentLists();
            var lists = (IApplicationDocumentLists)instance;
            lists.SetAppID(appId);
            Guid arrayId = typeof(IObjectArray).GUID;
            lists.GetList(0, (uint)Math.Clamp(maximum, 1, 2000), ref arrayId, out array);
            array.GetCount(out uint count);
            for (uint index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    Guid unknown = new("00000000-0000-0000-c000-000000000046");
                    array.GetAt(index, ref unknown, out item);
                    if (item is IShellItem shell)
                    {
                        IntPtr text = IntPtr.Zero;
                        try
                        {
                            int hr = shell.GetDisplayName(0x80028000, out text);
                            if (hr >= 0 && Marshal.PtrToStringUni(text) is string path && DocumentLocation.TryParse(path, out _, out _)) result.Add(path);
                        }
                        finally { if (text != IntPtr.Zero) Marshal.FreeCoTaskMem(text); }
                    }
                    else if (item is IShellLinkW link)
                    {
                        var buffer = new StringBuilder(32768);
                        link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 4);
                        string path = buffer.ToString();
                        if (AppCatalog.IsDocument(path, "Clipchamp")) result.Add(path);
                        else
                        {
                            buffer.Clear();
                            link.GetArguments(buffer, buffer.Capacity);
                            result.AddRange(DocumentArguments(buffer.ToString()));
                        }
                    }
                }
                catch (COMException ex) { LogService.Write("Recent", "Jump list destination skipped", ex, level: LogService.LogLevel.Debug); }
                finally { if (item != null && Marshal.IsComObject(item)) Marshal.FinalReleaseComObject(item); }
            }
            return result;
        }
        finally
        {
            if (array != null) Marshal.FinalReleaseComObject(array);
            if (instance != null) Marshal.FinalReleaseComObject(instance);
        }
    }

    internal static IReadOnlyList<string> DocumentArguments(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return [];
        IntPtr argv = CommandLineToArgvW("document-handler.exe " + arguments, out int count);
        if (argv == IntPtr.Zero) return [];
        try
        {
            var result = new List<string>();
            for (int index = 1; index < count; index++)
            {
                string? value = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * IntPtr.Size));
                if (value != null && DocumentLocation.TryParse(value, out _, out _)) result.Add(value);
            }
            return result;
        }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CommandLineToArgvW(string text, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [ComImport, Guid("86bec222-30f2-47e0-9f25-60d11cd75c28")] private class ApplicationDocumentLists { }
    [ComImport, Guid("3c594f9f-9f30-47a1-979a-c9e83d3d0a06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationDocumentLists
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string id);
        void GetList(uint type, uint maximum, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IObjectArray array);
    }
    [ComImport, Guid("92ca9dcd-5622-4bba-a805-5e9f541bd8c9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object item);
    }
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr value);
        void GetParent(out IntPtr parent);
        [PreserveSig] int GetDisplayName(uint type, out IntPtr name);
    }
    [ComImport, Guid("000214f9-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, IntPtr findData, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int count);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int count);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int count);
    }
}

internal sealed class EdgeHistoryReader
{
    public static string DefaultUserDataPath => Path.Combine(DesktopFolders.GetPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "User Data");
    private readonly string _userDataPath;
    private readonly Dictionary<string, CachedHistory> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BusyRetry> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<long> _milliseconds;
    private sealed record CachedHistory(string Fingerprint, int Days, int Limit, DateTime Date, IReadOnlyList<RecentItem> Items);
    private sealed record BusyRetry(int Attempts, long RetryAt);
    public EdgeHistoryReader(string? userDataPath = null, Func<long>? milliseconds = null)
    {
        _userDataPath = userDataPath ?? DefaultUserDataPath;
        _milliseconds = milliseconds ?? (() => Environment.TickCount64);
    }
    public void Clear() { _cache.Clear(); _busy.Clear(); }
    public bool LastReadFailed { get; private set; }
    public static bool IsProfileName(string? name) => name == "Default" || (name != null && Regex.IsMatch(name, @"^Profile \d+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));

    public string[] GetProfiles() => !SourcePath.Exists(_userDataPath, true) ? [] : Directory.EnumerateDirectories(_userDataPath)
        .Select(Path.GetFileName).Where(IsProfileName).Cast<string>().OrderBy(name => name, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<RecentItem> Read(AppSettings settings, List<string> warnings, CancellationToken token, string[]? selectedProfiles = null)
    {
        using var operation = LogService.StartOperation("Edge", "ReadPdfHistory");
        var profiles = selectedProfiles == null ? GetProfiles() : selectedProfiles.Where(IsProfileName).ToArray();
        var output = new List<RecentItem>();
        LastReadFailed = false;
        int attempted = 0, failed = 0;
        var active = profiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string old in _cache.Keys.Where(key => !active.Contains(key)).ToArray()) _cache.Remove(old);
        foreach (string old in _busy.Keys.Where(key => !active.Contains(key)).ToArray()) _busy.Remove(old);
        foreach (string profile in profiles)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(_userDataPath, profile, "History");
            attempted++;
            void KeepPrevious()
            {
                if (_cache.TryGetValue(profile, out var previous))
                    output.AddRange(previous.Items.Where(item => item.Timestamp >= DateTimeOffset.UtcNow.AddDays(-settings.CacheMaxAgeDays)));
            }
            try
            {
                if (!SourcePath.Exists(path, false)) { _cache.Remove(profile); _busy.Remove(profile); continue; }
                if (_busy.TryGetValue(profile, out var retry) && _milliseconds() < retry.RetryAt)
                { failed++; KeepPrevious(); continue; }
                string fingerprint = Fingerprint(path) + ":" + Fingerprint(path + "-wal");
                if (_cache.TryGetValue(profile, out var cached) && cached.Fingerprint == fingerprint && cached.Days == settings.CacheMaxAgeDays
                    && cached.Limit == settings.MaxCacheItems && cached.Date == DateTime.UtcNow.Date)
                { _busy.Remove(profile); output.AddRange(cached.Items.Where(item => item.Timestamp >= DateTimeOffset.UtcNow.AddDays(-settings.CacheMaxAgeDays))); continue; }
                var read = ReadDatabase(path, settings.CacheMaxAgeDays, settings.MaxCacheItems, token);
                if (_cache.Count >= 32 && !_cache.ContainsKey(profile)) _cache.Remove(_cache.Keys.First());
                _cache[profile] = new(fingerprint, settings.CacheMaxAgeDays, settings.MaxCacheItems, DateTime.UtcNow.Date, read);
                _busy.Remove(profile);
                output.AddRange(read);
            }
            catch (OperationCanceledException) { throw; }
            catch (HistoryDatabaseException ex) when (ex.Code is SqliteBusy or SqliteLocked)
            {
                token.ThrowIfCancellationRequested();
                failed++;
                int attempts = Math.Min((_busy.GetValueOrDefault(profile)?.Attempts ?? 0) + 1, 6);
                int delaySeconds = Math.Min(15 * (1 << (attempts - 1)), 300);
                _busy[profile] = new(attempts, _milliseconds() + delaySeconds * 1000L);
                LogService.Write("Edge", $"History busy; background retry scheduled profile={profile} code={ex.Code} retrySeconds={delaySeconds}");
                KeepPrevious();
            }
            catch (Exception ex)
            {
                failed++;
                warnings.Add(Text.F("EdgeFailed", profile));
                LogService.Write("Edge", $"History read failed profile={profile}", ex, level: LogService.LogLevel.Warn);
                KeepPrevious();
            }
        }
        LastReadFailed = attempted > 0 && failed == attempted;
        return output.Where(item => item.IsCloud || DocumentLocation.Availability(item.Location) != FileAvailability.Missing).ToArray();
    }

    internal static IReadOnlyList<RecentItem> ReadDatabase(string path, int ageDays, int maximum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int opened = sqlite3_open_v2(path, out var database, SqliteOpenReadOnly, IntPtr.Zero);
        using (database)
        {
            Check(database, opened, token);
            Check(database, sqlite3_busy_timeout(database, 1000), token);
            SqliteProgress? progress = token.CanBeCanceled ? _ => token.IsCancellationRequested ? 1 : 0 : null;
            if (progress != null) sqlite3_progress_handler(database, 1000, progress, IntPtr.Zero);
            try { return ReadRows(database, ageDays, maximum, token); }
            finally
            {
                if (progress != null) sqlite3_progress_handler(database, 0, null, IntPtr.Zero);
                GC.KeepAlive(progress);
            }
        }
    }

    private static IReadOnlyList<RecentItem> ReadRows(DatabaseHandle database, int ageDays, int maximum, CancellationToken token)
    {
        using (var table = Prepare(database, "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'urls' LIMIT 1", token))
            if (!ReadNext(database, table, token)) return [];

        using var rows = Prepare(database, """
            SELECT url, title, last_visit_time FROM urls
            WHERE last_visit_time >= ?1
              AND (url LIKE '%.pdf' OR url LIKE '%.pdf?%' OR url LIKE '%.pdf#%')
            ORDER BY last_visit_time DESC LIMIT ?2
            """, token);
        long cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(ageDays, 1, 365)).ToFileTime() / 10;
        Check(database, sqlite3_bind_int64(rows, 1, cutoff), token);
        Check(database, sqlite3_bind_int64(rows, 2, Math.Clamp(maximum, 1, 800)), token);
        var result = new List<RecentItem>();
        string source = Text.T("SourceEdge");
        while (ReadNext(database, rows, token))
        {
            string? url = ReadText(rows, 0);
            if (url == null || !DocumentLocation.TryParse(url, out _, out _) || DocumentLocation.Extension(url) != ".pdf") continue;
            long micros = sqlite3_column_int64(rows, 2);
            if (micros <= 0 || micros > DateTimeOffset.MaxValue.ToFileTime() / 10) continue;
            if (!Recent.TryCreate(url, "PDF", source, DateTimeOffset.FromFileTime(micros * 10), out var item)) continue;
            string? title = ReadText(rows, 1);
            result.Add(string.IsNullOrWhiteSpace(title) ? item! : item! with { Title = title });
        }
        return result;
    }

    private static string Fingerprint(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : "missing";
    }

#region Native SQLite

    private const string SystemSqlite = "winsqlite3.dll";
    private const int SqliteOpenReadOnly = 1, SqliteOk = 0, SqliteBusy = 5, SqliteLocked = 6, SqliteRow = 100, SqliteDone = 101;

    private sealed class HistoryDatabaseException(int code, string? detail) : IOException($"SQLite error {code}: {detail}")
    {
        public int Code => code & 0xff;
    }

    private sealed class DatabaseHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DatabaseHandle() : base(true) { }
        protected override bool ReleaseHandle() => sqlite3_close_v2(handle) == SqliteOk;
    }

    private sealed class StatementHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public StatementHandle() : base(true) { }
        protected override bool ReleaseHandle()
        {
            sqlite3_finalize(handle);
            return true;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SqliteProgress(IntPtr state);

    private static StatementHandle Prepare(DatabaseHandle database, string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int code = sqlite3_prepare_v2(database, query, -1, out var statement, IntPtr.Zero);
        try
        {
            Check(database, code, token);
            return statement;
        }
        catch
        {
            statement.Dispose();
            throw;
        }
    }

    private static bool ReadNext(DatabaseHandle database, StatementHandle statement, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int code = sqlite3_step(statement);
        token.ThrowIfCancellationRequested();
        if (code == SqliteRow) return true;
        if (code == SqliteDone) return false;
        throw DatabaseError(database, code);
    }

    private static string? ReadText(StatementHandle statement, int column)
    {
        IntPtr value = sqlite3_column_text(statement, column);
        return value == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(value, sqlite3_column_bytes(statement, column));
    }

    private static void Check(DatabaseHandle database, int code, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (code != SqliteOk) throw DatabaseError(database, code);
    }

    private static HistoryDatabaseException DatabaseError(DatabaseHandle database, int code) =>
        new(code, database.IsInvalid ? null : Marshal.PtrToStringUTF8(sqlite3_errmsg(database)));

    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DatabaseHandle database, int flags, IntPtr vfs);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_close_v2(IntPtr database);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_busy_timeout(DatabaseHandle database, int milliseconds);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void sqlite3_progress_handler(DatabaseHandle database, int interval, SqliteProgress? callback, IntPtr state);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_errmsg(DatabaseHandle database);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_prepare_v2(DatabaseHandle database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out StatementHandle statement, IntPtr tail);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_bind_int64(StatementHandle statement, int index, long value);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_step(StatementHandle statement);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern long sqlite3_column_int64(StatementHandle statement, int index);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_column_text(StatementHandle statement, int index);
    [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_column_bytes(StatementHandle statement, int index);

#endregion
}

#endregion

#region Installation and maintenance

internal sealed record OfficeManagerResult(OfficeSetupProcess? Process = null, string? Message = null, bool IsError = false);

internal sealed class OfficeManagerService
{
    internal static Uri InstallerUri => CreateInstallerUri(CultureInfo.CurrentUICulture);

    internal static Uri CreateInstallerUri(CultureInfo culture)
    {
        string language = (culture.IsNeutralCulture ? CultureInfo.CreateSpecificCulture(culture.Name) : culture).Name;
        string query = "productReleaseID=O365ProPlusRetail&platform=x64";
        if (language.Length != 0) query += "&language=" + Uri.EscapeDataString(language);
        return new("https://c2rsetup.officeapps.live.com/c2r/download.aspx?" + query);
    }
    private const long MaximumBytes = 64L * 1024 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http;
    private readonly Func<OfficeSetupProcess?> _findProcess;
    private readonly Func<string, bool> _verify;
    private readonly Action<ProcessStartInfo> _start;
    private readonly Func<ProcessStartInfo, CancellationToken, Task> _runInstaller;
    private readonly Func<ProcessStartInfo?> _maintenance;
    private readonly string _directory;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(3) };

    public OfficeManagerService(HttpClient? http = null, Func<OfficeSetupProcess?>? findProcess = null,
        Func<string, bool>? verify = null, Action<ProcessStartInfo>? start = null,
        Func<ProcessStartInfo?>? maintenance = null, string? directory = null,
        Func<ProcessStartInfo, CancellationToken, Task>? runInstaller = null)
    {
        _http = http ?? Client;
        _findProcess = findProcess ?? OfficeSetupProcesses.Find;
        _verify = verify ?? MicrosoftExecutableTrust.IsOfficeExecutable;
        _start = start ?? LaunchService.Start;
        _runInstaller = runInstaller ?? (start == null ? RunInteractiveInstallerAsync : (info, token) => Task.Run(() => start(info), token));
        _maintenance = maintenance ?? OfficeMaintenance.FindCommand;
        _directory = directory ?? Path.Combine(ConfigService.TemporaryPath, "office-setup");
    }

    public Task<OfficeSetupProcess?> FindRunningAsync(CancellationToken token) => Task.Run(_findProcess, token);

    public async Task<OfficeManagerResult> RunAsync(CancellationToken token, IProgress<ApplicationManagerProgress>? progress = null)
    {
        if (!await _gate.WaitAsync(0, token)) return await FindRunningAsync(token) is { } current
            ? new(current) : new(Message: Text.T("OfficeManagerBusy"));
        try
        {
            using var operation = LogService.StartOperation("OfficeManager", "OpenOfficeManager");
            if (await FindRunningAsync(token) is { } existing) return new(existing);
            Directory.CreateDirectory(_directory);
            FileStream lease;
            try { lease = new(Path.Combine(_directory, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return new(Message: Text.T("OfficeManagerBusy")); }
            using (lease)
            {
                return await RunLockedAsync(token, progress);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            LogService.Write("OfficeManager", "User cancelled the Office setup or maintenance elevation prompt");
            return new();
        }
        catch (Exception ex)
        {
            LogService.Write("OfficeManager", "Office management operation failed", ex, level: LogService.LogLevel.Error);
            return new(Message: Text.T("OfficeManagerFailed"), IsError: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<OfficeManagerResult> RunLockedAsync(CancellationToken token, IProgress<ApplicationManagerProgress>? progress)
    {
        if (await FindRunningAsync(token) is { } raced) return new(raced);
        if (await Task.Run(_maintenance, token) is { } maintenance)
        {
            if (await FindRunningAsync(token) is { } runningMaintenance) return new(runningMaintenance);
            if (Distribution.IsStoreBuild)
            {
                await Task.Run(() => _start(new("ms-settings:appsfeatures") { UseShellExecute = true }), token);
                LogService.Write("OfficeManager", "Windows installed apps settings opened for Office maintenance");
            }
            else
            {
                await Task.Run(() => _start(maintenance), token);
                LogService.Write("OfficeManager", "Official maintenance interface requested");
            }
            return new();
        }
        if (Distribution.IsStoreBuild)
        {
            await Task.Run(() => _start(new("https://support.microsoft.com/en-us/office/lifecycle/officeinstall/download-install-or-reinstall-microsoft-365-or-office-2024-on-a-pc-or-mac")
            { UseShellExecute = true }), token);
            LogService.Write("OfficeManager", "Official Office installation guide opened");
            return new();
        }
        string partial = Path.Combine(_directory, "OfficeSetup.exe.part");
        string executable = Path.Combine(_directory, "OfficeSetup.exe");
        try
        {
            progress?.Report(new(ApplicationManagerStage.DownloadingInstaller));
            File.Delete(partial);
            using (var download = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                download.CancelAfter(TimeSpan.FromMinutes(3));
                await DownloadAsync(partial, progress, download.Token);
            }
            progress?.Report(new(ApplicationManagerStage.VerifyingInstaller));
            if (!await Task.Run(() => _verify(partial), token)) throw new InvalidDataException("Installer is not a trusted Microsoft Office executable");
            token.ThrowIfCancellationRequested();
            if (await FindRunningAsync(token) is { } running) return new(running);
            try { File.Move(partial, executable, true); }
            catch (IOException)
            {
                if (await FindRunningAsync(token) is { } locked) return new(locked);
                throw;
            }
            if (await FindRunningAsync(token) is { } appeared) return new(appeared);
            progress?.Report(new(ApplicationManagerStage.Installing));
            await _runInstaller(new(executable) { UseShellExecute = true, WorkingDirectory = _directory }, token);
            return new();
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception ex) { LogService.Write("OfficeManager", "Partial installer cleanup deferred", ex, level: LogService.LogLevel.Debug); }
        }
    }

    private static async Task RunInteractiveInstallerAsync(ProcessStartInfo command, CancellationToken token)
    {
        using var process = await Task.Run(() => Process.Start(command), token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Office installer did not start");
        LogService.Write("OfficeManager", $"Office installer started pid={process.Id}");
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        int exitCode = process.ExitCode;
        LogService.Write("OfficeManager", $"Office installer exited code={exitCode}");
        if (exitCode is 1602 or 1223) return;
        if (exitCode is not (0 or 1641 or 3010)) throw new InvalidOperationException($"Office installer exit code {exitCode}");

        int idle = 0;
        while (idle < 3)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            var next = await Task.Run(OfficeSetupProcesses.FindVisible, token).ConfigureAwait(false);
            idle = next == null ? idle + 1 : 0;
        }
    }

    private async Task DownloadAsync(string path, IProgress<ApplicationManagerProgress>? progress, CancellationToken token)
    {
        Uri uri = InstallerUri;
        LogService.Write("OfficeManager", $"Requesting latest enterprise x64 graphical installer language={CultureInfo.CurrentUICulture.Name}");
        for (int redirect = 0; redirect <= 5; redirect++)
        {
            if (!IsDownloadUri(uri)) throw new InvalidDataException("Installer redirect is outside Microsoft download hosts");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.Pragma.ParseAdd("no-cache");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (response.Headers.Location == null) throw new InvalidDataException("Installer redirect has no target");
                uri = new Uri(uri, response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            long? expected = response.Content.Headers.ContentLength;
            if (expected is > MaximumBytes) throw new InvalidDataException("Installer is too large");
            await using var input = await response.Content.ReadAsStreamAsync(token);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            byte[] buffer = new byte[81920];
            long total = 0;
            int lastPercent = -1;
            void ReportBytes()
            {
                if (expected is not > 0) return;
                int percent = (int)Math.Min(100, 100 * total / expected.Value);
                if (percent == lastPercent) return;
                lastPercent = percent;
                progress?.Report(new(ApplicationManagerStage.DownloadingInstaller, percent));
            }
            ReportBytes();
            int count;
            while ((count = await input.ReadAsync(buffer, token)) != 0)
            {
                total += count;
                if (total > MaximumBytes) throw new InvalidDataException("Installer is too large");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                ReportBytes();
            }
            if (total < 64) throw new InvalidDataException("Installer is empty or truncated");
            LogService.Write("OfficeManager", $"Latest installer downloaded bytes={total}");
            return;
        }
        throw new HttpRequestException("Too many installer redirects");
    }

    internal static bool IsDownloadUri(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && (uri.Host.Equals("c2rsetup.officeapps.live.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("officecdn.microsoft.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("download.microsoft.com", StringComparison.OrdinalIgnoreCase));

}

internal static class OfficeMaintenance
{
    public static ProcessStartInfo? FindCommand()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                foreach (string name in uninstall?.GetSubKeyNames() ?? [])
                {
                    using var entry = uninstall!.OpenSubKey(name);
                    string display = entry?.GetValue("DisplayName") as string ?? "";
                    if (!display.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                        || !(display.Contains("Office", StringComparison.OrdinalIgnoreCase) || display.Contains("365", StringComparison.OrdinalIgnoreCase))) continue;
                    if (entry?.GetValue("ModifyPath") is not string modify) continue;
                    if (TryCreateCommand(modify, out var command))
                    {
                        LogService.Write("OfficeManager", "Official Office maintenance command found");
                        return command!;
                    }
                }
            }
            catch (Exception ex) { LogService.Write("OfficeManager", "Office maintenance registration unavailable", ex, level: LogService.LogLevel.Debug); }
        }
        LogService.Write("OfficeManager", "Office maintenance registration missing");
        return null;
    }

    internal static bool TryCreateCommand(string command, out ProcessStartInfo? result, Func<string, bool>? trust = null)
    {
        result = null;
        string[] parts = Split(command);
        if (parts.Length < 2 || !Path.IsPathFullyQualified(parts[0])) return false;
        string name = Path.GetFileName(parts[0]);
        if (name.Equals("OfficeClickToRun.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!parts.Skip(1).Any(part => part.Equals("scenario=repair", StringComparison.OrdinalIgnoreCase))) return false;
            foreach (string argument in parts.Skip(1))
                if (!Regex.IsMatch(argument, @"^(?:scenario=repair|(?:platform|system)=(?:x86|x64|arm64)|culture=[a-zA-Z-]+|displaylevel=true)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            if (!(trust ?? MicrosoftExecutableTrust.IsOfficeExecutable)(parts[0])) return false;
        }
        else if (name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            string arguments = string.Concat(parts.Skip(1));
            if (!Regex.IsMatch(arguments, @"^/I\{[0-9A-Fa-f-]{36}\}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || !(trust ?? MicrosoftExecutableTrust.IsMicrosoftSigned)(parts[0])) return false;
        }
        else return false;
        result = new(parts[0]) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(parts[0])! };
        foreach (string argument in parts.Skip(1)) result.ArgumentList.Add(argument);
        return true;
    }

    private static string[] Split(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return [];
        IntPtr arguments = CommandLineToArgvW(command, out int count);
        if (arguments == IntPtr.Zero) return [];
        try
        {
            var result = new string[count];
            for (int index = 0; index < count; index++) result[index] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(arguments, index * IntPtr.Size)) ?? "";
            return result;
        }
        finally { LocalFree(arguments); }
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}

internal sealed record OfficeSetupProcess(int Id, IntPtr Window);

internal static class OfficeSetupProcesses
{
    private static readonly string[] Names = ["OfficeSetup", "setup", "OfficeClickToRun", "OfficeC2RClient"];
    public static OfficeSetupProcess? Find() => Find(false);
    public static OfficeSetupProcess? FindVisible() => Find(true);

    private static OfficeSetupProcess? Find(bool visibleOnly)
    {
        using var current = Process.GetCurrentProcess();
        OfficeSetupProcess? windowless = null;
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    string name = process.ProcessName;
                    if (!Names.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (process.SessionId != current.SessionId || process.HasExited) continue;
                    string? path = GetPath(process);
                    if (path == null || !MicrosoftExecutableTrust.IsOfficeExecutable(path)) continue;
                    IntPtr window = process.MainWindowHandle;
                    if (window == IntPtr.Zero && (visibleOnly || name.Equals("OfficeC2RClient", StringComparison.OrdinalIgnoreCase))) continue;
                    if (!visibleOnly) LogService.Write("OfficeManager", $"Existing Office setup found pid={process.Id} window={window}");
                    if (window != IntPtr.Zero) return new(process.Id, window);
                    windowless ??= new(process.Id, window);
                }
                catch (Exception ex) { LogService.Write("OfficeManager", "Office process inspection unavailable", ex, level: LogService.LogLevel.Debug); }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        return windowless;
    }

    private static string? GetPath(Process process)
    {
        try { return process.MainModule?.FileName; }
        catch (System.ComponentModel.Win32Exception)
        {
            IntPtr handle = OpenProcess(0x1000, false, process.Id);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var path = new StringBuilder(32768);
                uint length = (uint)path.Capacity;
                return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }
    }
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint length);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}

internal static class MicrosoftExecutableTrust
{
    public static bool IsOfficeExecutable(string path)
    {
        if (!AppAvailability.ExecutableExists(path)) return false;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            if (!string.Equals(version.CompanyName?.Trim(), "Microsoft Corporation", StringComparison.OrdinalIgnoreCase)
                || !(version.ProductName?.Contains("Office", StringComparison.OrdinalIgnoreCase) ?? false)) return false;
            return IsMicrosoftSigned(path);
        }
        catch (Exception ex) { LogService.Write("OfficeManager", "Office executable identity unavailable", ex, level: LogService.LogLevel.Debug); return false; }
    }

    public static bool IsMicrosoftSigned(string path)
    {
        if (!AppAvailability.ExecutableExists(path)) return false;
        IntPtr infoPointer = IntPtr.Zero;
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        try
        {
            infoPointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
            Marshal.StructureToPtr(file, infoPointer, false);
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1,
                FileInfo = infoPointer, StateAction = 1, ProviderFlags = 0x1010
            };
            Guid action = new("00aac56b-cd44-11d0-8cc2-00c04fc295ee");
            try
            {
                int result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                if (result != 0)
                {
                    LogService.Write("OfficeManager", $"Executable signature verification failed hr=0x{result:X8}", level: LogService.LogLevel.Debug);
                    return false;
                }
                IntPtr provider = WTHelperProvDataFromStateData(data.StateData);
                if (provider == IntPtr.Zero) return false;
                IntPtr signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                if (signer == IntPtr.Zero) return false;
                IntPtr certificate = WTHelperGetProvCertFromChain(signer, 0);
                if (certificate == IntPtr.Zero) return false;
                var header = Marshal.PtrToStructure<ProviderCertificate>(certificate);
                if (header.Context == IntPtr.Zero) return false;
                using var leaf = new X509Certificate2(header.Context);
                return leaf.Subject.Split(',').Any(part => part.Trim().Equals("O=Microsoft Corporation", StringComparison.OrdinalIgnoreCase));
            }
            finally { data.StateAction = 2; WinVerifyTrust(new IntPtr(-1), ref action, ref data); }
        }
        catch (Exception ex) { LogService.Write("OfficeManager", "Executable signature unavailable", ex, level: LogService.LogLevel.Debug); return false; }
        finally
        {
            if (infoPointer != IntPtr.Zero)
            {
                Marshal.DestroyStructure<TrustFile>(infoPointer);
                Marshal.FreeHGlobal(infoPointer);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public IntPtr FileHandle, KnownSubject;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallback, SipClient;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr FileInfo;
        public uint StateAction;
        public IntPtr StateData, UrlReference;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProviderCertificate { public uint Size; public IntPtr Context; }
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counter);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificate);
}

internal static class OfficeWindowActivator
{
    public static bool Activate(OfficeSetupProcess process)
    {
        IntPtr window = process.Window;
        if (window != IntPtr.Zero)
        {
            GetWindowThreadProcessId(window, out uint owner);
            if (owner != process.Id) window = IntPtr.Zero;
        }
        if (window == IntPtr.Zero || !IsWindow(window))
        {
            EnumWindows((candidate, _) =>
            {
                GetWindowThreadProcessId(candidate, out uint id);
                if (id != process.Id || !IsWindowVisible(candidate)) return true;
                window = candidate;
                return false;
            }, IntPtr.Zero);
        }
        if (window == IntPtr.Zero) return false;
        ShowWindowAsync(window, IsIconic(window) ? 9 : 5);
        bool activated = SetForegroundWindow(window);
        LogService.Write("OfficeManager", $"Existing setup activation requested pid={process.Id} activated={activated}");
        if (!activated)
        {
            var flash = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window, Flags = 3, Count = 3 };
            FlashWindowEx(ref flash);
        }
        return activated;
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [StructLayout(LayoutKind.Sequential)] private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags, Count, Timeout; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint id);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FlashWindowEx(ref FlashInfo info);
}

#endregion
