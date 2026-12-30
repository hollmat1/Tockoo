using System.Globalization;
using Tockoo.Contracts;
using Tockoo.Dag;
using Xunit;

namespace Tockoo.Dag.UnitTests;

public class ScheduleTests
{
    private static DateTime Utc(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    [Theory]
    [InlineData("0 2 * * *", "UTC", true)]
    [InlineData("*/15 8-18 * * MON-FRI", "Europe/London", true)]
    [InlineData("0 6 L * *", "GMT Standard Time", true)]
    [InlineData("0 0 2 * * *", "UTC", false)] // seconds are not supported
    [InlineData("@daily", "UTC", false)]
    [InlineData("61 * * * *", "UTC", false)]
    [InlineData("0 0 31 2 *", "UTC", false)] // 31 February
    [InlineData("0 2 * * *", "Mars/Base", false)]
    [InlineData("", "UTC", false)]
    public void Schedules_are_validated(string cron, string zone, bool ok)
    {
        var errors = new DagValidator().Validate(EngineTests.Dag("a") with { Schedule = new() { Cron = cron, TimeZone = zone } }, new Dictionary<string, CommandPolicy>());
        Assert.Equal(ok, !errors.Any(e => e.StartsWith("schedule:")));
    }

    [Theory]
    [InlineData("0 2 * * *", "2026-07-01T00:00Z", "2026-07-01T01:00Z")] // summer time
    [InlineData("0 2 * * *", "2026-12-01T00:00Z", "2026-12-01T02:00Z")]
    [InlineData("30 1 * * *", "2026-03-28T12:00Z", "2026-03-29T01:00Z")] // 01:30 does not exist that night
    [InlineData("30 1 * * *", "2026-10-24T12:00Z", "2026-10-25T00:30Z")] // 01:30 happens twice that night
    [InlineData("30 1 * * *", "2026-10-25T00:30Z", "2026-10-26T01:30Z")]
    public void Local_times_survive_clock_changes(string cron, string after, string next) =>
        Assert.Equal(Utc(next), ScheduleClock.Next(cron, "Europe/London", Utc(after)));

    [Fact]
    public void Missed_starts_collapse_into_the_latest_one()
    {
        Assert.Equal((Utc("2026-01-04T02:00Z"), 3), ScheduleClock.Due("0 2 * * *", "UTC", Utc("2026-01-01T02:00Z"), Utc("2026-01-04T09:00Z")));
        Assert.Equal((Utc("2026-01-01T02:00Z"), 0), ScheduleClock.Due("0 2 * * *", "UTC", Utc("2026-01-01T02:00Z"), Utc("2026-01-01T02:00Z")));
    }

    [Fact]
    public void Readme_example_is_valid_and_every_option_is_documented()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "Tockoo.sln"))) dir = dir.Parent;
        var readme = File.ReadAllText(Path.Combine(dir.FullName, "README.md")).ReplaceLineEndings("\n");
        var policy = new CommandPolicy { AllowedRoots = [@"C:\scripts"] };
        var example = DagParser.Parse(readme.Split("```json\n")[1].Split("```")[0]);
        Assert.Empty(new DagValidator().Validate(example, new Dictionary<string, CommandPolicy> { ["NodeA"] = policy, ["NodeB"] = policy }));
        foreach (var type in new[] { typeof(DagDefinition), typeof(ScheduleDefinition), typeof(StartAfterDefinition), typeof(JobDefinition), typeof(RetryPolicy), typeof(DependencyDefinition) })
            foreach (var p in type.GetProperties())
                Assert.Contains($"`{char.ToLowerInvariant(p.Name[0])}{p.Name[1..]}`", readme);
    }

    [Fact]
    public void A_dag_without_a_schedule_keeps_its_content_hash() =>
        Assert.DoesNotContain("schedule\"", DagParser.Canonicalize(EngineTests.Dag("a")));
}
