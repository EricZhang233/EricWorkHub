using EricWorkHub;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

internal static class EdgeHistoryTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        var policy = new AppSettings();
        check(!EdgeHistoryReader.IsProfileName("../escape"), "browser profile traversal is rejected");
        string browser = Path.Combine(root, "Edge 历史");
        Directory.CreateDirectory(Path.Combine(browser, "Default"));
        Directory.CreateDirectory(Path.Combine(browser, "Profile 1"));
        Directory.CreateDirectory(Path.Combine(browser, "System Profile"));
        string dbPath = Path.Combine(browser, "Default", "History");
        using (var database = new EdgeHistoryTestDatabase(dbPath))
        {
            database.Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE urls(url TEXT, title TEXT, last_visit_time INTEGER);");
            static string SqlLiteral(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
            void Add(string url, string title, DateTimeOffset when)
            {
                database.Execute(FormattableString.Invariant($"INSERT INTO urls VALUES ({SqlLiteral(url)}, {SqlLiteral(title)}, {when.ToFileTime() / 10})"));
            }
            const string walTitle = "Edge 的 WAL 报告 'PDF'";
            Add("https://example.com/Live.pdf#page=2", walTitle, DateTimeOffset.UtcNow);
            Add("https://example.com/old.pdf", "too old", DateTimeOffset.UtcNow.AddDays(-100));
            Add("https://example.com/not.pdf.exe?x=.pdf", "not PDF", DateTimeOffset.UtcNow);
            Add("custom:unsafe.pdf", "invalid scheme", DateTimeOffset.UtcNow);
            Add(new Uri(Path.Combine(root, "deleted-local.pdf")).AbsoluteUri, "deleted local PDF", DateTimeOffset.UtcNow);
            static byte[] DatabaseHash(string path)
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return SHA256.HashData(file);
            }
            byte[] before = DatabaseHash(dbPath);
            string walPath = dbPath + "-wal";
            byte[] walBefore = DatabaseHash(walPath);
            var reader = new EdgeHistoryReader(browser);
            var warnings = new List<string>();
            using var historyCancellation = new CancellationTokenSource();
            var pdfs = reader.Read(policy, warnings, historyCancellation.Token);
            check(pdfs.Count == 1 && pdfs[0].Title == walTitle, "read-only Edge query opens Unicode paths and sees committed WAL rows with Unicode titles");
            var edgeSource = new MsOffice(reader).GetRecentSources(policy, [], default).Where(source => source.Key == "edge");
            var globalEdge = Recent.GetItems(policy, new HashSet<string>(), edgeSource, default);
            check(globalEdge.Items.SingleOrDefault() is { App: "PDF", Title: walTitle } item && item.Source == Text.T("SourceEdge"),
                "a PDF visited only in Edge reaches the global list even with no installed Office apps");
            check(before.SequenceEqual(DatabaseHash(dbPath)) && walBefore.SequenceEqual(DatabaseHash(walPath)),
                "Edge query does not modify the source database or its WAL");
            check(warnings.Count == 0 && reader.GetProfiles().SequenceEqual(new[] { "Default", "Profile 1" }), "Edge profile discovery excludes system profiles");
            check(reader.Read(policy, warnings, default).Count == 1, "unchanged history reuses cached results");
            Add("https://example.com/new.pdf?token=AbC", "new row", DateTimeOffset.UtcNow.AddSeconds(1));
            check(reader.Read(policy, warnings, default).Count == 2, "WAL changes invalidate the history cache");
            check(reader.Read(policy, warnings, default, ["Profile 1"]).Count == 0, "profile selection does not leak other profiles' records");
            reader.Clear();
        }
        check(Directory.GetFiles(root, "EdgeHistory_*.db", SearchOption.AllDirectories).Length == 0, "no complete browser database copies are created");
        string absentDatabase = Path.Combine(root, "missing-history");
        try { EdgeHistoryReader.ReadDatabase(absentDatabase, 90, 50, default); throw new InvalidOperationException("missing history was opened"); }
        catch (IOException) { check(!File.Exists(absentDatabase), "read-only queries never create a missing database"); }
        try { EdgeHistoryReader.ReadDatabase(dbPath, 90, 50, new CancellationToken(true)); throw new InvalidOperationException("cancelled history was opened"); }
        catch (OperationCanceledException) { check(true, "a cancelled history query stops before opening the database"); }
        string badProfile = Path.Combine(browser, "Profile 1", "History");
        string[] profileOne = ["Profile 1"];
        var profileOneReader = new EdgeHistoryReader(browser);
        var emptyWarnings = new List<string>();
        check(profileOneReader.Read(policy, emptyWarnings, default, profileOne).Count == 0 && emptyWarnings.Count == 0 && !profileOneReader.LastReadFailed,
            "a profile without a History file is a normal empty result");
        using (var database = new EdgeHistoryTestDatabase(badProfile))
        {
            database.Execute("PRAGMA user_version=1");
            check(profileOneReader.Read(policy, emptyWarnings, default, profileOne).Count == 0 && emptyWarnings.Count == 0 && !profileOneReader.LastReadFailed,
                "an initialized SQLite profile without a urls table is not an error");
            database.Execute("CREATE TABLE urls(url TEXT, title TEXT, last_visit_time INTEGER); INSERT INTO urls VALUES ('https://example.com/index.html', 'not PDF', 0)");
            profileOneReader.Clear();
            check(profileOneReader.Read(policy, emptyWarnings, default, profileOne).Count == 0 && emptyWarnings.Count == 0 && !profileOneReader.LastReadFailed,
                "a valid history with no PDF visits produces no warning");
        }
        profileOneReader.Clear();
        using (var database = new EdgeHistoryTestDatabase(badProfile))
        {
            long now = DateTimeOffset.UtcNow.ToFileTime() / 10;
            database.Execute(FormattableString.Invariant($"INSERT INTO urls VALUES ('https://example.com/cached.pdf', 'cached', {now})"));
            long clock = 0;
            var busyReader = new EdgeHistoryReader(browser, () => clock);
            var warnings = new List<string>();
            check(busyReader.Read(policy, warnings, default, profileOne).Count == 1, "busy-history fixture first establishes a successful cached result");
            database.Execute(FormattableString.Invariant($"INSERT INTO urls VALUES ('https://example.com/later.pdf', 'later', {now + 1}); BEGIN EXCLUSIVE"));
            var retryPolicy = policy with { CacheMaxAgeDays = 89 };
            check(busyReader.Read(retryPolicy, warnings, default, profileOne).Count == 1 && warnings.Count == 0 && busyReader.LastReadFailed,
                "an exclusively locked history preserves cached PDFs and schedules a quiet retry");
            database.Execute("COMMIT");
            check(busyReader.Read(retryPolicy, warnings, default, profileOne).Count == 1 && warnings.Count == 0, "backoff prevents immediate repeated history access after a lock");
            clock += 15_001;
            check(busyReader.Read(retryPolicy, warnings, default, profileOne).Count == 2 && warnings.Count == 0 && !busyReader.LastReadFailed,
                "background retry recovers after the history lock is released");
        }
        string corruptBrowser = Path.Combine(root, "corrupt-edge");
        Directory.CreateDirectory(Path.Combine(corruptBrowser, "Default"));
        File.WriteAllText(Path.Combine(corruptBrowser, "Default", "History"), "not a sqlite database");
        var edgeSources = new MsOffice(new EdgeHistoryReader(corruptBrowser)).GetRecentSources(policy, [], default).Where(source => source.Key == "edge");
        var failedSource = Recent.GetItems(policy, new HashSet<string>(), edgeSources, default);
        check(failedSource.AllSourcesFailed && failedSource.Warnings.Count > 0, "complete source failure is distinguished from a legitimate empty list");
    }

    private sealed class EdgeHistoryTestDatabase : IDisposable
    {
        private const string SystemSqlite = "winsqlite3.dll";
        private const int OpenReadWrite = 2, OpenCreate = 4;
        private IntPtr _database;

        public EdgeHistoryTestDatabase(string path)
        {
            int code = sqlite3_open_v2(path, out _database, OpenReadWrite | OpenCreate, IntPtr.Zero);
            try { Check(code); }
            catch { Dispose(); throw; }
        }

        public void Execute(string sql) => Check(sqlite3_exec(_database, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));

        private void Check(int code)
        {
            if (code == 0) return;
            string? detail = _database == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(sqlite3_errmsg(_database));
            throw new InvalidOperationException($"Could not prepare the Edge history fixture ({code}): {detail}");
        }

        public void Dispose()
        {
            if (_database == IntPtr.Zero) return;
            sqlite3_close_v2(_database);
            _database = IntPtr.Zero;
        }

        [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database, int flags, IntPtr vfs);
        [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_close_v2(IntPtr database);
        [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr sqlite3_errmsg(IntPtr database);
        [DllImport(SystemSqlite, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr state, IntPtr error);
    }
}
