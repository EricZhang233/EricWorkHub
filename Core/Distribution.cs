namespace EricWorkHub;

internal static class Distribution
{
    internal static bool IsStoreBuild { get; } =
#if ERICWORKHUB_STORE
        true;
#else
        false;
#endif
}
