using Microsoft.Win32;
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
        get
        {
            lock (Gate)
            {
                try
                {
                    if (EricSoftServices.Clients.UpdateClient.IsInstalled)
                    {
                        string legacy = _token ??= Load();
                        string current = EricSoftServices.Clients.UpdateClient.ReadCredential(legacy);
                        if (legacy.Length != 0) RemoveLegacy();
                        return current;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
                {
                    LogService.Write("Config", "Shared GitHub token unavailable", ex, level: LogService.LogLevel.Warn);
                    return "";
                }
                return _token ??= Load();
            }
        }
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
                if (EricSoftServices.Clients.UpdateClient.IsInstalled)
                {
                    if (!EricSoftServices.Clients.UpdateClient.WriteCredential(value, replaceOnly)) return false;
                    RemoveLegacy();
                    LogService.Write("Config", value.Length == 0 ? "Shared GitHub token cleared" : "Shared GitHub token saved");
                    return true;
                }
                using var key = Registry.CurrentUser.CreateSubKey(ConfigService.RegistryPath);
                if (value.Length == 0) key.DeleteValue(ValueName, false);
                else key.SetValue(ValueName, Protect(value), RegistryValueKind.Binary);
                _token = value;
                LogService.Write("Config", value.Length == 0 ? "GitHub token cleared" : "GitHub token saved");
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
            {
                LogService.Write("Config", "GitHub token save failed", ex, level: LogService.LogLevel.Warn);
                return false;
            }
        }
    }

    private static void RemoveLegacy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ConfigService.RegistryPath, writable: true);
            key?.DeleteValue(ValueName, false);
            _token = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogService.Write("Config", "Legacy GitHub token cleanup deferred", ex, level: LogService.LogLevel.Warn);
        }
    }

    private static string Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ConfigService.RegistryPath);
            return key?.GetValue(ValueName) is byte[] blob ? Unprotect(blob) : "";
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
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
