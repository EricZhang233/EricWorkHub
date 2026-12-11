using EricWorkHub;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class UpdateWorker
{
    private static int Main(string[] args) => RunAsync(args).GetAwaiter().GetResult();

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 6 || !Guid.TryParseExact(args[0], "N", out var id)
            || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0
            || !Version.TryParse(args[2], out var version) || version.Build < 0 || version.Revision >= 0
            || !long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out long size)
            || !Enum.TryParse(args[4], out InstallOperation action)
            || !UpdateTransfer.ValidDigest(args[5]) || size <= 0 || size > UpdateTransfer.SizeLimit)
            return 1;
        string digest = args[5];
        string stage = Path.Combine(Path.GetTempPath(), "eric", "ericworkhub", "update", id.ToString("N"));
        if (!string.Equals(Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(stage), StringComparison.OrdinalIgnoreCase)
            || File.GetAttributes(stage).HasFlag(FileAttributes.ReparsePoint))
            return 1;
        string installer = Path.Combine(stage, UpdateTransfer.InstallerName);
        InstalledRelease? installed = null;
        bool approved = false;
        bool downloadedHere = false;
        int result = -1;
        Mutex? gate = null;
        try
        {
            using var parent = Process.GetProcessById(pid);
            installed = InstallationPaths.Find(parent.MainModule.FileName);
            if (installed == null || !InstallOperationPolicy.CanApply(action, installed.Version, version)) return 2;
            Log($"Prepare {action} target={version} size={size}");
            using var operation = new CancellationTokenSource(TimeSpan.FromMinutes(35));
            using (var pipe = new NamedPipeClientStream(".", UpdateTransfer.PipeName(id.ToString("N")), PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                pipe.Connect(10000);
                if (!UpdateTransfer.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || server != pid) return 2;
                using var interrupt = operation.Token.Register(() => pipe.Dispose());
                using var reader = new StreamReader(pipe, Encoding.ASCII, false, 128, true);
                using var writer = new StreamWriter(pipe, Encoding.ASCII, 128, true) { AutoFlush = true };
                var control = ReadControlAsync(reader, operation);
                try
                {
                    writer.WriteLine("DOWNLOAD 0");
                    using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("EricWorkHub-Updater");
                    using (var output = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        downloadedHere = true;
                        await UpdateTransfer.DownloadAsync(client, UpdateTransfer.InstallerUri(version), version, size, digest, output,
                            percent => writer.WriteLine("DOWNLOAD " + percent.ToString(CultureInfo.InvariantCulture)), operation.Token).ConfigureAwait(false);
                    }
                    writer.WriteLine("VERIFY");
                    gate = InstallationPaths.OpenUpdateGate(out bool created);
                    if (!created) throw new IOException("Another installation is in progress");
                    using var package = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
                    ValidateInstaller(package, installer, version, size, digest);
                    writer.WriteLine("READY");
                    if (!await control.ConfigureAwait(false)) return 4;
                    operation.Token.ThrowIfCancellationRequested();
                    approved = true;

                    if (!parent.WaitForExit(60000))
                    {
                        Log("The main process did not exit");
                        return 5;
                    }
                    var current = InstallationPaths.Find(installed.Application);
                    if (current == null || current.Id != installed.Id || !InstallOperationPolicy.CanApply(action, current.Version, version))
                        throw new InvalidDataException("The registered installation changed");
                    using var setup = Process.Start(new ProcessStartInfo(installer, InstallOperationPolicy.SetupArguments(action))
                    {
                        WorkingDirectory = stage,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }) ?? throw new IOException("Cannot start EricWorkHub Setup");
                    setup.WaitForExit();
                    result = setup.ExitCode;
                }
                catch (Exception ex) when (!approved)
                {
                    try { writer.WriteLine(ex is InvalidDataException ? "ERROR VERIFY" : "ERROR UPDATE"); }
                    catch (Exception error) when (error is IOException or ObjectDisposedException) { }
                    throw;
                }
                finally
                {
                    if (!approved) operation.Cancel();
                    await control.ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) { Log($"Failure {ex.GetType().Name} {ex.HResult:X8}"); }
        finally
        {
            try { if (downloadedHere) File.Delete(installer); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"Cleanup {ex.HResult:X8}"); }
            if (approved)
            {
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(InstallationPaths.UpdateKey);
                    key.SetValue("Result", string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}", result, version, action));
                }
                catch (Exception ex) { Log($"Result registration {ex.HResult:X8}"); }
            }
            gate?.Dispose();
        }
        if (!approved || installed == null) return 6;

        try
        {
            if (File.Exists(installed.Application))
            {
                using var restarted = Process.Start(new ProcessStartInfo(installed.Application)
                {
                    WorkingDirectory = installed.Directory,
                    UseShellExecute = false
                });
            }
        }
        catch (Exception ex) { Log($"Restart {ex.GetType().Name} {ex.HResult:X8}"); }
        Log($"Finished {action} target={version} result={result}");
        return result;
    }

    private static async Task<bool> ReadControlAsync(StreamReader reader, CancellationTokenSource operation)
    {
        try { if (await reader.ReadLineAsync().ConfigureAwait(false) == "PROCEED") return true; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        if (!operation.IsCancellationRequested) operation.Cancel();
        return false;
    }

    private static void ValidateInstaller(FileStream package, string path, Version version, long size, string digest)
    {
        var metadata = FileVersionInfo.GetVersionInfo(path);
        if (package.Length != size || package.ReadByte() != 'M' || package.ReadByte() != 'Z'
            || metadata.ProductName != "EricWorkHub" || metadata.FileVersion != version + ".0")
            throw new InvalidDataException("Invalid installer identity");
        package.Position = 0;
        using var hash = SHA256.Create();
        if (!UpdateTransfer.Matches(hash.ComputeHash(package), digest)) throw new InvalidDataException("Update SHA-256 mismatch");
        package.Position = 0;
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.GetEntry("EricWorkHub.exe") == null || archive.GetEntry("EricWorkHub.dll") == null)
            throw new InvalidDataException("The installer does not contain EricWorkHub");
    }

    private static void Log(string message)
    {
        try
        {
            string directory = Path.Combine(Path.GetTempPath(), "eric", "ericworkhub", "log");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, $"updater-{Process.GetCurrentProcess().Id}.log"),
                $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}Z Updater/INFO] | {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
