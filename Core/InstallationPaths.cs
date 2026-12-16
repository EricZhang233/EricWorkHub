using Microsoft.Win32;
using System;
using System.IO;
using System.Security.Principal;
using System.Threading;

namespace EricWorkHub;

internal sealed class InstalledRelease(string directory, string id, Version version)
{
    internal string Directory { get; } = directory;
    internal string Id { get; } = id;
    internal Version Version { get; } = version;
    internal string Application => Path.Combine(Directory, "EricWorkHub.exe");
}

internal static class InstallationPaths
{
    internal const string RegistryRoot = @"Software\EricSoft\EricWorkHub";
    internal const string InstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EricWorkHub";
    internal const string UpdateKey = RegistryRoot + @"\Update";
    internal static string CacheDirectory => Path.Combine(Path.GetTempPath(), "EricSoft", "EricWorkHub");

    internal static string OwnerSid
    {
        get { using var identity = WindowsIdentity.GetCurrent(); return identity.User!.Value; }
    }

    internal static InstalledRelease? Find(string? processPath)
    {
        if (processPath == null) return null;
        using var key = Registry.CurrentUser.OpenSubKey(InstallKey);
        if (key?.GetValue("InstallLocation") is not string directory || !Path.IsPathRooted(directory)
            || key.GetValue("InstallId") is not string id || !Guid.TryParseExact(id, "N", out _)
            || !string.Equals(key.GetValue("OwnerSid") as string, OwnerSid, StringComparison.Ordinal)
            || !Version.TryParse(key.GetValue("DisplayVersion") as string, out var version))
            return null;
        directory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var installed = new InstalledRelease(directory, id, version);
        return string.Equals(processPath, installed.Application, StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(directory, "Uninstall.exe"))
            && File.Exists(Path.Combine(directory, "._install_manifest")) ? installed : null;
    }

    internal static Mutex OpenUpdateGate(out bool created) => new(false, "Global\\EricWorkHub.Installing." + OwnerSid, out created);

    internal static bool Installing(string? processPath)
    {
        using var gate = OpenUpdateGate(out bool created);
        if (created || processPath == null) return false;
        using var key = Registry.CurrentUser.OpenSubKey(InstallKey);
        return key?.GetValue("InstallLocation") is string directory &&
            string.Equals(processPath, Path.Combine(directory, "EricWorkHub.exe"), StringComparison.OrdinalIgnoreCase);
    }
}
