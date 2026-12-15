using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace SlidePilot.Tests;

public sealed class LocalizationTests
{
    private static readonly Regex PlaceholderRx = new(@"\{(\d+)(?:[^}]*)\}", RegexOptions.Compiled);
    private static readonly Regex XamlLocRx = new(@"\{local:Loc\s+([A-Za-z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly Regex AppCodeLocRx = new(@"Loc\.(?:Get|Fmt)\(""([A-Za-z0-9_]+)""", RegexOptions.Compiled);
    private static readonly Regex CliCodeLocRx = new(@"(?<![A-Za-z0-9_])[SF]\(""([A-Za-z0-9_]+)""", RegexOptions.Compiled);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SlidePilot.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate SlidePilot.slnx above " + AppContext.BaseDirectory);
    }

    private static Dictionary<string, string> LoadResx(string path)
    {
        Assert.True(File.Exists(path), $"Resource file not found: {path}");
        var doc = XDocument.Load(path);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in doc.Root!.Elements("data"))
        {
            string? name = data.Attribute("name")?.Value;
            Assert.True(!string.IsNullOrWhiteSpace(name), $"Unnamed <data> element in {path}");
            Assert.True(map.TryAdd(name!, data.Element("value")?.Value ?? ""), $"Duplicate key '{name}' in {path}");
        }
        return map;
    }

    private static void AssertResxPairValid(string enPath, string dePath)
    {
        var en = LoadResx(enPath);
        var de = LoadResx(dePath);

        Assert.True(en.Count > 0, $"Empty resource file: {enPath}");

        var missingInDe = en.Keys.Except(de.Keys).OrderBy(k => k).ToList();
        var extraInDe = de.Keys.Except(en.Keys).OrderBy(k => k).ToList();
        Assert.True(missingInDe.Count == 0, $"Keys missing in {Path.GetFileName(dePath)}: {string.Join(", ", missingInDe)}");
        Assert.True(extraInDe.Count == 0, $"Extra keys in {Path.GetFileName(dePath)}: {string.Join(", ", extraInDe)}");

        foreach (var (key, enVal) in en)
        {
            string deVal = de[key];
            Assert.True(!string.IsNullOrEmpty(enVal), $"Empty EN value for key '{key}'");
            Assert.True(!string.IsNullOrEmpty(deVal), $"Empty DE value for key '{key}'");

            var enSlots = PlaceholderRx.Matches(enVal).Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(x => x).ToList();
            var deSlots = PlaceholderRx.Matches(deVal).Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(x => x).ToList();
            Assert.Equal(enSlots, deSlots);
        }
    }

    [Fact]
    public void AppResources_EnAndDeHaveFullParity()
    {
        string root = FindRepoRoot();
        AssertResxPairValid(
            Path.Combine(root, "src", "SlidePilot.App", "Resources", "Strings.resx"),
            Path.Combine(root, "src", "SlidePilot.App", "Resources", "Strings.de.resx"));
    }

    [Fact]
    public void CliResources_EnAndDeHaveFullParity()
    {
        string root = FindRepoRoot();
        AssertResxPairValid(
            Path.Combine(root, "src", "SlidePilot.Cli", "Resources", "CliStrings.resx"),
            Path.Combine(root, "src", "SlidePilot.Cli", "Resources", "CliStrings.de.resx"));
    }

    [Fact]
    public void AppSource_AllReferencedLocKeysExistInStringsResx()
    {
        string root = FindRepoRoot();
        string appDir = Path.Combine(root, "src", "SlidePilot.App");
        var en = LoadResx(Path.Combine(appDir, "Resources", "Strings.resx"));

        var missing = new List<string>();
        foreach (string file in Directory.EnumerateFiles(appDir, "*.xaml"))
        {
            foreach (Match m in XamlLocRx.Matches(File.ReadAllText(file)))
            {
                string key = m.Groups[1].Value;
                if (!en.ContainsKey(key)) missing.Add($"{Path.GetFileName(file)}:{key}");
            }
        }
        foreach (string file in Directory.EnumerateFiles(appDir, "*.cs"))
        {
            foreach (Match m in AppCodeLocRx.Matches(File.ReadAllText(file)))
            {
                string key = m.Groups[1].Value;
                if (!en.ContainsKey(key)) missing.Add($"{Path.GetFileName(file)}:{key}");
            }
        }

        Assert.True(missing.Count == 0, "Missing App .resx keys: " + string.Join(", ", missing));
    }

    [Fact]
    public void CliSource_AllReferencedLocKeysExistInCliStringsResx()
    {
        string root = FindRepoRoot();
        string cliDir = Path.Combine(root, "src", "SlidePilot.Cli");
        var en = LoadResx(Path.Combine(cliDir, "Resources", "CliStrings.resx"));

        string program = File.ReadAllText(Path.Combine(cliDir, "Program.cs"));
        var missing = CliCodeLocRx.Matches(program)
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .Where(k => !en.ContainsKey(k))
            .ToList();

        Assert.True(missing.Count == 0, "Missing CLI .resx keys: " + string.Join(", ", missing));
    }
}
