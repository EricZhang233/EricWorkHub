using System.Diagnostics;

namespace EricWorkHub;

internal enum FileAvailability { Available, Network, Missing }

internal static class DocumentLocation
{
    public static bool TryParse(string location, out string target, out bool isCloud)
    {
        var resolved = Resolve(location);
        target = resolved?.Target ?? string.Empty;
        isCloud = resolved?.IsCloud ?? false;
        return resolved != null;
    }

    internal static ResolvedDocumentLocation? Resolve(string location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        location = location.Trim();
        return ParseResource(location) ?? AppPlatformCatalog.Default.ParseDocumentLocation(location);
    }

    internal static ResolvedDocumentLocation? ParseResource(string location)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri)) return null;
        if (uri.IsFile) return Path.IsPathFullyQualified(uri.LocalPath) ? new(uri.LocalPath, uri, false) : null;
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ? new(uri.AbsoluteUri, uri, true) : null;
    }

    public static string Identity(string location)
    {
        var resolved = Resolve(location) ?? throw new ArgumentException("Unsupported document location");
        var uri = resolved.Resource;
        string identity = uri.IsFile
            ? "file:" + Path.GetFullPath(uri.LocalPath).Replace('/', '\\').TrimEnd('\\').ToUpperInvariant()
            : uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped);
        return resolved.IdentityPrefix + identity;
    }

    public static bool IsNetwork(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try { return new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network; }
        catch (ArgumentException) { return false; }
        catch (IOException) { return true; }
    }

    public static FileAvailability Availability(string path, bool allowDirectory = false)
    {
        if (IsNetwork(path)) return FileAvailability.Network;
        try { return (File.GetAttributes(path) & FileAttributes.Directory) == 0 || allowDirectory ? FileAvailability.Available : FileAvailability.Missing; }
        catch (FileNotFoundException) { return FileAvailability.Missing; }
        catch (DirectoryNotFoundException) { return FileAvailability.Missing; }
        catch (UnauthorizedAccessException) { return FileAvailability.Network; }
        catch (IOException) { return FileAvailability.Network; }
    }

    public static string Extension(string location) => Path.GetExtension(ResourceUri(location).LocalPath).ToLowerInvariant();

    public static string Title(string location)
    {
        var resolved = Resolve(location);
        if (resolved == null) return location;
        var uri = resolved.Resource;
        string path = resolved.IsCloud ? Uri.UnescapeDataString(uri.AbsolutePath) : resolved.Target;
        return string.IsNullOrWhiteSpace(Path.GetFileName(path)) ? uri.Host : Path.GetFileName(path);
    }

    public static string Display(string location)
    {
        var uri = ResourceUri(location);
        return uri.IsFile ? uri.LocalPath : uri.GetLeftPart(UriPartial.Path);
    }

    private static Uri ResourceUri(string location) => Resolve(location)?.Resource ?? throw new ArgumentException("Unsupported document location");
}

internal sealed record DocumentMenu(string CopyText, bool IsLink, bool IsWeb);

internal static class DocumentActions
{
    public static DocumentMenu Menu(RecentItem item)
    {
        var location = Resolve(item);
        return new(location.Target, location.IsCloud, !location.Resource.IsFile);
    }

    public static ProcessStartInfo ContainingLocation(RecentItem item)
    {
        var uri = Resolve(item).Resource;
        if (!uri.IsFile) return new(new Uri(uri, ".").AbsoluteUri) { UseShellExecute = true };
        string path = uri.LocalPath;
        if (path.Contains('"')) throw new ArgumentException(Text.T("UnsupportedDocument"));
        return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            UseShellExecute = true,
            Arguments = "/select,\"" + path + "\""
        };
    }

    private static ResolvedDocumentLocation Resolve(RecentItem item) =>
        DocumentLocation.Resolve(item.Location) ?? throw new ArgumentException(Text.T("UnsupportedDocument"));
}

internal static class SourcePath
{
    public static bool Exists(string path, bool directory)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { return ((File.GetAttributes(path) & FileAttributes.Directory) != 0) == directory; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
