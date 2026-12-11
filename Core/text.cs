using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using YamlDotNet.Serialization;

namespace EricWorkHub;

public static class Text
{
    internal const string ChineseLanguage = "Zh-CN", EnglishLanguage = "EN";
    private static readonly Lazy<IReadOnlyDictionary<string, Dictionary<string, string>>> Strings = new(Load);

    public static string CurrentLanguage => DetectSystemLanguage(CultureInfo.CurrentUICulture);

    internal static string DetectSystemLanguage(CultureInfo culture) =>
        culture.TwoLetterISOLanguageName == "zh" ? ChineseLanguage : EnglishLanguage;

    public static string T(string key) => TryGet(key, out var value)
        ? value : throw new KeyNotFoundException($"Missing text resource: {key}");
    public static string F(string key, params object[] arguments) => string.Format(CultureInfo.CurrentCulture, T(key), arguments);

    internal static bool TryGet(string key, [NotNullWhen(true)] out string? value)
    {
        string language = CurrentLanguage;
        return TryGet(language, key, out value) || (language != EnglishLanguage && TryGet(EnglishLanguage, key, out value));
    }

    internal static bool TryGet(string language, string key, [NotNullWhen(true)] out string? value) =>
        (Strings.Value.TryGetValue(language, out var strings) && strings.TryGetValue(key, out value))
            || AppPlatformCatalog.Default.TryGetText(language, key, out value);

    internal static IReadOnlyDictionary<string, Dictionary<string, string>> ReadYaml(string yaml)
    {
        using var reader = new StringReader(yaml);
        return ReadYaml(reader);
    }

    private static IReadOnlyDictionary<string, Dictionary<string, string>> Load()
    {
        using var stream = typeof(Text).Assembly.GetManifestResourceStream("EricWorkHub.text.yaml")
            ?? throw new InvalidOperationException("Embedded text resource is unavailable");
        using var reader = new StreamReader(stream);
        return ReadYaml(reader);
    }

    private static IReadOnlyDictionary<string, Dictionary<string, string>> ReadYaml(TextReader reader) =>
        new DeserializerBuilder().WithDuplicateKeyChecking().Build().Deserialize<Dictionary<string, Dictionary<string, string>>>(reader);
}
