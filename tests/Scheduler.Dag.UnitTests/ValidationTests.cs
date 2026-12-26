using Scheduler.Contracts;
using Scheduler.Dag;
using Xunit;

namespace Scheduler.Dag.UnitTests;

public class ValidationTests
{
    private static readonly Dictionary<string, CommandPolicy> Nodes = new() { ["A"] = new() { AllowedRoots = [@"C:\s"] } };
    private static string Errors(DagDefinition d) => string.Join("\n", new DagValidator().Validate(d, Nodes));
    private static DagDefinition With(Func<JobDefinition, JobDefinition> f)
    {
        var d = EngineTests.Dag("a");
        return d with { Jobs = [f(d.Jobs[0])] };
    }

    [Fact]
    public void Structural_problems_are_reported()
    {
        Assert.Equal("", Errors(EngineTests.Dag("a", "b:a")));
        Assert.Contains("duplicate id", Errors(EngineTests.Dag("a", "A")));
        Assert.Contains("unknown job 'x'", Errors(EngineTests.Dag("a:x")));
        Assert.Contains("depends on itself", Errors(EngineTests.Dag("a:a")));
        Assert.Contains("cycle: ", Errors(EngineTests.Dag("root", "a:root,c", "b:a", "c:b", "tail:c")));
        Assert.Contains("at least one job", Errors(EngineTests.Dag()));
        Assert.Contains("unknown node", Errors(With(j => j with { Node = "Z" })));
        Assert.Contains("only valid for soft", Errors(EngineTests.Dag("a", "b:a+")));
    }

    [Theory]
    [InlineData(@"C:\s\ok.bat", true)]
    [InlineData(@"c:\S\sub\ok.ps1", true)]
    [InlineData(@"C:\s\..\Windows\evil.exe", false)]
    [InlineData(@"C:\secret\x.exe", false)]
    [InlineData(@"C:\s\x.vbs", false)]
    [InlineData(@"C:\s\x.exe:stream.exe", false)]
    [InlineData(@"C:\s\..  \x.exe", false)]
    [InlineData(@"\\?\C:\s\x.exe", false)]
    [InlineData("x.bat", false)]
    public void Executables_must_be_inside_allowed_folders(string path, bool ok) =>
        Assert.Equal(ok, Errors(With(j => j with { Executable = path })) == "");

    [Theory]
    [InlineData("a&b", true)]
    [InlineData("%PATH%", false)]
    [InlineData("a\" & calc", false)]
    [InlineData("a\r\nb", false)]
    public void Unquotable_batch_arguments_are_refused(string arg, bool ok) =>
        Assert.Equal(ok, Errors(With(j => j with { Arguments = [arg] })) == "");

    [Fact]
    public void Sample_parses_and_hash_ignores_formatting()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../samples/dag.json"));
        var a = DagParser.Canonicalize(DagParser.Parse(json));
        Assert.Equal(a, DagParser.Canonicalize(DagParser.Parse(a)));
        Assert.Throws<DagFormatException>(() => DagParser.Parse(json.Replace("dependsOn", "dependsOnn")));
        var nodes = new Dictionary<string, CommandPolicy>
        {
            ["NodeA"] = new() { AllowedRoots = [@"C:\scripts\"] }, ["NodeB"] = new() { AllowedRoots = [@"D:\tools"] }, ["NodeC"] = new() { AllowedRoots = [@"E:\local"] },
        };
        Assert.Empty(new DagValidator().Validate(DagParser.Parse(json), nodes));
    }

    [Fact]
    public void Breadcrumbs_list_every_path_and_admit_truncation()
    {
        var dag = EngineTests.Dag("r", "a:r", "b:~r", "j:a,b");
        var r = DagGraph.Breadcrumbs(dag, "j");
        Assert.Equal(["r>a>j", "r>b>j"], r.Paths.Select(p => string.Join('>', p.Select(s => s.JobId))));
        Assert.Equal(DependencyType.Soft, r.Paths[1][1].Via);
        Assert.True(DagGraph.Breadcrumbs(dag, "j", 1).Truncated);
    }
}
