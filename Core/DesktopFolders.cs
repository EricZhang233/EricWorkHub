using System.Runtime.InteropServices;

namespace EricWorkHub;

internal static class DesktopFolders
{
    private const uint NoPackageRedirection = 0x00010000;

    internal static string GetPath(Environment.SpecialFolder folder)
    {
        if (!Distribution.IsStoreBuild) return Environment.GetFolderPath(folder);

        Guid id = folder switch
        {
            Environment.SpecialFolder.ApplicationData => new("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D"),
            Environment.SpecialFolder.LocalApplicationData => new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091"),
            Environment.SpecialFolder.Recent => new("AE50C081-EBD2-438A-8655-8A092E34987A"),
            Environment.SpecialFolder.StartMenu => new("625B53C3-AB48-4EC1-BA1F-A1EF4146FC19"),
            _ => Guid.Empty
        };
        if (id == Guid.Empty) return Environment.GetFolderPath(folder);

        int result = SHGetKnownFolderPath(in id, NoPackageRedirection, IntPtr.Zero, out IntPtr path);
        try
        {
            if (result >= 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } resolved) return resolved;
            LogService.Write("Paths", $"Desktop known folder unavailable folder={folder} error=0x{result:X8}", level: LogService.LogLevel.Debug);
            return Environment.GetFolderPath(folder);
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);
}
