using System;

namespace EricWorkHub;

internal enum InstallOperation { Upgrade, Reinstall }

internal static class InstallOperationPolicy
{
    internal static bool CanApply(InstallOperation operation, Version current, Version target) => operation switch
    {
        InstallOperation.Upgrade => target > current,
        InstallOperation.Reinstall => target == current,
        _ => false
    };

    internal static string SetupArguments(InstallOperation operation, string directory, string digest)
    {
        string action = operation switch
        {
            InstallOperation.Upgrade => "--update",
            InstallOperation.Reinstall => "--repair",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        return $"--quiet {action} --in-use close --directory \"{directory}\" --sha256 {digest}";
    }
}
