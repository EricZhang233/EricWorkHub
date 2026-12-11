using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace EricWorkHub;

internal static class SystemIconReader
{
    private const uint DefaultIconAssociation = 15;
    private const uint IgnoreUnknownAssociation = 0x400;
    public static byte[]? ForApplication(DetectedApp app) => WithCom(() =>
    {
        for (int index = 0; index < app.Targets.Count; index++)
        {
            var target = app.Targets[index];
            if (!target.IsAvailable) continue;
            if (target.Kind == AppTargetKind.Package && ReadImage("shell:AppsFolder\\" + target.Value) is { } packaged)
                return Selected(app.Key, "package", packaged);
            if (target.Kind == AppTargetKind.Executable && (ReadImage(target.Value) ?? ReadFileIcon(target.Value, false)) is { } executable)
                return Selected(app.Key, index == 0 ? "executable" : "executable-fallback", executable);
        }
        LogService.Write("Icon", $"Application icon has no usable source app={app.Key}", level: LogService.LogLevel.Debug);
        return null;
    });

    private static byte[] Selected(string app, string source, byte[] bytes)
    {
        LogService.Write("Icon", $"Application icon loaded app={app} source={source} bytes={bytes.Length}", level: LogService.LogLevel.Debug);
        return bytes;
    }

    public static byte[]? ForExtension(string extension) => WithCom(() =>
        (extension.Length == 0 ? null : ReadRegisteredFileTypeIcon(extension)) ?? ReadFileIcon("document" + extension, true));

    public static byte[]? ForSpecificExtension(string extension) => WithCom(() =>
        ReadRegisteredFileTypeIcon(extension) ?? ReadSpecificShellFileTypeIcon(extension));

    private static byte[]? ReadSpecificShellFileTypeIcon(string extension)
    {
        const uint useAttributesAndImageIndex = 0x4010;
        var generic = new ShellFileInfo();
        var typed = new ShellFileInfo();
        uint size = (uint)Marshal.SizeOf<ShellFileInfo>();
        string name = "document" + extension;
        if (SHGetFileInfo("document", 0x80, ref generic, size, useAttributesAndImageIndex) == IntPtr.Zero
            || SHGetFileInfo(name, 0x80, ref typed, size, useAttributesAndImageIndex) == IntPtr.Zero
            || generic.IconIndex == typed.IconIndex) return null;
        return ReadFileIcon(name, true);
    }

    private static byte[]? ReadRegisteredFileTypeIcon(string extension)
    {
        uint length = 0;
        _ = AssocQueryStringW(IgnoreUnknownAssociation, DefaultIconAssociation, extension, null, null, ref length);
        if (length is 0 or > 32768) return null;
        var iconLocation = new StringBuilder((int)length);
        if (AssocQueryStringW(IgnoreUnknownAssociation, DefaultIconAssociation, extension, null, iconLocation, ref length) != 0) return null;

        string resource = Environment.ExpandEnvironmentVariables(iconLocation.ToString()).Trim();
        int index = 0;
        int separator = resource.LastIndexOf(',');
        if (separator >= 0 && int.TryParse(resource.AsSpan(separator + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            resource = resource[..separator];
            index = parsed;
        }
        resource = resource.Trim().TrimStart('@').Trim('"');
        if (!Path.IsPathFullyQualified(resource) || DocumentLocation.IsNetwork(resource)) return null;

        int result = SHDefExtractIconW(resource, index, 0, out var icon, IntPtr.Zero, 48);
        try { return result == 0 && icon != IntPtr.Zero ? EncodeIcon(icon) : null; }
        finally { if (icon != IntPtr.Zero) DestroyIcon(icon); }
    }

    private static byte[]? WithCom(Func<byte[]?> read)
    {
        int initialized = CoInitializeEx(IntPtr.Zero, 0);
        try
        {
            if (initialized < 0 && initialized != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(initialized);
            return read();
        }
        catch (Exception ex) { LogService.Write("Icon", "System icon unavailable", ex, level: LogService.LogLevel.Debug); return null; }
        finally { if (initialized >= 0) CoUninitialize(); }
    }

    private static byte[]? ReadImage(string target)
    {
        IShellItemImageFactory? factory = null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            Guid id = typeof(IShellItemImageFactory).GUID;
            int result = SHCreateItemFromParsingName(target, IntPtr.Zero, ref id, out factory);
            if (result < 0 || factory == null)
            {
                LogService.Write("Icon", $"Shell image source lookup failed hr=0x{result:X8}", level: LogService.LogLevel.Debug);
                return null;
            }
            result = factory.GetImage(new(64, 64), 0x4, out bitmap);
            if (result < 0 || bitmap == IntPtr.Zero)
            {
                LogService.Write("Icon", $"Shell image extraction failed hr=0x{result:X8}", level: LogService.LogLevel.Debug);
                return null;
            }
            using var image = CopyBitmap(bitmap);
            return Encode(image);
        }
        catch (Exception ex) { LogService.Write("Icon", "Shell application image unavailable", ex, level: LogService.LogLevel.Debug); return null; }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (factory != null && Marshal.IsComObject(factory)) Marshal.ReleaseComObject(factory);
        }
    }

    private static Bitmap CopyBitmap(IntPtr bitmap)
    {
        if (GetObject(bitmap, Marshal.SizeOf<NativeBitmap>(), out var info) != 0 && info.BitsPixel == 32 && info.Bits != IntPtr.Zero)
        {
            using var source = new Bitmap(info.Width, info.Height, info.WidthBytes, PixelFormat.Format32bppArgb, info.Bits);
            var copy = new Bitmap(source);
            copy.RotateFlip(RotateFlipType.RotateNoneFlipY);
            return copy;
        }
        return Bitmap.FromHbitmap(bitmap);
    }

    private static byte[]? ReadFileIcon(string target, bool fileType)
    {
        var info = new ShellFileInfo();
        try
        {
            if (SHGetFileInfo(target, fileType ? 0x80u : 0u, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100u | (fileType ? 0x10u : 0u)) == IntPtr.Zero || info.Icon == IntPtr.Zero) return null;
            return EncodeIcon(info.Icon);
        }
        finally { if (info.Icon != IntPtr.Zero) DestroyIcon(info.Icon); }
    }

    private static byte[] EncodeIcon(IntPtr handle)
    {
        using var icon = Icon.FromHandle(handle);
        using var bitmap = icon.ToBitmap();
        return Encode(bitmap);
    }

    private static byte[] Encode(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, uint flags, out IntPtr bitmap);
    }
    [StructLayout(LayoutKind.Sequential)] private readonly record struct NativeSize(int Width, int Height);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public IntPtr Bits;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string name, IntPtr bindingContext, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? item);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint value, string association, string? extra, StringBuilder? result, ref uint length);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHDefExtractIconW(string path, int index, uint flags, out IntPtr largeIcon, IntPtr smallIcon, uint iconSize);
    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] private static extern int GetObject(IntPtr value, int size, out NativeBitmap bitmap);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(IntPtr icon);
}
