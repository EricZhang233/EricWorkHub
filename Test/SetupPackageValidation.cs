using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using EricWorkHub;

internal static class SetupPackageValidation
{
    internal static void Validate(string path, string repository)
    {
        using var executable = new PEReader(File.OpenRead(path));
        ValidateNativeExecutable(executable);
        var version = FileVersionInfo.GetVersionInfo(path);
        if (version.ProductName != "EricWorkHub" || version.FileVersion != AppVersion.Version + ".0")
            throw new InvalidDataException("Incorrect setup version or product");

        IntPtr module = LoadLibraryEx(Path.GetFullPath(path), IntPtr.Zero, 2);
        if (module == IntPtr.Zero) throw new InvalidDataException("Cannot load setup resources");
        try
        {
            if (!ReadResource(module, 101).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(repository, "text.yaml"))))
                throw new InvalidDataException("Installer text resource differs from source");
            using var uninstaller = new PEReader(new MemoryStream(ReadResource(module, 102)));
            ValidateNativeExecutable(uninstaller);
        }
        finally { FreeLibrary(module); }

        using var rejected = Process.Start(new ProcessStartInfo(path, "--quiet --extract") { UseShellExecute = false })
            ?? throw new InvalidOperationException("Cannot start setup");
        if (!rejected.WaitForExit(10000))
        {
            rejected.Kill();
            throw new InvalidDataException("Setup did not reject an unsupported argument");
        }
        if (rejected.ExitCode != 1) throw new InvalidDataException("Setup accepted an unsupported argument");
        Console.WriteLine("PASS native setup: x64 installer and uninstaller, version, text and rejected extraction option");
    }

    private static void ValidateNativeExecutable(PEReader executable)
    {
        if (executable.PEHeaders.CoffHeader.Machine != Machine.Amd64 || executable.HasMetadata
            || executable.PEHeaders.PEHeader?.Subsystem != Subsystem.WindowsGui)
            throw new InvalidDataException("Expected a native x64 Windows executable");
    }

    private static byte[] ReadResource(IntPtr module, int id)
    {
        IntPtr entry = FindResource(module, (IntPtr)id, (IntPtr)10);
        if (entry == IntPtr.Zero) throw new InvalidDataException("Missing installer resource: " + id);
        uint size = SizeofResource(module, entry);
        IntPtr data = LockResource(LoadResource(module, entry));
        if (data == IntPtr.Zero || size is 0 or > 16 * 1024 * 1024) throw new InvalidDataException("Invalid installer resource: " + id);
        var bytes = new byte[size];
        Marshal.Copy(data, bytes, 0, bytes.Length);
        return bytes;
    }

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "FindResourceW")]
    private static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);

    [DllImport("kernel32.dll")]
    private static extern uint SizeofResource(IntPtr module, IntPtr entry);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr entry);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);
}
