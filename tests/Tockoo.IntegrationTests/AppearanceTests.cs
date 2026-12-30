using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Tockoo.Web;
using Xunit;

namespace Tockoo.IntegrationTests;

public class AppearanceTests
{
    private static (Appearance Look, List<string> Problems) Read(string? name, string? theme)
    {
        var problems = new List<string>();
        return (Appearance.Read(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Ui:Environment"] = name, ["Ui:Theme"] = theme }).Build(), problems.Add), problems);
    }

    [Fact]
    public void Names_and_colours_are_checked_but_never_fatal()
    {
        Assert.Equal(new Appearance("PROD", "red"), Read(" PROD ", "Red").Look);
        Assert.Equal(new Appearance(null, null), Read("", "default").Look);
        var (look, problems) = Read("</script><b>", "pink");
        Assert.Equal(new Appearance(null, null), look);
        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void Every_place_that_lists_colours_has_the_same_ones()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "Tockoo.sln"))) dir = dir.Parent;
        string Text(string file) => File.ReadAllText(Path.Combine(dir.FullName, file));
        foreach (var f in new[] { "windows-service/set-appearance.ps1", "windows-service/install.ps1", "windows-service/quick-start.ps1", "azure/update.ps1" })
            Assert.Equal(Appearance.Themes, Regex.Matches(Regex.Match(Text("deploy/" + f), @"ValidateSet\(([^)]*)\)").Groups[1].Value, @"\w+").Select(m => m.Value));
        Assert.Contains($"[keep, {string.Join(", ", Appearance.Themes)}]", Text(".github/workflows/azure-vm.yml"));
        Assert.All(Appearance.Themes.Skip(1), t => Assert.Contains($"[data-theme={t}] {{ --brand:", Text("src/Tockoo.Web/wwwroot/app.css")));
        Assert.All(Appearance.Themes, t => Assert.Contains($"`{t}`", Text("docs/operations.md")));
    }

    [ClusterFact]
    public async Task The_name_and_colour_show_before_signing_in()
    {
        await using var c = new Cluster();
        c.Extra["Ui__Environment"] = "PROD";
        c.Extra["Ui__Theme"] = "red";
        await c.StartAsync("A", "Web");
        using var nobody = c.Client(null);
        Assert.Contains("""{"environment":"PROD","theme":"red"}""", await nobody.GetStringAsync("/environment.js"));
        Assert.Contains("environment.js", await nobody.GetStringAsync("/"));
    }
}
