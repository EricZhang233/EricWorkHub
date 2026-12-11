internal interface IPlatformRegression
{
    Task RunAsync(string root, Action<bool, string> check);
    Task? RunDiagnostic(string[] args) => null;
    void CheckBuild(string repository, IReadOnlySet<string> resources, Action<bool, string> check) { }
    void CheckLogs(string contents, Action<bool, string> check) { }
}

internal static class PlatformRegression
{
    public static IReadOnlyList<IPlatformRegression> Suites { get; } = typeof(IPlatformRegression).Assembly.DefinedTypes
        .Where(type => !type.IsAbstract && typeof(IPlatformRegression).IsAssignableFrom(type))
        .OrderBy(type => type.FullName, StringComparer.Ordinal)
        .Select(type => (IPlatformRegression)Activator.CreateInstance(type, nonPublic: true)!)
        .ToArray();
}

internal sealed class ReportProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
