using EricWorkHub;

internal static class MsOfficeRecentTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        var expected = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        string hex = expected.ToFileTime().ToString("X16");
        check(MsOfficeRecent.ParseMruTimestamp($"[F00000000][T{hex}][O00000000]*C:\\Example.docx") == expected, "Office bracketed access time is decoded");
        check(MsOfficeRecent.ParseMruTimestamp($"T{hex}*C:\\Example.docx") == expected, "legacy access time remains supported");
        check(MsOfficeRecent.ParseMruTimestamp("[TFFFFFFFFFFFFFFFF]*x") == null && MsOfficeRecent.ParseMruTimestamp("[T0000000000000000]*x") == null,
            "invalid timestamps do not become real access dates");
        check(DocumentLocation.TryParse("onenote:https://example.com/Notes.one#Page", out var note, out _) && note.StartsWith("onenote:"),
            "OneNote notebook and page links are retained");
        check(DocumentLocation.TryParse("ms-excel:ofv|u|https://example.com/report.xlsx", out _, out _)
            && DocumentLocation.Identity("ms-excel:ofv|u|https://example.com/report.xlsx") == DocumentLocation.Identity("https://example.com/report.xlsx"),
            "documented Office open URI shares its underlying document identity");
        check(!DocumentLocation.TryParse("onenote:custom:run", out _, out _), "nested unsupported notebook protocols are rejected");
        check(!DocumentLocation.TryParse("ms-excel:nft|u|https://example.com/template.xlsx|s|https://elsewhere/", out _, out _),
            "Office create and multi-argument commands are excluded from history");
        check(AppCatalog.FromExtension(".docx.exe") == null && AppCatalog.FromExtension(".ppsx") == "PowerPoint", "document types use exact extensions");
        check(MsOfficeRecent.ExtractMruLocation("[F00000000][T" + hex + "]*https://example.com/a.docx?filter=*") == "https://example.com/a.docx?filter=*",
            "MRU extraction preserves stars inside document URLs");
        check(AppCatalog.FromExtension(".TXT") == "Notepad" && AppCatalog.FromExtension(".rtf") == "Word",
            "TXT belongs to Notepad while existing rich text classification is preserved");
        var textFromWord = new RecentItem("notes", "https://example.com/notes.TXT", expected, "Word", "Office", true, RelatedApps: "Word;WordPad");
        var textFromNotepad = textFromWord with { App = "Notepad", RelatedApps = "Notepad", Source = "Windows", Timestamp = expected.AddHours(1) };
        var mergedText = Recent.Merge([textFromWord, textFromNotepad]).Single();
        check(mergedText.App == "Notepad" && mergedText.AppKeys.SequenceEqual(["Notepad"]) && mergedText.Source.Contains("Office") && mergedText.Source.Contains("Windows"),
            "cross-source TXT merging keeps both sources but removes all Word and WordPad app tags");
        check(Recent.TryCreate("https://example.com/notes.txt", "Word", "Office", expected, out var officeText) && officeText!.App == "Notepad",
            "TXT from an Office MRU is normalized before reaching the list");
        check(AppCatalog.IsDocument("https://example.com/drawing.png", "Paint") && !AppCatalog.IsDocument("https://example.com/drawing.png"),
            "Paint image history requires a Paint source rather than attributing every picture to Paint");
        foreach (var (extension, app) in new[] { (".msg", "Outlook"), (".onepkg", "OneNote"), (".accdt", "Access"), (".vssx", "Visio"), (".mpt", "Project"), (".pub", "Publisher"), (".clipchamp", "Clipchamp") })
            check(AppCatalog.FromExtension(extension) == app, "application document coverage " + app);
        check(AppCatalog.IsDocument("https://example.com/video.mp4", "Clipchamp") && !AppCatalog.IsDocument("https://example.com/video.mp4", "Word"),
            "video destinations require an actual Clipchamp source");

        string document = Path.Combine(root, "document.docx");
        File.WriteAllText(document, "isolated document fixture");
        check(WindowsRecentReader.IsWithin(document, root) && !WindowsRecentReader.IsWithin(root + "-other\\document.docx", root),
            "OneDrive attribution respects folder boundaries");
        var doc = new RecentItem("document", document, expected, "Word", "Office", false);
        check(DocumentActions.ContainingLocation(doc with { Location = "ms-word:ofe|u|https://example.com/Folder/document.docx?token=isolated" }).FileName == "https://example.com/Folder/"
            && DocumentActions.ContainingLocation(doc with { Location = "onenote:" + document }).Arguments.Contains(document),
            "Office protocol and local OneNote locations resolve to their underlying containing location");
        var legacy = new List<RecentItem>();
        string accessFile = Path.Combine(root, "database.accdb");
        File.WriteAllText(accessFile, "fixture");
        MsOfficeRecent.AddApplicationRecord(accessFile, "Access", legacy);
        MsOfficeRecent.AddApplicationRecord("https://example.com/Notebook", "OneNote", legacy);
        check(legacy.Count == 2 && legacy[0].App == "Access" && legacy[1].Location.StartsWith("onenote:"),
            "application-specific stores support Access databases and OneNote notebook destinations");
        var arguments = JumpListReader.DocumentArguments("/n \"C:\\Docs\\A B.docx\" \"https://example.com/a.pdf?token=AbC\"");
        check(arguments.Count == 2 && arguments[0] == @"C:\Docs\A B.docx", "jump-list arguments preserve quoted document paths without executing commands");
        check(JumpListReader.ReadTargets("EricWorkHub.IsolatedFixture." + Guid.NewGuid().ToString("N"), 5, default).Count == 0,
            "documented jump-list COM ABI reads an isolated empty application without touching Office history");

        var settings = new AppSettings();
        string shellRecent = Path.Combine(root, "Recent");
        Directory.CreateDirectory(shellRecent);
        File.WriteAllText(Path.Combine(shellRecent, "word.url"), "[InternetShortcut]\r\nURL=" + new Uri(document).AbsoluteUri);
        File.WriteAllText(Path.Combine(shellRecent, "outlook.url"), "[InternetShortcut]\r\nURL=https://example.com/message.msg");
        var windowsDocuments = WindowsRecentReader.Read(settings, new HashSet<string> { "Word", "OneDrive" }, default, shellRecent, [root]);
        check(windowsDocuments.Count == 1 && windowsDocuments[0].AppKeys.Contains("OneDrive") && windowsDocuments[0].TimeKind == DocumentTimeKind.Recorded,
            "Windows recent items filter uninstalled apps and retain OneDrive attribution");
        var oneDriveOnly = WindowsRecentReader.Read(settings, new HashSet<string> { "OneDrive" }, default, shellRecent, [root]);
        check(oneDriveOnly.Count == 1 && oneDriveOnly[0].App == "OneDrive" && !oneDriveOnly[0].AppKeys.Contains("Word"),
            "OneDrive fallback does not reintroduce an uninstalled editor");
        File.WriteAllText(Path.Combine(shellRecent, "notepad.url"), "[InternetShortcut]\r\nURL=https://example.com/notes.txt");
        var withNotepad = WindowsRecentReader.Read(settings, new HashSet<string> { "Word", "Notepad" }, default, shellRecent, []);
        check(withNotepad.Count == 2 && withNotepad.Single(item => item.Location.EndsWith(".txt")).App == "Notepad", "Windows recent TXT appears as Notepad when it is installed");
        check(WindowsRecentReader.Read(settings, new HashSet<string> { "Word" }, default, shellRecent, []).All(item => !item.Location.EndsWith(".txt")),
            "Windows recent TXT is filtered if Notepad is unavailable");
    }
}
