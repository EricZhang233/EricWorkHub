using EricWorkHub;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

if (args is ["--instance-client", var instanceIdentity, var instanceCache])
{
    ConfigService.CachePathOverride = instanceCache;
    using var instance = new SingleInstance(instanceIdentity);
    bool notified = !instance.IsPrimary && await instance.NotifyAsync();
    Console.WriteLine((notified ? "secondary-notified" : "instance-fixture-failed") + " primary=" + instance.IsPrimary);
    Environment.ExitCode = notified ? 0 : 1;
    LogService.FlushAndStop();
    if (!notified)
        foreach (string log in Directory.EnumerateFiles(Path.Combine(instanceCache, "log"), "*" + Environment.ProcessId + "*.log"))
            foreach (string line in File.ReadLines(log).Where(line => line.Contains("Single instance notification"))) Console.Error.WriteLine(line);
    return;
}
foreach (var suite in PlatformRegression.Suites)
{
    if (suite.RunDiagnostic(args) is not { } diagnostic) continue;
    await diagnostic;
    return;
}
if (args is ["--validate-release", var installer, var releaseRepository])
{
    SetupPackageValidation.Validate(installer, releaseRepository);
    ReleasePackageValidation.Validate(installer, releaseRepository);
    return;
}

string testCache = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "eric", "ericworkhub", "tests"));
string root = Path.Combine(testCache, "EricWorkHub.Tests." + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
ConfigService.CachePathOverride = root;
string logDirectory = Path.Combine(root, "log");
Directory.CreateDirectory(logDirectory);
string expired = Path.Combine(logDirectory, "app-expired.log");
string recent = Path.Combine(logDirectory, "app-recent.log");
string oversized = Path.Combine(logDirectory, "app-oversized.log");
File.WriteAllText(expired, "expired"); File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-31));
File.WriteAllText(recent, "recent");
using (var file = File.Create(oversized)) file.SetLength(101L * 1024 * 1024);
File.SetLastWriteTimeUtc(oversized, DateTime.UtcNow.AddDays(-1));
int checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL " + description);
    checks++;
    Console.WriteLine("PASS " + description);
}

try
{
    foreach (var suite in PlatformRegression.Suites)
        await suite.RunAsync(root, Check);
    await TodoTests.RunAsync(root, Check);
    await UpdateTests.RunAsync(Check);
    await CloudTests.RunAsync(root, Check);
    Check(typeof(RecentItem).Assembly == typeof(Text).Assembly, "Core logic and text resources compile into the same assembly");
    var previousUiCulture = CultureInfo.CurrentUICulture;
    try
    {
        foreach (var (locale, expectedLanguage, recentLabel, managerLabel) in new[]
        {
            ("zh-CN", Text.ChineseLanguage, "最近文档", "再次单击或右击以打开管理器"),
            ("zh-HK", Text.ChineseLanguage, "最近文档", "再次单击或右击以打开管理器"),
            ("en-US", Text.EnglishLanguage, "Recent documents", "Click again or right-click to open the manager"),
            ("ja-JP", Text.EnglishLanguage, "Recent documents", "Click again or right-click to open the manager")
        })
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(locale);
            Check(Text.CurrentLanguage == expectedLanguage && Text.T("Recent") == recentLabel
                && Text.T("PlatformManagerTooltip") == managerLabel && Text.F("VersionDisplay", "2.3.4") == "Ver.2.3.4",
                $"embedded UI text follows the system display language for {locale}");
        }
    }
    finally { CultureInfo.CurrentUICulture = previousUiCulture; }
    var systemApp = new DetectedApp("system-fixture", "System fixture", "Icon fixture",
        [new(AppTargetKind.Executable, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))]);
    var systemImage = await Task.Run(() => SystemIconReader.ForApplication(systemApp));
    Check(systemImage is { Length: > 8 } && systemImage.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "background Shell image extraction returns a real PNG without launching the executable");
    using (var image = System.Drawing.Image.FromStream(new MemoryStream(systemImage!)))
        Check(image.Width > 0 && image.Height > 0, "system application icon has valid image dimensions");
    Check(await Task.Run(() => SystemIconReader.ForExtension(".txt")) is { Length: > 0 }, "system extension icon lookup requires no real document");
    var missingApp = systemApp with { Targets = [new(AppTargetKind.Executable, Path.Combine(root, "missing.exe"))] };
    Check(await Task.Run(() => SystemIconReader.ForApplication(missingApp)) == null,
        "missing application icons return the placeholder state");
    string executableFixture = Path.Combine(root, "fixture.exe");
    File.WriteAllText(executableFixture, "non-executable existence fixture");
    var executableTarget = new AppTarget(AppTargetKind.Executable, executableFixture);
    var existingApp = new DetectedApp("editor", "Fixture editor", "Fixture description", [executableTarget]);
    var emptyPackage = existingApp with { Targets = [new(AppTargetKind.Package, "")] };
    Check(existingApp.IsInstalled && !missingApp.IsInstalled && !emptyPackage.IsInstalled,
        "all classic applications require an existing executable and empty package IDs are rejected");
    Check(!AppAvailability.ExecutableExists(root) && !await AppAvailability.LaunchPackageEntryAsync("invalid-package-id"), "directories and malformed package launch entries cannot become installed apps");
    string emptyAlias = Path.Combine(root, "empty-alias.exe");
    File.WriteAllBytes(emptyAlias, []);
    var aliasApp = existingApp with { Targets = [new(AppTargetKind.Executable, emptyAlias)] };
    Check(!AppAvailability.ExecutableExists(emptyAlias) && !aliasApp.IsInstalled,
        "zero-byte execution aliases are not treated as real executable images");
    Check(await Task.Run(() => SystemIconReader.ForApplication(aliasApp)) == null,
        "icon extraction does not accept a generic image from an empty execution alias");
    var appLaunches = new List<string>();
    var appOpener = new OperationService(info => appLaunches.Add(info.FileName), launchPackage: id =>
    {
        appLaunches.Add(id);
        return Task.FromResult(id.StartsWith("Fixture.Package!", StringComparison.Ordinal));
    });
    Check(await appOpener.OpenAppAsync(existingApp) == null && appLaunches.SequenceEqual([executableFixture]),
        "application launch rechecks a valid executable without starting the fixture");
    var packageTarget = new AppTarget(AppTargetKind.Package, "Fixture.Package!App");
    var classicWithPackage = existingApp with { Key = "classic-first", Targets = [executableTarget, packageTarget] };
    var packageFirst = existingApp with { Key = "package-first", Targets = [packageTarget, executableTarget] };
    var unavailable = new AppTarget(AppTargetKind.Package, "Fixture.Unavailable!App");
    var fallbackPackage = existingApp with { Key = "package-fallback", Targets = [unavailable, executableTarget] };
    appLaunches.Clear();
    Check(await appOpener.OpenAppAsync(classicWithPackage) == null && appLaunches.SequenceEqual([executableFixture]),
        "launch follows the platform's executable-first target order");
    appLaunches.Clear();
    Check(await appOpener.OpenAppAsync(packageFirst) == null && appLaunches.SequenceEqual([packageTarget.Value]),
        "launch follows the platform's package-first target order");
    appLaunches.Clear();
    Check(await appOpener.OpenAppAsync(fallbackPackage) == null && appLaunches.SequenceEqual([unavailable.Value, executableFixture]),
        "launch tries the next target when package activation fails");
    Check(await appOpener.OpenAppAsync(missingApp) == Text.T("MissingApp"), "applications removed since detection cannot be launched");
    var coreApps = new[] { existingApp, new DetectedApp("absent-editor", "Absent editor", "Fixture description", []) };
    var coreDocument = new RecentItem("fixture", "https://example.com/core.docx", DateTimeOffset.UtcNow, existingApp.Key, "Fixture", true);
    int phase = 0;
    var hub = new HubService((_, cancellation) => { cancellation.ThrowIfCancellationRequested(); return Task.FromResult<IReadOnlyList<DetectedApp>>(coreApps); },
        (_, _) => phase switch
        {
            0 => Task.FromResult(new RecentResult([coreDocument], [], false)),
            1 => Task.FromResult(new RecentResult([], ["fixture-source-failure"], true)),
            2 => throw new IOException("fixture collection failure"),
            _ => Task.FromResult(new RecentResult([], [], false))
        });
    var initialSnapshot = await hub.RefreshAsync(true, default);
    Check(initialSnapshot is { Apps.Count: 1, Documents.Count: 1 } && initialSnapshot.Apps[0].Key == existingApp.Key,
        "Core application lists contain installed applications without a synthetic manager entry");
    phase = 1;
    var failedSnapshot = await hub.RefreshAsync(true, default);
    Check(initialSnapshot!.Documents.SequenceEqual(failedSnapshot!.Documents) && failedSnapshot.Warnings.Single() == "fixture-source-failure", "all-source failures preserve the last document snapshot");
    phase = 2;
    var crashedSnapshot = await hub.RefreshAsync(true, default);
    Check(initialSnapshot.Documents.SequenceEqual(crashedSnapshot!.Documents) && crashedSnapshot.Warnings.Single() == Text.T("RefreshFailed"), "Core reports unexpected failures while preserving prior apps and documents");
    phase = 3;
    Check((await hub.RefreshAsync(true, default)) is { Documents.Count: 0, Warnings.Count: 0 }, "successful empty refresh clears stale documents and previous warnings");
    Check(await hub.RefreshAsync(false, default) == null, "Core coalesces background refreshes");
    using (var hubCancellation = new CancellationTokenSource())
    {
        hubCancellation.Cancel();
        try { await hub.RefreshAsync(true, hubCancellation.Token); throw new Exception("cancelled Core refresh ran"); }
        catch (OperationCanceledException) { Check(true, "Core cancellation remains cancellation"); }
    }
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var launchRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int launches = 0;
    var opener = new OperationService(_ => { Interlocked.Increment(ref launches); started.SetResult(); launchRelease.Task.GetAwaiter().GetResult(); });
    var firstOpen = opener.OpenProjectAsync(false);
    try
    {
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(await opener.OpenProjectAsync(false) == null && launches == 1, "Core prevents concurrent duplicate launches");
    }
    finally { launchRelease.TrySetResult(); }
    Check(await firstOpen == null && await opener.OpenProjectAsync(false) == null && launches == 1, "successful launch is debounced for one second");
    var brokenOpener = new OperationService(_ => throw new InvalidOperationException("fixture shell failure"));
    Check(await brokenOpener.OpenProjectAsync(false) == Text.T("OpenWebFailed"), "Core returns resource-backed operation failures");
    var projectLinks = new List<string>();
    var projectOpener = new OperationService(info =>
    {
        if (!info.UseShellExecute) throw new InvalidOperationException("Expected a shell link");
        projectLinks.Add(info.FileName);
    });
    Check(await projectOpener.OpenStorePageAsync() == null && await projectOpener.OpenProjectAsync(false) == null
        && await projectOpener.OpenNewIssueAsync() == null && projectLinks.SequenceEqual([
            "ms-windows-store://pdp/?ProductId=9N7L931G375F",
            "https://github.com/EricZhang233/EricWorkHub",
            "https://github.com/EricZhang233/EricWorkHub/issues/new"]), "Project submenu routes open the expected Store and GitHub pages");
    Check(await brokenOpener.OpenDocumentAsync(coreDocument with { Location = Path.Combine(root, "deleted.docx") }) == Text.T("MissingDocument"), "Core reports missing documents without invoking the shell");
    var expected = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    Check(DocumentLocation.Identity(@"C:\Docs\A.docx") == DocumentLocation.Identity("file:///C:/docs/a.docx"), "file URI and Windows path share an identity");
    Check(DocumentLocation.Identity("https://EXAMPLE.com/Report.pdf?token=AbC") == DocumentLocation.Identity("https://example.com/Report.pdf?token=AbC"), "web host case is normalized");
    Check(DocumentLocation.Identity("https://example.com/Report.pdf?token=AbC") != DocumentLocation.Identity("https://example.com/report.pdf?token=abc"), "web path and token case remain distinct");
    Check(DocumentLocation.Identity("https://example.com//a.pdf") != DocumentLocation.Identity("https://example.com/a.pdf"), "significant double slashes remain distinct");
    Check(!DocumentLocation.TryParse("custom:run.pdf", out _, out _) && !DocumentLocation.TryParse("relative.docx", out _, out _), "unsupported schemes and relative paths are rejected");
    Check(!DocumentLocation.Display("https://example.com/a.pdf?token=secret").Contains("secret"), "display location omits URL query tokens");
    var first = new RecentItem("old", "https://example.com/a.pdf", expected, "editor", "Source A", true);
    var newer = first with { Title = "new", Timestamp = expected.AddHours(1), Source = "Source B" };
    var merged = Recent.Merge([first, newer, first]);
    Check(merged.Count == 1 && merged[0].Timestamp == newer.Timestamp && merged[0].Title == newer.Title && merged[0].Source.Contains(first.Source), "cross-source merge retains the newest visit and all sources");
    Check(Recent.Merge([first, newer with { Location = "https://example.com/A.pdf" }]).Count == 2, "distinct web documents survive merging");
    Check(!Recent.TryCreate(Path.Combine(root, "missing.docx"), "editor", "Cache", expected, out _), "deleted cached documents are filtered");
    Check(Recent.TryCreate(@"\\offline-server\share\a.docx", "editor", "Cache", null, out var network) && network!.IsNetwork && network.TimeKind == DocumentTimeKind.Unknown, "offline network paths survive without filesystem probing");
    string document = Path.Combine(root, "document.docx"); File.WriteAllText(document, "fixture");
    Check(Recent.TryCreate(document, "editor", "Fixture", null, out var modified) && modified!.TimeKind == DocumentTimeKind.Modified, "modification fallback is labelled explicitly");
    Check(LaunchService.ForDocument(new Uri(document).AbsoluteUri).FileName == document, "file URI opens through the normalized local path");
    try { LaunchService.ForDocument("custom:run.pdf"); Check(false, "unsafe launch rejected"); } catch (ArgumentException) { Check(true, "unsafe launch rejected"); }

    Check(ConfigService.Settings.UseInstalledAppsOnly, "recent documents default to installed applications");
    var related = Recent.Merge([first, first with { App = "viewer", Source = "Source B" }])[0];
    Check(related.AppKeys.Contains(first.App) && related.AppKeys.Contains("viewer"), "cross-app deduplication preserves every associated app");
    Check(Recent.Merge([first, first with { Timestamp = expected.AddYears(1), TimeKind = DocumentTimeKind.Modified }])[0].TimeKind == DocumentTimeKind.Accessed, "a modification fallback cannot replace a known visit");

    var restored = WindowPlacement.Fit(new(-1700, -900, 900, 600), [new(0, 0, 1920, 1080), new(-1920, -1080, 1920, 1080)]);
    Check(restored.X == -1700 && restored.Y == -900, "negative monitor coordinates restore correctly");
    var detached = WindowPlacement.Fit(new(-5000, 5000, 9000, 5000), [new(0, 0, 1280, 720)]);
    Check(detached == new WindowBounds(0, 0, 1280, 720), "disconnected monitor and oversized bounds are clamped");
    var lru = new BoundedCache<string, int>(2); lru.Set("a", 1); lru.Set("b", 2); lru.TryGet("a", out _); lru.Set("c", 3);
    Check(!lru.TryGet("b", out _) && lru.TryGet("a", out _), "bitmap cache evicts the least recently used item");

    var rows = new ObservableCollection<ListRow> { new("a", "A"), new("b", "B"), new("c", "C") };
    var a = rows[0]; var b = rows[1]; var c = rows[2];
    var changes = new List<NotifyCollectionChangedAction>();
    rows.CollectionChanged += (_, args) => changes.Add(args.Action);
    void ApplyRows(params RowData[] models) => StableList.Apply(rows, models, row => row.Key, model => model.Key,
        model => new ListRow(model.Key, model.Text), (row, model) => row.Text = model.Text);
    ApplyRows(new("a", "A", ["new metadata allocation"]), new("b", "B", []), new("c", "C", []));
    Check(changes.Count == 0 && ReferenceEquals(rows[0], a) && ReferenceEquals(rows[1], b) && ReferenceEquals(rows[2], c), "unchanged snapshots cause zero list events despite newly allocated metadata");
    var icon = a.Icon;
    ApplyRows(new("a", "updated", []), new("b", "B", []), new("c", "C", []));
    Check(changes.Count == 0 && rows[0].Text == "updated" && ReferenceEquals(rows[0].Icon, icon), "text updates reuse the row and retain its decoded icon");
    ApplyRows(new("c", "C", []), new("b", "B", []), new("a", "updated", []));
    Check(rows.Select(row => row.Key).SequenceEqual(new[] { "c", "b", "a" }) && changes.All(action => action == NotifyCollectionChangedAction.Move)
        && ReferenceEquals(rows[2], a), "genuine reordering uses Move without Reset or replacement");
    changes.Clear();
    ApplyRows(new("b", "B", []), new("a", "updated", []), new("d", "D", []));
    Check(changes.SequenceEqual(new[] { NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add }) && ReferenceEquals(rows[0], b), "membership changes touch only the removed and added rows");
    changes.Clear();
    try { ApplyRows(new("b", "B", []), new("b", "duplicate", [])); Check(false, "duplicate snapshot rejected"); }
    catch (ArgumentException) { Check(changes.Count == 0 && rows.Count == 3, "invalid duplicate snapshot is rejected before mutating the visible list"); }

    var gate = new RefreshGate();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int running = 0, concurrent = 0, scans = 0;
    var scan = gate.RunAsync(false, TimeSpan.Zero, async _ => { concurrent = Math.Max(concurrent, ++running); scans++; entered.SetResult(); await release.Task; running--; }, default);
    await entered.Task;
    Check(!await gate.RunAsync(false, TimeSpan.Zero, _ => throw new Exception("overlap"), default), "background refresh does not overlap an active scan");
    var forced = gate.RunAsync(true, TimeSpan.Zero, _ => { concurrent = Math.Max(concurrent, ++running); scans++; running--; return Task.CompletedTask; }, default);
    Check(!forced.IsCompleted, "manual refresh waits for the active scan");
    using var cancelled = new CancellationTokenSource();
    var waiting = gate.RunAsync(true, TimeSpan.Zero, _ => throw new Exception("cancelled scan ran"), cancelled.Token);
    cancelled.Cancel();
    try { await waiting; Check(false, "queued refresh cancellation"); } catch (OperationCanceledException) { Check(true, "queued refresh cancellation"); }
    release.SetResult(); await scan; await forced;
    Check(concurrent == 1 && scans == 2, "refresh concurrency is bounded to one");
    Check(!await gate.RunAsync(false, TimeSpan.FromSeconds(10), _ => throw new Exception("throttled scan ran"), default), "successful refresh is throttled");
    try { await gate.RunAsync(true, TimeSpan.Zero, _ => throw new IOException("fixture failure"), default); } catch (IOException) { }
    Check(await gate.RunAsync(true, TimeSpan.Zero, _ => Task.CompletedTask, default), "refresh gate is released after failure");

    var empty = Recent.GetItems(new AppSettings(), new HashSet<string>(), [], default);
    Check(empty.Items.Count == 0 && !empty.AllSourcesFailed, "disabled sources produce a clean empty state");

    string? repository = AppContext.BaseDirectory;
    while (repository != null && !File.Exists(Path.Combine(repository, "EricWorkHub.csproj"))) repository = Path.GetDirectoryName(repository);
    if (repository != null)
    {
        WorkflowValidation.Run(repository, Check);
        string logSource = File.ReadAllText(Path.Combine(repository, "Core", "LogService.cs")).Replace("\r\n", "\n").Trim()
            .Replace("ConfigService.LogFailurePath", "Path.Combine(Path.GetTempPath(), \"ericworkhub-log-error.txt\")", StringComparison.Ordinal);
        Check(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(logSource))) == "33EEC098572DC775B083E422B6E0FFF2FF49F570573704F1AC8214B0AF4690DA", "logger matches the pinned EGL source contract in standalone CI");
        string egl = Path.Combine(repository, "..", "EricGameLauncher", "Core");
        if (File.Exists(Path.Combine(egl, "LogService.cs")))
        {
            string Normalize(string value) => value.Replace("EricGameLauncher", "EricWorkHub").Replace("ericgamelauncher-log-error", "ericworkhub-log-error").Replace("\r\n", "\n").Trim();
            Check(Normalize(File.ReadAllText(Path.Combine(egl, "LogService.cs"))) == logSource, "logger matches EricGameLauncher after adapting application identity and the failure log path");
            Check(Normalize(File.ReadAllText(Path.Combine(egl, "SensitiveText.cs"))) == Normalize(File.ReadAllText(Path.Combine(repository, "Core", "SensitiveText.cs"))), "redaction matches EricGameLauncher exactly");
        }
    }
    string fakeToken = "ghp_" + new string('a', 36);
    using (LogService.StartOperation("Test", "TimedOperation", "test-operation"))
        LogService.Write("Test", "githubToken=" + fakeToken);
    LogService.Write("Test", "debug-marker", level: LogService.LogLevel.Debug);
    LogService.Write("Test", "error-marker", new InvalidOperationException("fixture exception"), level: LogService.LogLevel.Error);
    LogService.Write("Stress", "rotation-probe|" + new string('r', 6 * 1024 * 1024) + "|end", level: LogService.LogLevel.Warn);
    bool rotated = SpinWait.SpinUntil(() => Directory.GetFiles(logDirectory, "app-*-1.log").Length > 0, TimeSpan.FromSeconds(15));
    const int count = 12000;
    var stopwatch = Stopwatch.StartNew();
    Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
        LogService.Write("Stress", $"critical-{index:D5}|" + new string('x', 1024) + "|end", level: LogService.LogLevel.Warn));
    LogService.Write("Stress", "flush-tail-marker", level: LogService.LogLevel.Error);
    LogService.FlushAndStop();
    string contents = string.Join('\n', Directory.GetFiles(logDirectory, "app-*.log").Select(File.ReadAllText));
    var observed = Regex.Matches(contents, @"critical-(\d{5})\|").Select(match => int.Parse(match.Groups[1].Value)).ToHashSet();
    Check(observed.Count == count, "all 12000 concurrent warnings survive bounded queue overflow");
    Check(contents.Contains("flush-tail-marker"), "shutdown drains the final error entry");
    Check(!File.Exists(expired) && !File.Exists(oversized) && File.Exists(recent), "logger enforces 30-day and 100-MB retention");
    Check(rotated, "logger rotates at the 5-MB threshold");
    Check(contents.Split('\n').Where(line => line.Contains("critical-")).All(line => line.TrimEnd('\r').EndsWith("|end")), "concurrent critical fallback preserves complete lines");
    Check(!contents.Contains(fakeToken) && contents.Contains("[redacted]"), "logger redacts secrets");
    Check(contents.Contains("OperationStart TimedOperation") && contents.Contains("OperationEnd TimedOperation duration=") && contents.Contains("op=test-operation"), "operation IDs and timings survive shutdown");
    Check(Regex.IsMatch(contents, @"\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}Z Test/ERROR\] Program.cs:\d+\.") && contents.Contains("Stack="), "UTC, level, caller and exception layout matches the EGL format");
    Check(contents.Contains("Test/DEBUG"), "debug entries use the shared level format");
    foreach (var suite in PlatformRegression.Suites)
        suite.CheckLogs(contents, Check);
    Console.WriteLine($"{checks} checks passed; logger stress={stopwatch.ElapsedMilliseconds}ms.");
}

finally
{
    LogService.FlushAndStop();
    string resolved = Path.GetFullPath(root);
    if (resolved.StartsWith(testCache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(resolved).StartsWith("EricWorkHub.Tests.", StringComparison.Ordinal)) Directory.Delete(resolved, true);
}

sealed record RowData(string Key, string Text, string[] Metadata);
sealed class ListRow(string key, string text)
{
    public string Key { get; } = key;
    public string Text { get; set; } = text;
    public object Icon { get; } = new();
}
