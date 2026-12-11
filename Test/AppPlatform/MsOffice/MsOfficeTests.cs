using EricWorkHub;
using System.Text.RegularExpressions;

internal sealed class MsOfficeTests : IPlatformRegression
{
    public async Task RunAsync(string root, Action<bool, string> check)
    {
        check(AppPlatformCatalog.Default.Platforms.Any(platform => platform is MsOffice), "the Microsoft Office source registers its own platform");
        check(Text.T("AppsTabMsOffice") == "MsOffice"
            && Text.TryGet(Text.ChineseLanguage, "AppDescription_Word", out var officeChinese) && officeChinese == "文字处理工具"
            && Text.TryGet(Text.EnglishLanguage, "AppDescription_Word", out var officeEnglish) && officeEnglish == "Word processing",
            "the host resolves Microsoft Office text from its platform");
        foreach (var app in AppCatalog.Definitions)
        {
            string key = "AppDescription_" + app.Key;
            if (!Text.TryGet(Text.ChineseLanguage, key, out _) || !Text.TryGet(Text.EnglishLanguage, key, out _))
                throw new InvalidOperationException("Missing bilingual application description: " + app.Key);
        }

        string fixture = Path.Combine(root, "msoffice");
        Directory.CreateDirectory(fixture);
        await OfficeManagerTests.RunAsync(fixture, check);
        CheckApps(fixture, check);
        MsOfficeRecentTests.Run(fixture, check);
        EdgeHistoryTests.Run(fixture, check);
    }

    public Task? RunDiagnostic(string[] args) => args switch
    {
        ["--diagnose-icons", var directory] => IconDiagnostics.RunAsync(directory),
        ["--probe-office-manager", var directory] => OfficeManagerProbe.RunAsync(directory),
        _ => null
    };

    public void CheckBuild(string repository, IReadOnlySet<string> resources, Action<bool, string> check) =>
        check(!resources.Any(name => name.StartsWith("Assets.Office.", StringComparison.Ordinal))
            && !Directory.Exists(Path.Combine(repository, "Assets", "Office")), "Office icon assets and embedded image resources are removed");

    public void CheckLogs(string contents, Action<bool, string> check) =>
        check(contents.Contains("History busy; background retry scheduled") && !Regex.IsMatch(contents, @"Edge/WARN[^\r\n]*database is locked"),
            "expected database locks are logged without warning-level errors");

    private static void CheckApps(string root, Action<bool, string> check)
    {
        check(AppCatalog.Definitions.Take(4).Select(app => app.Name).SequenceEqual(["Notepad", "Paint", "WordPad", "Word"]),
            "Windows editors use English names and appear before Word in the requested order");
        string executable = Path.Combine(root, "fixture.exe");
        string emptyAlias = Path.Combine(root, "olk.exe");
        File.WriteAllText(executable, "non-executable existence fixture");
        File.WriteAllBytes(emptyAlias, []);
        var aliasFirst = new OfficeAppDefinition("Word", "Word", [], [emptyAlias, executable], []);
        check(new OfficeDetector().Detect(aliasFirst, default) == executable, "an empty alias cannot shadow a valid application executable");
        var missingWordPad = AppCatalog.Definitions.Single(app => app.Key == "WordPad") with
        {
            ExeNames = [], ExtraPaths = [Path.Combine(root, "missing-wordpad.exe")]
        };
        check(new OfficeDetector().Detect(missingWordPad, default) == null, "WordPad is optional and no executable is fabricated when it is missing");
        var executableTarget = new AppTarget(AppTargetKind.Executable, executable);
        var packageTarget = new AppTarget(AppTargetKind.Package, "Fixture.Package!App");
        var notepad = AppCatalog.Definitions.Single(app => app.Key == "Notepad").ToDetectedApp(executable, packageTarget.Value);
        var word = AppCatalog.Definitions.Single(app => app.Key == "Word").ToDetectedApp(executable, packageTarget.Value);
        check(notepad.Targets.SequenceEqual([packageTarget, executableTarget]) && word.Targets.SequenceEqual([executableTarget, packageTarget])
            && word.Description == Text.T("AppDescription_Word"), "the Office adapter supplies application copy and launch ordering");
    }
}
