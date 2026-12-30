using Tockoo.Contracts;
using Tockoo.Dag;
using Xunit;

namespace Tockoo.Dag.UnitTests;

public class LinkTests
{
    private static DagDefinition Dag(string id, params string[] after) =>
        EngineTests.Dag("a") with { DagId = id, StartAfter = after.Length == 0 ? null : [.. after.Select(a => new StartAfterDefinition { DagId = a })] };

    [Fact]
    public void Mistakes_within_one_definition_are_found()
    {
        Assert.Empty(DagLinks.Check(Dag("b", "a", "c")));
        Assert.Contains("itself", Assert.Single(DagLinks.Check(Dag("b", "B"))));
        Assert.Contains("more than once", Assert.Single(DagLinks.Check(Dag("b", "a", "A"))));
        Assert.Contains("not both", Assert.Single(DagLinks.Check(Dag("b", "a") with { Schedule = new() { Cron = "0 1 * * *" } })));
        Assert.NotEmpty(DagLinks.Check(Dag("b") with { StartAfter = [] }));
        Assert.NotEmpty(DagLinks.Check(DagParser.Parse("""{ "dagId": "b", "revision": "1", "startAfter": [null, { "dagId": null }] }""")));
    }

    [Fact]
    public void A_circle_stops_only_the_dags_in_it()
    {
        var r = DagLinks.Resolve([Dag("x", "Z"), Dag("y", "x"), Dag("z", "y"), Dag("follower", "x"), Dag("chain", "follower", "missing"), Dag("free")]);
        Assert.All(new[] { "x", "y", "z" }, id => { Assert.Empty(r[id].Upstreams); Assert.Contains("wait for each other", r[id].Problem); });
        Assert.Equal("x", Assert.Single(r["follower"].Upstreams).DagId);
        Assert.Null(r["chain"].Problem);
        Assert.False(r.ContainsKey("free"));
        Assert.Null(DagLinks.FindCycle([Dag("a"), Dag("b", "a"), Dag("c", "a", "b")]));
    }

    [Fact]
    public void A_dag_without_startAfter_keeps_its_content_hash() => Assert.DoesNotContain("startAfter", DagParser.Canonicalize(Dag("a")));
}
