using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace EricWorkHub;

internal static class GitHubCredentials
{
    private const string ValueName = "GitHubToken";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("EricWorkHub.GitHubToken.v1");
    private static readonly object Gate = new();
    private static string? _token;

    internal static string Token
    {
        get { lock (Gate) return _token ??= Load(); }
    }

    internal static bool IsValid(string value) => value.Length <= 512
        && value.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-") < 0;

    internal static bool TrySave(string value, string? replaceOnly = null)
    {
        if (!IsValid(value)) return false;
        lock (Gate)
        {
            if (replaceOnly != null && Token != replaceOnly) return false;
            try
            {
                if (Distribution.IsStoreBuild)
                {
                    var settings = ConfigService.PackageSettings;
                    if (value.Length == 0) settings.Remove(ValueName);
                    else settings[ValueName] = Convert.ToBase64String(Protect(value));
                }
                else
                {
                    using var key = Registry.CurrentUser.CreateSubKey(ConfigService.RegistryPath);
                    if (value.Length == 0) key.DeleteValue(ValueName, false);
                    else key.SetValue(ValueName, Protect(value), RegistryValueKind.Binary);
                }
                _token = value;
                LogService.Write("Config", value.Length == 0 ? "GitHub token cleared" : "GitHub token saved");
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException)
            {
                LogService.Write("Config", "GitHub token save failed", ex, level: LogService.LogLevel.Warn);
                return false;
            }
        }
    }

    private static string Load()
    {
        try
        {
            if (Distribution.IsStoreBuild)
                return ConfigService.PackageSettings.TryGetValue(ValueName, out object? value) && value is string encoded
                    ? Unprotect(Convert.FromBase64String(encoded)) : "";
            using var key = Registry.CurrentUser.OpenSubKey(ConfigService.RegistryPath);
            return key?.GetValue(ValueName) is byte[] blob ? Unprotect(blob) : "";
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException)
        {
            LogService.Write("Config", "Stored GitHub token unavailable", ex, level: LogService.LogLevel.Warn);
            return "";
        }
    }

    internal static byte[] Protect(string value)
    {
        byte[] data = Encoding.UTF8.GetBytes(value);
        try { return ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static string Unprotect(byte[] blob)
    {
        byte[] data = ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(data); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
