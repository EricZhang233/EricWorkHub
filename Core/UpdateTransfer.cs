using Microsoft.Win32.SafeHandles;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace EricWorkHub;

internal static class UpdateTransfer
{
    internal const string Repository = "EricZhang233/EricWorkHub";
    internal const long SizeLimit = 256 * 1024 * 1024;
    internal const string WorkerName = "EricWorkHub.Update.exe";
    internal const string InstallerName = "setup.exe";

    internal static string PipeName(string id) => "EricWorkHub.Update." + id;
    internal static Uri InstallerUri(Version version) => new($"https://github.com/{Repository}/releases/download/v{version}/EricWorkHub_Setup_{version}.exe");

    internal static bool ValidDigest(string? digest)
    {
        if (digest == null || digest.Length != 71 || !digest.StartsWith("sha256:", StringComparison.Ordinal)) return false;
        for (int i = 7; i < digest.Length; i++)
            if (!Uri.IsHexDigit(digest[i])) return false;
        return true;
    }

    internal static bool ValidPackage(Uri url, Version version, long size, string digest) =>
        size > 0 && size <= SizeLimit && ValidDigest(digest) && url.IsAbsoluteUri
        && string.Equals(url.AbsoluteUri, InstallerUri(version).AbsoluteUri, StringComparison.Ordinal);

    internal static void ValidateInstaller(FileStream file, Version version, long size, string digest)
    {
        file.Position = 0;
        if (file.Length != size || file.ReadByte() != 'M' || file.ReadByte() != 'Z')
            throw new InvalidDataException("Invalid installer size or executable header");
        file.Position = 0;
        using var hash = SHA256.Create();
        if (!Matches(hash.ComputeHash(file), digest)) throw new InvalidDataException("Update SHA-256 mismatch");
        var metadata = FileVersionInfo.GetVersionInfo(file.Name);
        if (metadata.ProductName != "EricWorkHub" || metadata.FileDescription != "EricWorkHub Setup"
            || metadata.ProductVersion != version.ToString() || metadata.FileVersion != version + ".0")
            throw new InvalidDataException("Invalid EricWorkHub Setup identity");
    }

    internal static async Task DownloadAsync(HttpClient client, Uri url, Version version, long size, string digest,
        Stream destination, Action<double> progress, CancellationToken token)
    {
        if (!ValidPackage(url, version, size, digest)) throw new InvalidDataException("Invalid update package metadata");
        using var total = CancellationTokenSource.CreateLinkedTokenSource(token);
        total.CancelAfter(TimeSpan.FromMinutes(30));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
        idle.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await OpenAsync(client, url, idle.Token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != size)
            throw new InvalidDataException("Update content length differs from release metadata");
        using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var hash = SHA256.Create();
        var buffer = new byte[65536];
        long bytes = 0;
        int percentage = -1;
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            int count = await source.ReadAsync(buffer, 0, buffer.Length, idle.Token).ConfigureAwait(false);
            if (count == 0) break;
            bytes += count;
            if (bytes > size) throw new InvalidDataException("Update exceeded declared size");
            await destination.WriteAsync(buffer, 0, count, idle.Token).ConfigureAwait(false);
            hash.TransformBlock(buffer, 0, count, buffer, 0);
            int next = (int)(bytes * 100 / size);
            if (next != percentage) progress(percentage = next);
        }
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        if (bytes != size || !Matches(hash.Hash!, digest)) throw new InvalidDataException("Update size or SHA-256 mismatch");
    }

    internal static bool Matches(byte[] hash, string digest)
    {
        if (!ValidDigest(digest) || hash.Length != 32) return false;
        int difference = 0;
        for (int i = 0; i < hash.Length; i++)
            difference |= hash[i] ^ (Uri.FromHex(digest[7 + 2 * i]) * 16 + Uri.FromHex(digest[8 + 2 * i]));
        return difference == 0;
    }

    private static async Task<HttpResponseMessage> OpenAsync(HttpClient client, Uri url, CancellationToken token)
    {
        for (int redirect = 0; redirect <= 3; redirect++)
        {
            var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) response.EnsureSuccessStatusCode();
                if (response.Headers.Location is not { IsAbsoluteUri: true } location
                    || location.Scheme != Uri.UriSchemeHttps || !location.IsDefaultPort || location.UserInfo.Length != 0
                    || location.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("Untrusted update redirect");
                url = location;
            }
        }
        throw new InvalidDataException("Too many update redirects");
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
