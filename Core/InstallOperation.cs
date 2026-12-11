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

    internal static string SetupArguments(InstallOperation operation) => operation switch
    {
        InstallOperation.Upgrade => "--quiet --update",
        InstallOperation.Reinstall => "--quiet --reinstall",
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
}
