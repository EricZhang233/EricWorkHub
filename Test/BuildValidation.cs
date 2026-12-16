using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using EricWorkHub;

internal static class BuildValidation
{
    internal static readonly string[] XamlResources = ["App.xbf", "MainWindow.xbf", "UI/NotificationCenterControl.xbf", "UI/SettingsFlyoutControl.xbf", "UI/UpdateHistoryOverlayControl.xbf", "UI/AnnouncementFlyoutControl.xbf"];

    public static void Run(string repository, Action<bool, string> check)
    {
        var files = Directory.EnumerateFiles(repository, "*", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(repository, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "artifacts" or ".git" or ".vs")).ToArray();
        foreach (string path in files.Where(path => path.EndsWith(".cs")))
        {
            var syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
            if (syntax.GetRoot().DescendantTrivia(descendIntoTrivia: true).Any(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
                || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))) throw new InvalidOperationException("Code comment found: " + path);
        }
        check(true, "all existing C# sources satisfy the no-comment rule");
        foreach (string path in files.Where(path => path.EndsWith(".xaml") || path.EndsWith(".manifest")))
            if (XDocument.Load(path).DescendantNodes().OfType<XComment>().Any()) throw new InvalidOperationException("XML comment found: " + path);
        check(true, "existing XAML and manifest sources contain no comments");
        var textByLanguage = Text.ReadYaml(File.ReadAllText(Path.Combine(repository, "text.yaml")));
        var chineseText = textByLanguage[Text.ChineseLanguage];
        var englishText = textByLanguage[Text.EnglishLanguage];
        if (!chineseText.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(englishText.Keys))
            throw new InvalidOperationException("Shared Chinese and English text keys differ");
        foreach (var platform in AppPlatformCatalog.Default.Platforms)
        {
            if (platform.TextResources is not { } resources) continue;
            foreach (var (language, translations) in resources)
            foreach (var (key, value) in translations)
                if (!textByLanguage[language].TryAdd(key, value)) throw new InvalidOperationException($"Duplicate platform text key: {language}/{key}");
        }
        foreach (string key in chineseText.Keys)
            if (!englishText.TryGetValue(key, out var english)
                || CompositeFormat.Parse(chineseText[key]).MinimumArgumentCount != CompositeFormat.Parse(english).MinimumArgumentCount)
                throw new InvalidOperationException("Missing or incompatible English translation: " + key);
        foreach (string path in files.Where(path => (path.EndsWith(".cs") || path.EndsWith(".xaml")) && !Path.GetRelativePath(repository, path).StartsWith("Test")))
        {
            string source = File.ReadAllText(path);
            if (Path.GetRelativePath(repository, path).StartsWith(Path.Combine("Components", "AppPlatform") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                source = Regex.Replace(source, @"(?ms)^[ \t]*#region Text[ \t]*\r?$\n.*?^[ \t]*#endregion[ \t]*\r?$", "");
            foreach (Match match in Regex.Matches(source, "Text\\.(?:T|F)\\(['\"]([^'\"]+)['\"](?=\\s*[,\\)])"))
                if (!chineseText.ContainsKey(match.Groups[1].Value) || !englishText.ContainsKey(match.Groups[1].Value))
                    throw new InvalidOperationException("Missing bilingual text key: " + match.Groups[1].Value);
            if (Regex.IsMatch(source, "[\\p{IsCJKUnifiedIdeographs}]")) throw new InvalidOperationException("User text outside shared YAML or platform Text region: " + path);
        }
        check(true, "shared YAML and platform Text regions provide bilingual UI text with matching placeholders and unique keys");
        var windowXaml = XDocument.Load(Path.Combine(repository, "MainWindow.xaml"));
        check(!windowXaml.Descendants().Any(element => (string?)element.Attribute("Key") == "F5"
            || (string?)element.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == "RefreshButton"),
            "automatic refresh exposes neither a manual refresh menu entry nor an F5 accelerator");
        check(typeof(Text).Assembly.GetManifestResourceNames().Contains("EricWorkHub.text.yaml"), "tests embed the shared text resource");
        string mainAssembly = Path.Combine(repository, "bin", "Debug", "net10.0-windows10.0.26100", "win-x64", "EricWorkHub.dll");
        check(FileVersionInfo.GetVersionInfo(mainAssembly).FileVersion == AppVersion.Version + ".0"
            && typeof(Text).Assembly.GetName().Version!.ToString() == AppVersion.Version + ".0", "UI and test assembly versions come from Version.cs");
        ValidateBuildResources(repository, mainAssembly, check);
        var manifest = XDocument.Load(Path.Combine(repository, "obj", "Debug", "Hub.app.manifest"));
        check(manifest.Descendants().Single(element => element.Name.LocalName == "assemblyIdentity").Attribute("version")!.Value == AppVersion.Version + ".0", "generated native manifest uses the same product version");
    }

    private static void ValidateBuildResources(string repository, string assembly, Action<bool, string> check)
    {
        using var stream = File.OpenRead(assembly);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var resources = metadata.ManifestResources.Select(handle => metadata.GetManifestResource(handle))
            .ToDictionary(resource => metadata.GetString(resource.Name));
        var resourceNames = resources.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var suite in PlatformRegression.Suites)
            suite.CheckBuild(repository, resourceNames, check);
        check(resources.ContainsKey("EricWorkHub.text.yaml")
            && metadata.TypeDefinitions.Select(handle => metadata.GetTypeDefinition(handle)).Any(type => metadata.GetString(type.Name) == "HubService")
            && !metadata.AssemblyReferences.Select(handle => metadata.GetAssemblyReference(handle)).Any(reference => metadata.GetString(reference.Name) == "EricWorkHub.Core"),
            "UI assembly contains Core services and text without a separate Core DLL");
        string directory = Path.GetDirectoryName(assembly)!;
        check(!metadata.AssemblyReferences.Any(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name).StartsWith("EricWorkHub.", StringComparison.OrdinalIgnoreCase))
            && !Directory.EnumerateFiles(directory, "EricWorkHub.*.dll").Any(),
            "platforms compile into the main assembly");
        var platformNames = metadata.TypeDefinitions.Select(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var platform in AppPlatformCatalog.Default.Platforms)
            check(platformNames.Contains(platform.GetType().Name), "main assembly contains discovered platform: " + platform.Info.Id);
        foreach (string file in XamlResources)
        {
            var resource = resources["EricWorkHub.Xaml." + file.Replace('/', '.')];
            var section = pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
            int offset = checked((int)resource.Offset);
            int length = section.GetReader(offset, 4).ReadInt32();
            var actual = section.GetContent(offset + 4, length).ToArray();
            var expected = File.ReadAllBytes(Path.Combine(repository, "obj", "Debug", "net10.0-windows10.0.26100", "win-x64", file));
            check(actual.AsSpan().SequenceEqual(expected) && actual.AsSpan(0, 4).SequenceEqual(new byte[] { 88, 66, 70, 0 }), "assembly embeds the exact compiled XBF: " + file);
        }
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToArray();
        check(!files.Any(file => Path.GetExtension(file) is ".xbf" or ".xaml" or ".pri"), "UI build uses embedded resources without loose XAML or PRI files");
        check(!files.Any(file => Regex.IsMatch(Path.GetFileName(file), "^(coreclr|onnxruntime|DirectML|Microsoft\\.UI\\.Xaml)\\.dll$|^Microsoft\\.Windows\\.AI\\.", RegexOptions.IgnoreCase))
            && File.Exists(Path.Combine(directory, "Microsoft.WindowsAppRuntime.Bootstrap.dll")), "build uses shared runtimes and excludes unused AI components");
        using var graph = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "EricWorkHub.deps.json")));
        check(!graph.RootElement.GetProperty("libraries").EnumerateObject().Any(package => Regex.IsMatch(package.Name, "^Microsoft\\.WindowsAppSDK(?:\\.(?:AI|ML|Widgets|DWrite))?/")), "dependency graph excludes the umbrella SDK and unused modules");
    }

}
