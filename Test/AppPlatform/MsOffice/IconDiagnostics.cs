using EricWorkHub;
using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json;
using Windows.Management.Deployment;

internal static class IconDiagnostics
{
    public static async Task RunAsync(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        ConfigService.CachePathOverride = Path.Combine(directory, "cache");
        try
        {
            var definition = AppCatalog.Definitions.Single(app => app.Key == "Outlook");
            string? detected = new OfficeDetector().Detect(definition, default);
            string? classic = new OfficeDetector().Detect(definition with { ExtraPaths = [] }, default);
            string alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "olk.exe");
            string? packageId = null;
            foreach (var package in new PackageManager().FindPackagesForUser(string.Empty))
            {
                if (!definition.PackageNames.Contains(package.Id.Name) || !package.Status.VerifyIsOK()) continue;
                var entries = await package.GetAppListEntriesAsync();
                if (entries.Count > 0) { packageId = entries[0].AppUserModelId; break; }
            }
            foreach (var sample in new (string Name, string? Executable, string? AppUserModelId)[]
            {
                ("detected", detected, packageId),
                ("alias", alias, null),
                ("alias-with-package", alias, packageId),
                ("classic", classic, null),
                ("package", null, packageId)
            })
            {
                var app = definition.ToDetectedApp(sample.Executable, sample.AppUserModelId);
                byte[]? png = await Task.Run(() => SystemIconReader.ForApplication(app));
                if (png == null)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { sample.Name, sample.Executable, sample.AppUserModelId, Found = false }));
                    continue;
                }
                string path = Path.Combine(directory, sample.Name + ".png");
                File.WriteAllBytes(path, png);
                using var stream = new MemoryStream(png);
                using var bitmap = new Bitmap(stream);
                int visiblePixels = 0;
                for (int y = 0; y < bitmap.Height; y++)
                for (int x = 0; x < bitmap.Width; x++)
                    if (bitmap.GetPixel(x, y).A > 0) visiblePixels++;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    sample.Name, sample.Executable, sample.AppUserModelId,
                    FileBytes = AppAvailability.ExecutableExists(sample.Executable) ? new FileInfo(sample.Executable!).Length : (long?)null,
                    bitmap.Width, bitmap.Height, VisiblePixels = visiblePixels, PngBytes = png.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(png)), Image = path
                }));
            }
        }
        finally { LogService.FlushAndStop(); }
    }
}
