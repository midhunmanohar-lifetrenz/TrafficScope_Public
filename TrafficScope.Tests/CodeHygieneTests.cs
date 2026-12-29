using System.Text.RegularExpressions;
using System.Xml.Linq;
using TrafficScope.Core;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests;

/// <summary>Pins the cleanup: theme keys stay complete in both themes, and merged helpers keep their old output.</summary>
public class CodeHygieneTests
{
    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "TrafficScope.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    static HashSet<string> KeysOf(XElement dict) =>
        dict.Elements().Select(e => (string?)e.Attribute(X + "Key")).OfType<string>().ToHashSet();

    [Fact]
    public void Every_theme_key_in_use_exists_in_both_Light_and_Dark()
    {
        var appDir = Path.Combine(Root(), "TrafficScope.App");
        var doc = XDocument.Load(Path.Combine(appDir, "App.axaml"));
        var themed = doc.Descendants().Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute(X + "Key") != null)
            .ToDictionary(e => (string)e.Attribute(X + "Key")!, KeysOf);
        var light = themed["Light"]; var dark = themed["Dark"];
        Assert.Empty(light.Except(dark));
        Assert.Empty(dark.Except(light));

        // keys defined anywhere else: the shared app dictionary and window-local templates
        var other = new HashSet<string>();
        foreach (var f in Directory.EnumerateFiles(appDir, "*.axaml", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
            foreach (var e in XDocument.Load(f).Descendants())
                if ((string?)e.Attribute(X + "Key") is { } k && k is not "Light" and not "Dark" && !light.Contains(k)) other.Add(k);

        var used = new SortedSet<string>();
        foreach (var f in Directory.EnumerateFiles(appDir, "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".axaml") || f.EndsWith(".cs")) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        {
            var text = File.ReadAllText(f);
            foreach (Match m in Regex.Matches(text, @"(?:Static|Dynamic)Resource\s+(\w+)")) used.Add(m.Groups[1].Value);
            foreach (Match m in Regex.Matches(text, @"(?:GetResourceObservable|TryGetResource|ThemeBrush)\(\s*""(\w+)""")) used.Add(m.Groups[1].Value);
        }
        Assert.NotEmpty(used);
        var missing = used.Where(k => !light.Contains(k) && !other.Contains(k)).ToList();
        Assert.True(missing.Count == 0, "resource keys used but not defined: " + string.Join(", ", missing));
    }

    [Fact]
    public void Shell_quoting_is_shared_and_unchanged()
    {
        foreach (var s in new[] { "", "plain", "it's", "a'b'c", "$HOME `x` \"q\"", "Wi-Fi" })
        {
            var expected = "'" + s.Replace("'", "'\\''") + "'";
            Assert.Equal(expected, MacShell.Quote(s));
            Assert.Equal(expected, CurlBuilder.Quote(s));
        }
        var script = ProxyPermission.InstallScript("me");
        foreach (var line in ProxyPermission.BuildRule("me").TrimEnd('\n').Split('\n'))
            Assert.Contains(" " + MacShell.Quote(line), script);
    }

    [Fact]
    public void Csv_quoting_is_shared_and_unchanged()
    {
        Assert.Equal("\"a\"\"b\"", CsvExport.Quote("a\"b"));
        Assert.Equal("\"x,y\"", CsvExport.Escape("x,y"));
        Assert.Equal("plain", CsvExport.Escape("plain"));
    }

    [Fact]
    public void Side_file_stamp_is_culture_independent_utc_digits()
    {
        var before = DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var stamp = SideFile.Stamp();
        Assert.Matches("^[0-9]{17}$", stamp);
        Assert.True(string.CompareOrdinal(stamp[..14], before) >= 0);
    }

    [Fact]
    public void Settings_save_reports_a_failure_instead_of_losing_it()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-hyg-" + Guid.NewGuid().ToString("N")[..6]);
        var missing = new SettingsStore(Path.Combine(dir, "does-not-exist"));
        Assert.False(string.IsNullOrEmpty(missing.Save(new AppSettings())));

        Directory.CreateDirectory(dir);
        try
        {
            var store = new SettingsStore(dir);
            Assert.Null(store.Save(new AppSettings { Theme = "Dark" }));
            Assert.Equal("Dark", store.Load().Theme);
        }
        finally { Directory.Delete(dir, true); }
    }
}
