using Cronos;
using Tockoo.Contracts;

namespace Tockoo.Dag;

/// <summary>
/// Works out start times. When clocks go forward, a time that does not exist runs right after the gap; when they go back, a fixed
/// time runs once.
/// </summary>
public static class ScheduleClock
{
    /// <summary>Returns the problem with a schedule, or null when it is valid.</summary>
    public static string? Check(ScheduleDefinition s)
    {
        if (string.IsNullOrWhiteSpace(s.Cron) || s.Cron.Length > 100) return "cron must be 1 to 100 characters";
        if (s.Cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length != 5) return "cron needs five fields: minute, hour, day of month, month and day of week";
        CronExpression cron;
        try { cron = CronExpression.Parse(s.Cron); }
        catch (CronFormatException e) { return $"cron '{s.Cron}' is not valid. {e.Message.TrimEnd('.')}"; }
        if (string.IsNullOrWhiteSpace(s.TimeZone) || s.TimeZone.Length > 100 || !TimeZoneInfo.TryFindSystemTimeZoneById(s.TimeZone, out var zone)) return $"time zone '{s.TimeZone}' is unknown";
        return cron.GetNextOccurrence(DateTime.UtcNow, zone) is null ? $"cron '{s.Cron}' never comes due" : null;
    }

    /// <summary>The first start time after the given moment.</summary>
    public static DateTime? Next(string cron, string timeZone, DateTime afterUtc) =>
        CronExpression.Parse(cron).GetNextOccurrence(DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(timeZone));

    /// <summary>The newest start time that has come due, given the oldest one not handled yet, and how many came before it.</summary>
    public static (DateTime Latest, int Earlier) Due(string cron, string timeZone, DateTime firstUtc, DateTime nowUtc)
    {
        var (latest, earlier) = (DateTime.SpecifyKind(firstUtc, DateTimeKind.Utc), 0);
        while (Next(cron, timeZone, latest) is { } next && next <= nowUtc) (latest, earlier) = (next, earlier + 1);
        return (latest, earlier);
    }
}
