using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace EricWorkHub;

internal static class WindowsRecentLinks
{
    public static IEnumerable<(string Target, DateTimeOffset RecordedAt)> Read(AppSettings settings, CancellationToken token, string? directory = null)
    {
        directory ??= Environment.GetFolderPath(Environment.SpecialFolder.Recent);
        if (!SourcePath.Exists(directory, true)) yield break;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-settings.CacheMaxAgeDays);
        var options = new EnumerationOptions { IgnoreInaccessible = false, RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint };
        var links = Directory.EnumerateFiles(directory, "*", options).Where(path => path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
            .Select(path => (Path: path, Time: new DateTimeOffset(File.GetLastWriteTimeUtc(path))))
            .Where(link => link.Time >= cutoff).OrderByDescending(link => link.Time).Take(settings.MaxCacheItems);
        foreach (var link in links)
        {
            token.ThrowIfCancellationRequested();
            if (ShortcutReader.Read(link.Path) is { } target) yield return (target, link.Time);
        }
    }
}

internal static class ShellProperties
{
    public static string? AppId(string path)
    {
        var key = new PropertyKey(new("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3"), 5);
        Guid iid = typeof(IPropertyStore).GUID;
        IPropertyStore? store = null;
        try
        {
            Marshal.ThrowExceptionForHR(SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, ref iid, out store));
            store.GetValue(ref key, out var value);
            try
            {
                if (value.Type == 31) return Marshal.PtrToStringUni(value.Pointer);
                if (value.Type == 8) return Marshal.PtrToStringBSTR(value.Pointer);
                return null;
            }
            finally { PropVariantClear(ref value); }
        }
        finally { if (store != null) Marshal.FinalReleaseComObject(store); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bind, uint flags, ref Guid iid, out IPropertyStore store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey(Guid format, uint id) { public Guid Format = format; public uint Id = id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
    }
}

internal static class ShortcutReader
{
    public static string? Read(string path)
    {
        try
        {
            if (path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return File.ReadLines(path, Encoding.GetEncoding(0)).Select(line => line.Trim())
                    .FirstOrDefault(line => line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))?[4..].Trim();
            }
            object? instance = null;
            try
            {
                instance = new ShellLink();
                ((IPersistFile)instance).Load(path, 0);
                var builder = new StringBuilder(32768);
                ((IShellLinkW)instance).GetPath(builder, builder.Capacity, out _, 4);
                return builder.Length > 0 ? Environment.ExpandEnvironmentVariables(builder.ToString()) : null;
            }
            finally { if (instance != null && Marshal.IsComObject(instance)) Marshal.FinalReleaseComObject(instance); }
        }
        catch (Exception ex)
        {
            LogService.Write("Recent", "Shortcut skipped", ex, level: LogService.LogLevel.Debug);
            return null;
        }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int count, out FindData data, uint flags);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
    }
}
