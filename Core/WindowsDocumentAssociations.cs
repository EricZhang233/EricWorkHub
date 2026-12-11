using System.ComponentModel;
using System.Runtime.InteropServices;

namespace EricWorkHub;

internal sealed record RegisteredDocumentHandler(string? Executable, string? AppId, Action<string> Open)
{
    public bool Matches(AppTarget target) => target.Kind switch
    {
        AppTargetKind.Executable => Path.IsPathFullyQualified(Executable ?? "") && Path.IsPathFullyQualified(target.Value)
            && Path.GetFullPath(Executable!).Equals(Path.GetFullPath(target.Value), StringComparison.OrdinalIgnoreCase),
        AppTargetKind.Package => string.Equals(AppId, target.Value, StringComparison.OrdinalIgnoreCase),
        _ => false
    };
}

internal static class WindowsDocumentAssociations
{
    private const uint RecommendedHandlers = 1;
    private static readonly Guid DataObjectHandlerId = new("b8c0bd9f-ed24-455c-83e6-d5390c4fe8c4");
    private static readonly Guid DataObjectId = new("0000010e-0000-0000-c000-000000000046");

    public static string? Open(string path, IReadOnlyList<DetectedApp> apps)
    {
        string extension = Path.GetExtension(path);
        if (extension.Length == 0) return null;

        var nativeHandlers = new List<IAssocHandler>();
        try { return Open(path, apps, Read(extension, nativeHandlers)); }
        catch (Exception ex) when (ex is COMException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            LogService.Write("Launch", $"Windows document associations unavailable error=0x{ex.HResult:X8}", level: LogService.LogLevel.Debug);
            return null;
        }
        finally
        {
            foreach (var handler in nativeHandlers) Marshal.ReleaseComObject(handler);
        }
    }

    internal static string? Open(string path, IReadOnlyList<DetectedApp> apps, IEnumerable<RegisteredDocumentHandler> handlers)
    {
        var registered = handlers.ToArray();
        foreach (var app in apps)
        {
            var matches = app.Targets.Where(target => target.IsAvailable)
                .SelectMany(target => registered.Where(handler => handler.Matches(target))).Distinct();
            foreach (var handler in matches)
            {
                try
                {
                    handler.Open(path);
                    return app.Key;
                }
                catch (Exception ex) when (ex is COMException or Win32Exception or IOException or UnauthorizedAccessException)
                {
                    LogService.Write("Launch", $"Windows document handler unavailable app={app.Key} error=0x{ex.HResult:X8}", level: LogService.LogLevel.Debug);
                }
            }
        }
        return null;
    }

    private static IEnumerable<RegisteredDocumentHandler> Read(string extension, List<IAssocHandler> nativeHandlers)
    {
        Marshal.ThrowExceptionForHR(SHAssocEnumHandlers(extension, RecommendedHandlers, out var items));
        if (items == null) yield break;
        try
        {
            int result;
            while ((result = items.Next(1, out var handler, out uint count)) == 0 && count == 1 && handler != null)
            {
                var native = handler;
                nativeHandlers.Add(native);
                string? executable = native.GetName(out var name) == 0 ? name : null;
                string? appId = native is IObjectWithAppUserModelId identity && identity.GetAppId(out var id) == 0 ? id : null;
                if (executable != null || appId != null)
                    yield return new(executable, appId, path => Invoke(native, path));
            }
            Marshal.ThrowExceptionForHR(result);
        }
        finally { Marshal.ReleaseComObject(items); }
    }

    private static void Invoke(IAssocHandler handler, string path)
    {
        Guid shellItemId = typeof(IShellItem).GUID;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, shellItemId, out var item));
        try
        {
            Marshal.ThrowExceptionForHR(item.BindToHandler(IntPtr.Zero, DataObjectHandlerId, DataObjectId, out var data));
            try
            {
                int result = handler.Invoke(data);
                if (result != 0) throw new COMException("The registered handler did not open the document.", result);
            }
            finally { Marshal.Release(data); }
        }
        finally { Marshal.ReleaseComObject(item); }
    }

    [ComImport, Guid("973810ae-9599-4b88-9e4d-6ee98c9552da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumAssocHandlers
    {
        [PreserveSig] int Next(uint count, out IAssocHandler? handler, out uint fetched);
    }

    [ComImport, Guid("f04061ac-1659-4a3f-a954-775aa57fc083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAssocHandler
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string? name);
        [PreserveSig] int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string? name);
        [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string? path, out int index);
        [PreserveSig] int IsRecommended();
        [PreserveSig] int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string description);
        [PreserveSig] int Invoke(IntPtr dataObject);
    }

    [ComImport, Guid("36db0196-9665-46d1-9ba7-d3709eecf9ed"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectWithAppUserModelId
    {
        [PreserveSig] int SetAppId([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int GetAppId([MarshalAs(UnmanagedType.LPWStr)] out string? id);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr bindContext, in Guid handler, in Guid interfaceId, out IntPtr result);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHAssocEnumHandlers(string extension, uint filter, out IEnumAssocHandlers? handlers);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid interfaceId, out IShellItem item);
}
