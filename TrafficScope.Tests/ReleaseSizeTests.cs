namespace TrafficScope.Tests;

/// <summary>
/// The release is trimmed. Trimming is only safe together with the roots in the app project and the self-test that
/// every release build runs, so these pin that the three stay wired together.
/// </summary>
public class ReleaseSizeTests
{
    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "TrafficScope.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    static string Read(string relative) => File.ReadAllText(Path.Combine(Root(), relative));

    [Fact]
    public void ReleaseNotesNameTheFilesThatAreBuilt()
    {
        var version = System.Text.RegularExpressions.Regex.Match(Read("Directory.Build.props"), "<Version>(.+?)</Version>").Groups[1].Value;
        var notes = Read("RELEASE-NOTES.md");
        foreach (var file in new[] { "macOS-AppleSilicon.dmg", "Windows-Setup.exe", "Windows-Portable.zip" }) Assert.Contains($"`Tapline-{version}-{file}`", notes);
        Assert.DoesNotContain("`TrafficScope", notes);
        Assert.Contains("`Tapline --self-test", Read("README.md"));
    }

    [Fact]
    public void Publish_trims_only_the_app_and_runs_the_self_test_on_the_mac_build()
    {
        var sh = Read("publish.sh");
        Assert.Contains("APPSIZE=(-p:PublishTrimmed=true)", sh);
        Assert.Contains("dotnet publish \"$APPPROJ\" \"${COMMON[@]}\" \"${APPSIZE[@]}\" -r osx-arm64", sh);
        Assert.Contains("dotnet publish \"$APPPROJ\" \"${COMMON[@]}\" \"${APPSIZE[@]}\" -r win-x64", sh);
        Assert.DoesNotContain("PublishTrimmed", sh.Split("COMMON=(")[1].Split('\n')[0]);   // the installer is not trimmed
        Assert.Contains("self_test \"$APP/Contents/MacOS/Tapline\" osx-arm64", sh);
        Assert.Contains("Tapline-${VERSION}-macOS-AppleSilicon.dmg", sh);
        Assert.Contains("Tapline-${VERSION}-Windows-Setup.exe", sh);
        Assert.Contains("Tapline-${VERSION}-Windows-Portable.zip", sh);
    }

    [Fact]
    public void Trimmed_builds_keep_our_code_and_the_proxy_library_whole()
    {
        var proj = Read("TrafficScope.App/TrafficScope.App.csproj");
        foreach (var root in new[] { "TrafficScope", "TrafficScope.Core", "Titanium.Web.Proxy", "Titanium.Web.Proxy.Abstractions", "System.Drawing.Common" })
            Assert.Contains($"<TrimmerRootAssembly Include=\"{root}\" />", proj);
        Assert.DoesNotContain("<UseSystemResourceKeys>true", proj);   // exception messages stay readable
        Assert.Contains("<EnableTrimAnalyzer>true</EnableTrimAnalyzer>", Read("TrafficScope.Core/TrafficScope.Core.csproj"));
    }

    [Fact]
    public void The_release_workflow_runs_the_self_test_on_both_windows_outputs()
    {
        var yml = Read(".github/workflows/release.yml");
        Assert.Contains("Start-Process $exe -ArgumentList '--self-test'", yml);
        Assert.Contains("Start-Process portable/Tapline.exe -ArgumentList '--self-test'", yml);
        Assert.Contains("run: ./publish.sh", yml);
    }

    [Fact]
    public void The_self_test_flags_are_hidden_command_line_switches()
    {
        var selfTest = Read("TrafficScope.App/SelfTest.cs");
        Assert.Contains("public const string Flag = \"--self-test\";", selfTest);
        Assert.Contains("public const string FetchFlag = \"--self-test-fetch\";", selfTest);
        Assert.DoesNotContain("SystemProxy.Enable", selfTest);   // never switches the system proxy on
        Assert.DoesNotContain("CertificateService.Install", selfTest);
        var program = Read("TrafficScope.App/Program.cs");
        Assert.Contains("SelfTest.Run(args)", program);
        Assert.Contains("SelfTest.Fetch(args)", program);
        Assert.DoesNotContain("self-test", Read("TrafficScope.App/MainWindow.axaml"));
    }
}
