using EricWorkHub;
using System.Diagnostics;
using System.Text;

internal static class TodoTests
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        await CheckPlatformsAsync(root, check);
        await CheckDocumentOpenAsync(root, check);
        check(ConfigService.ReadDocumentOpening("""{"Theme":2,"DocumentOpening":1}""") == DocumentOpeningMode.WindowsDefault
            && ConfigService.ReadDocumentOpening(null) == DocumentOpeningMode.SelectedPlatform
            && ConfigService.ReadDocumentOpening("""{"DocumentOpening":99}""") == DocumentOpeningMode.SelectedPlatform,
            "document opening restores a saved choice and defaults missing or unknown values");
        ProcessStartInfo? cacheFolder = null;
        check(await new OperationService(info => cacheFolder = info).OpenCacheAsync() == null
            && cacheFolder is { UseShellExecute: true } && cacheFolder.FileName == ConfigService.SystemCachePath,
            "the cache shortcut opens the configured cache root through the shell");
        var schedule = new ForegroundRefreshPolicy();
        check(ForegroundRefreshPolicy.Interval == TimeSpan.FromMilliseconds(7500) && !schedule.RunTimer && !schedule.TryBegin(),
            "refresh uses a 7.5-second interval and has no timer or scan while initially in the background");
        check(schedule.SetActive(true) && schedule.RunTimer && schedule.TryBegin() && !schedule.TryBegin(),
            "foreground activation starts an immediate refresh and overlapping timer ticks are coalesced");
        check(!schedule.SetActive(true), "activation notifications without a focus transition do not schedule another immediate scan");
        schedule.SetActive(false);
        check(!schedule.RunTimer && !schedule.Complete(), "losing foreground stops timing and does not queue a background refresh");
        schedule.SetActive(true);
        schedule.TryBegin();
        schedule.SetActive(false);
        schedule.SetActive(true);
        schedule.SetActive(false);
        schedule.SetActive(true);
        check(schedule.Complete() && schedule.TryBegin() && !schedule.Complete(),
            "focus gained during a slow scan queues exactly one immediate follow-up refresh");
        schedule.Close();
        check(!schedule.RunTimer && !schedule.SetActive(true) && !schedule.TryBegin(), "closing the window permanently stops refresh scheduling");
        var now = DateTimeOffset.UtcNow;
        string file = Path.Combine(root, "preview.docx");
        File.WriteAllText(file, "isolated document metadata fixture");
        check(SourcePath.Exists(root, true) && SourcePath.Exists(file, false) && !SourcePath.Exists(Path.Combine(root, "absent"), true),
            "source existence probes distinguish missing data from exceptions without suppressing permission failures");
        var document = new RecentItem("preview", file, now, "editor", "Fixture", false);
        var expiryTime = now;
        var expiring = new RecentSourceCache(() => expiryTime);
        expiring.Update("offline", [document with { TimeKind = DocumentTimeKind.Unknown }], true, 10);
        expiryTime = now.AddDays(11);
        check(expiring.Update("offline", [], false, 10).Count == 0,
            "failed snapshots with unknown document times also expire by their last successful read");
        var pdf = document with { Location = "https://example.com/Folder/Preview.pdf?token=isolated#page=2", App = "standalone", Source = "Web fixture", IsCloud = true };
        var cloudDetails = pdf with { TimeKind = DocumentTimeKind.Unknown, RelatedApps = "viewer;standalone" };
        check(cloudDetails.DetailsText == string.Join(Text.T("StatusSeparator"), Text.T("TimeUnknown"), "standalone", Text.T("CloudDocument"))
            && cloudDetails.AppKeys.SequenceEqual(["viewer", "standalone"]),
            "recent document details show time, primary app and type while retaining related app keys for opening");
        var previewLink = pdf with { Title = "Preview.DOCX", Location = "https://example.com/preview.aspx?token=isolated" };
        check(DocumentPreview.IconExtension(pdf) == ".pdf" && DocumentPreview.IconExtension(previewLink) == ".docx"
            && DocumentPreview.IconExtension(previewLink with { Title = "Preview" }).Length == 0,
            "cloud previews use a file extension instead of the web viewer's page extension");
        string unregistered = ".ewh" + Guid.NewGuid().ToString("N")[..12];
        check(SystemIconReader.ForSpecificExtension(unregistered) == null && SystemIconReader.ForExtension("") is { Length: > 0 },
            "a generic Shell icon is distinguishable from an icon registered for a file type");
        var cache = new RecentSourceCache();
        cache.Update("editor:recent", [document], true);
        cache.Update("web:recent", [pdf], true);
        check(cache.Update("editor:recent", [], false).SequenceEqual(new[] { document })
            && cache.Update("web:recent", [], true).Count == 0,
            "a failed source keeps its own snapshot while another successful empty source is cleared");
        check(cache.Update("editor:recent", [], true).Count == 0 && cache.Update("editor:recent", [], false).Count == 0,
            "successful empty reads replace prior snapshots and cannot resurrect them on later failures");
        cache.Update("editor:recent", [document], true);
        cache.Retain(new HashSet<string>(StringComparer.Ordinal) { "web:recent" });
        check(cache.Update("editor:recent", [], false).Count == 0, "disabled and removed source identities discard cached snapshots");
        var settings = new AppSettings();
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "editor", "viewer" };
        var standalone = new AppPlatformCatalog([new FixturePlatform(pdf.App, 0, file)]);
        var noPlatforms = new AppPlatformCatalog([]);
        RecentItem[] retained = [document with { Timestamp = now.AddDays(-91) }, pdf];
        check(RecentSourceCache.Filter(retained, settings, installed, default, now, standalone).SequenceEqual([pdf])
            && RecentSourceCache.Filter(retained, settings, installed, default, now, noPlatforms).Count == 0,
            "retained snapshots expire old records and respect the enabled platforms' document sources");
        var related = document with { RelatedApps = "editor;viewer" };
        var viewerOnly = RecentSourceCache.Filter([related], settings, new HashSet<string> { "viewer" }, default, now, noPlatforms).Single();
        check(viewerOnly.App == "viewer" && viewerOnly.RelatedApps == "viewer",
            "uninstalled application tags are removed from retained multi-application documents");
        check(RecentSourceCache.Filter([document with { Location = Path.Combine(root, "deleted.docx") }, document with { App = "absent-editor" }],
            settings, installed, default, now, noPlatforms).Count == 0, "deleted files and unavailable editors are excluded from retained source snapshots");
        var sourceAwareHub = new HubService((_, _) => Task.FromResult<IReadOnlyList<DetectedApp>>([]),
            (_, _) => Task.FromResult(new RecentResult([], [], true, true)));
        check((await sourceAwareHub.RefreshAsync(true, default))!.Documents.Count == 0,
            "source-aware complete failure does not restore an unfiltered aggregate snapshot");

        var collecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collected = new TaskCompletionSource<RecentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = new DetectedApp(document.App, "Fixture editor", "Fixture description",
            [new(AppTargetKind.Executable, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))]);
        HubSnapshot? ready = null;
        var fast = new HubService((_, _) => Task.FromResult<IReadOnlyList<DetectedApp>>([app]), (_, _) => { collecting.TrySetResult(); return collected.Task; });
        var refresh = fast.RefreshAsync(true, default, snapshot => ready = snapshot);
        await collecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check(ready is { Apps.Count: 1, Documents.Count: 0 } && !refresh.IsCompleted && ready.Apps[0].Key == app.Key,
            "installed applications are published before a slow document source completes");
        collected.SetResult(new([document], [], false));
        check((await refresh)!.Documents.Single() == document, "document collection fills the existing application snapshot afterward");

        var before = DocumentPreview.Refresh(document);
        File.AppendAllText(file, " content changed");
        var after = DocumentPreview.Refresh(document);
        check(before.Timestamp == after.Timestamp && DocumentPreview.Key(before) != DocumentPreview.Key(after),
            "file content metadata invalidates previews even when the recorded access time is unchanged");
        var preview = new PreviewRequestState();
        preview.Update(DocumentPreview.Key(before));
        check(preview.TryBegin(out int oldRequest) && !preview.TryBegin(out _), "visible preview requests coalesce for the same revision");
        preview.Update(DocumentPreview.Key(after));
        check(preview.TryBegin(out int newRequest) && !preview.Complete(oldRequest, true) && preview.Complete(newRequest, true)
            && !preview.Complete(oldRequest, true) && !preview.TryBegin(out _),
            "outdated preview completions cannot overwrite a newer image or request");
        preview.Update("another-revision");
        preview.TryBegin(out int failedRequest);
        check(!preview.Complete(failedRequest, false) && preview.TryBegin(out _), "failed preview replacements keep the old image eligible for a later retry");

        var bounds = new WindowBounds(-1800, -900, 900, 650);
        var window = new WindowStateTracker(new(bounds, 230, false, 96));
        window.Observe(WindowMode.Normal, bounds with { X = -1700 }, 144);
        var restored = window.State.Bounds;
        window.Observe(WindowMode.Maximized, new(-1920, -1080, 1920, 1080), 144);
        window.Observe(WindowMode.Minimized, new(-32000, -32000, 0, 0), 96);
        check(window.State.Maximized && window.State.Bounds == restored && window.State.Dpi == 144,
            "maximized and minimized closes preserve the latest normal bounds and last non-minimized state");
        window.Observe(WindowMode.Normal, restored, 144);
        check(!window.State.Maximized, "restoring a maximized window clears the persisted maximized state");
        var scaled = WindowPlacement.Scale(bounds, 96, 144);
        check(scaled.X == bounds.X && scaled.Y == bounds.Y && scaled.Width == 1350 && scaled.Height == 975
            && WindowPlacement.Scale(bounds, 0, 144) == bounds,
            "DPI restoration scales normal dimensions while retaining negative multi-monitor coordinates and legacy bounds");
        check(WindowPlacement.Restore(new(20, 20, 1800, 900), 144, 96, [new(0, 0, 1280, 720)]).Width == 1200,
            "DPI scaling precedes work-area clamping when restoring onto a smaller display");

        var localMenu = DocumentActions.Menu(document with { Location = new Uri(file).AbsoluteUri });
        check(!localMenu.IsLink && localMenu.CopyText == file && DocumentActions.ContainingLocation(document).Arguments == "/select,\"" + file + "\"",
            "local document actions copy normalized paths and select the file in Explorer without invoking a command shell");
        check(DocumentActions.ContainingLocation(document with { Location = @"\\offline-server\share\folder\doc.docx" }).Arguments.Contains(@"\\offline-server\share\folder\doc.docx"),
            "network document actions preserve UNC targets without probing offline shares");
        check(DocumentActions.Menu(pdf).CopyText == pdf.Location
            && DocumentActions.ContainingLocation(pdf).FileName == "https://example.com/Folder/",
            "web actions copy the complete link while opening a parent location without document tokens");

        string identity = "EricWorkHub.Tests." + Guid.NewGuid().ToString("N");
        var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var primary = new SingleInstance(identity))
        {
            check(primary.IsPrimary, "an isolated single-instance scope elects its first process");
            primary.StartServer(() => signalled.TrySetResult());
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { typeof(TodoTests).Assembly.Location, "--instance-client", identity, root }) start.ArgumentList.Add(argument);
            using var child = Process.Start(start)!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await child.WaitForExitAsync(deadline.Token);
                string output = await child.StandardOutput.ReadToEndAsync();
                string error = await child.StandardError.ReadToEndAsync();
                check(child.ExitCode == 0 && output.Contains("secondary-notified"),
                    "a separate process notifies the primary and exits before creating a UI or scanning applications; exit=" + child.ExitCode + " stdout=" + output + " stderr=" + error);
                await signalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                check(signalled.Task.IsCompletedSuccessfully, "the primary receives the bounded activation message from the second process");
            }
            finally { if (!child.HasExited) child.Kill(); }
        }
        using (var reopened = new SingleInstance(identity)) check(reopened.IsPrimary, "primary shutdown releases the instance scope for a clean restart");

        var bundle = BundleFixture();
        check(ReleasePackageValidation.ReadBundle(bundle).Count == 2, "release validation reads the actual .NET bundle header and embedded configuration entries");
        foreach (byte[] invalid in new[] { new byte[64], bundle[..1000], CorruptBundle(bundle) })
        {
            try { ReleasePackageValidation.ReadBundle(invalid); throw new Exception("Invalid bundle was accepted"); }
            catch (InvalidDataException) { check(true, "release validation rejects absent, truncated or out-of-range embedded host configuration"); }
        }
    }

    private static byte[] CorruptBundle(byte[] source)
    {
        var copy = source.ToArray();
        BitConverter.GetBytes(long.MaxValue).CopyTo(copy, 248);
        return copy;
    }

    private static byte[] BundleFixture()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        stream.Position = 248;
        writer.Write(4096L);
        writer.Write(ReleasePackageValidation.BundleMarker);
        stream.Position = 512; writer.Write(Encoding.UTF8.GetBytes("{\"libraries\":{}}"));
        stream.Position = 768; writer.Write(Encoding.UTF8.GetBytes("{\"runtimeOptions\":{}}"));
        stream.Position = 4096;
        writer.Write(6U); writer.Write(0U); writer.Write(2); writer.Write("isolated");
        writer.Write(512L); writer.Write(16L); writer.Write(768L); writer.Write(21L); writer.Write(0UL);
        writer.Write(512L); writer.Write(16L); writer.Write(0L); writer.Write((byte)3); writer.Write("EricWorkHub.deps.json");
        writer.Write(768L); writer.Write(21L); writer.Write(0L); writer.Write((byte)4); writer.Write("EricWorkHub.runtimeconfig.json");
        return stream.ToArray();
    }

    private static async Task CheckPlatformsAsync(string root, Action<bool, string> check)
    {
        var emptyDetection = new HubService((_, _) => Task.FromResult<IReadOnlyList<DetectedApp>>([]),
            (_, _) => Task.FromResult(new RecentResult([], [], false)), platforms: new AppPlatformCatalog([]));
        check(emptyDetection.Snapshot.Apps.Count == 0, "application snapshots start without a synthetic manager row");
        check((await emptyDetection.RefreshAsync(true, default))!.Apps.Count == 0,
            "empty application detection does not insert the manager into the installed application list");

        var empty = new HubService(platforms: new AppPlatformCatalog([]));
        check(empty.Platforms.Count == 0 && (await empty.RefreshAsync(true, default)) is { Apps.Count: 0, Documents.Count: 0, Warnings.Count: 0 },
            "the host refreshes without any platform or document source");

        string executable = Path.Combine(root, "platform-fixture.exe");
        File.WriteAllText(executable, "non-executable fixture");
        var first = new FixturePlatform("first", 10, executable);
        var second = new FixturePlatform("second", 20, executable);
        check(first.Info.Tooltip(false) == first.Info.Label
            && first.Info.Tooltip(true) == first.Info.Label + Environment.NewLine + Text.T("PlatformManagerTooltip"),
            "only the selected platform adds the manager action below its description");
        var hub = new HubService(platforms: new AppPlatformCatalog([second, first]));
        var snapshot = await hub.RefreshAsync(true, default);
        check(hub.Platforms.Select(platform => platform.Info.Id).SequenceEqual(["first", "second"])
            && snapshot is { Apps.Count: 2, Documents.Count: 2, Warnings.Count: 0 }
            && snapshot.Apps.Select(app => app.PlatformId).SequenceEqual(["first", "second"])
            && snapshot.Documents.Select(item => item.App).Order(StringComparer.Ordinal).SequenceEqual(["first-app", "second-app"]),
            "platform order, application attribution and recent sources use the shared contracts");
        second.FailDetection = true;
        first.FailRecent = true;
        var partial = await hub.RefreshAsync(true, default);
        check(partial is { Apps.Count: 2, Documents.Count: 2, Warnings.Count: 1 }
            && first.RecentReads == 2 && second.RecentReads == 2,
            "independent platform failures preserve only their previous results");
        check((await first.OpenManagerAsync(default, new Progress<AppPlatformProgress>())).Message == "first",
            "the platform manager has a platform-independent result");
    }

    private static async Task CheckDocumentOpenAsync(string root, Action<bool, string> check)
    {
        string file = Path.Combine(root, "draft with spaces & notes.fixture-doc");
        string firstExe = Path.Combine(root, "open-a.exe");
        string secondExe = Path.Combine(root, "open-b.exe");
        foreach (string path in new[] { file, firstExe, secondExe }) File.WriteAllBytes(path, [1]);
        var first = new FixturePlatform("first", 0, firstExe);
        var second = new FixturePlatform("second", 1, secondExe);
        var firstApp = new DetectedApp("first-app", "First", "", [new(AppTargetKind.Executable, firstExe)], first.Info.Id);
        var secondApp = new DetectedApp("second-app", "Second", "", [new(AppTargetKind.Executable, secondExe)], second.Info.Id);
        DetectedApp[] apps = [firstApp, secondApp];
        var item = new RecentItem("draft", new Uri(file).AbsoluteUri, DateTimeOffset.UtcNow, firstApp.Key, "fixture", false);
        var started = new List<ProcessStartInfo>();
        var opened = new List<(string Handler, string Path)>();
        var firstHandler = new RegisteredDocumentHandler(firstExe.ToUpperInvariant(), null, path => opened.Add(("first", path)));
        var secondHandler = new RegisteredDocumentHandler(secondExe, null, path => opened.Add(("second", path)));
        var otherFile = new RegisteredDocumentHandler(Path.Combine(root, "other", Path.GetFileName(secondExe)), null,
            path => opened.Add(("wrong-executable", path)));
        var unqualified = new RegisteredDocumentHandler(Path.GetFileName(secondExe), null, path => opened.Add(("unqualified", path)));
        RegisteredDocumentHandler[] registrations = [otherFile, unqualified, firstHandler, secondHandler];
        var opener = new OperationService(started.Add, (path, candidates) => WindowsDocumentAssociations.Open(path, candidates, registrations));
        await opener.OpenDocumentAsync(item, second, apps);
        await opener.OpenDocumentAsync(item, first, apps);
        await opener.OpenDocumentAsync(item, first, apps);
        check(opened.SequenceEqual([("second", file), ("first", file)]) && started.Count == 0,
            "switching platform matches the registered executable by full path even for an unfamiliar format and a record from another platform");
        var windowsDefault = new List<ProcessStartInfo>();
        await new OperationService(windowsDefault.Add, (_, _) => throw new InvalidOperationException("Preferred lookup should be bypassed"))
            .OpenDocumentAsync(item, second, apps, DocumentOpeningMode.WindowsDefault);
        check(windowsDefault.Single().FileName == file && windowsDefault[0].UseShellExecute,
            "the Windows default preference opens the file without looking up handlers on the active tab");

        string newlyRegistered = Path.Combine(root, "new-registration.fixture-doc");
        string removedRegistration = Path.Combine(root, "removed-registration.fixture-doc");
        File.WriteAllBytes(newlyRegistered, [1]);
        File.WriteAllBytes(removedRegistration, [1]);
        registrations = [firstHandler];
        await opener.OpenDocumentAsync(item with { Location = removedRegistration }, second, apps);
        registrations = [firstHandler, secondHandler];
        await opener.OpenDocumentAsync(item with { Location = newlyRegistered }, second, apps);
        check(started.Single().FileName == removedRegistration && opened.Last() == ("second", newlyRegistered),
            "available handlers are discovered again on the next open and only the selected platform takes precedence");

        var missing = secondApp with { Targets = [new(AppTargetKind.Executable, Path.Combine(root, "removed-editor.exe"))] };
        started.Clear();
        await new OperationService(started.Add, (_, _) => throw new InvalidOperationException("No installed candidate"))
            .OpenDocumentAsync(item, second, [firstApp, missing]);
        check(started.Single().FileName == file && started[0].UseShellExecute, "an unavailable preferred editor falls back to the system file association");

        var package = new AppTarget(AppTargetKind.Package, "Fixture.Package!Editor");
        var packaged = secondApp with { Targets = [package, .. secondApp.Targets] };
        var packageHandler = new RegisteredDocumentHandler(null, package.Value.ToLowerInvariant(), path => opened.Add(("package", path)));
        started.Clear();
        await new OperationService(started.Add, (path, candidates) => WindowsDocumentAssociations.Open(path, candidates, [secondHandler, packageHandler]))
            .OpenDocumentAsync(item, second, [firstApp, packaged]);
        check(opened.Last() == ("package", file) && started.Count == 0, "registered package handlers match their AUMID and respect target order");
        var rejectedPackage = packageHandler with { Open = _ => throw new System.Runtime.InteropServices.COMException() };
        await new OperationService(started.Add, (path, candidates) => WindowsDocumentAssociations.Open(path, candidates, [rejectedPackage, secondHandler]))
            .OpenDocumentAsync(item, second, [firstApp, packaged]);
        check(opened.Last() == ("second", file) && started.Count == 0, "a refused package activation continues to the desktop association");

        started.Clear();
        var consulted = new List<string>();
        var rejectedExe = secondHandler with { Open = _ => throw new System.ComponentModel.Win32Exception(2) };
        var fallback = new OperationService(started.Add, (path, candidates) =>
        {
            consulted.Add(path);
            return WindowsDocumentAssociations.Open(path, candidates, path == file ? [rejectedExe] : [firstHandler]);
        });
        await fallback.OpenDocumentAsync(item, second, apps);
        string unsupported = Path.ChangeExtension(file, ".other");
        File.WriteAllBytes(unsupported, [1]);
        await fallback.OpenDocumentAsync(item with { Location = unsupported }, second, apps);
        var link = item with { Location = "https://example.com/draft.docx?token=fixture", IsCloud = true };
        await fallback.OpenDocumentAsync(link, second, apps);
        check(consulted.SequenceEqual([file, unsupported]) && started.Select(info => info.FileName).SequenceEqual([file, unsupported, link.Location]),
            "failed and unsupported launches use the system association and web links keep their original target");
    }

    private sealed class FixturePlatform(string id, int order, string executable) : IAppPlatform
    {
        public AppPlatformInfo Info { get; } = new(id, order, id);
        public bool FailDetection { get; set; }
        public bool FailRecent { get; set; }
        public int RecentReads { get; private set; }
        public bool AllowsRecentWithoutInstalledApplication(string key) => key == id;

        public Task<AppPlatformDetection> DetectApplicationsAsync(CancellationToken token)
        {
            if (FailDetection) throw new IOException("fixture detection unavailable");
            return Task.FromResult<AppPlatformDetection>(new([new(id + "-app", id, id, [new(AppTargetKind.Executable, executable)])], []));
        }

        public IEnumerable<AppPlatformRecentSource> GetRecentSources(AppSettings settings, IReadOnlyList<DetectedApp> apps, CancellationToken token)
        {
            if (apps.Count != 1 || apps[0].PlatformId != id) throw new InvalidOperationException("platform received another platform's application");
            yield return new("recent", id, (output, _, _) =>
            {
                RecentReads++;
                if (FailRecent) return false;
                output.Add(new(id, $"https://example.com/{id}.docx", DateTimeOffset.UtcNow, apps[0].Key, id, true));
                return true;
            });
        }

        public Task<AppPlatformManagerResult> OpenManagerAsync(CancellationToken token, IProgress<AppPlatformProgress> progress) =>
            Task.FromResult<AppPlatformManagerResult>(new(id));
    }
}
