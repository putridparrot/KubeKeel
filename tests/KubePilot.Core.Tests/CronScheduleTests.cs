using KubePilot.Resources;

namespace KubePilot.Core.Tests;

public class CronScheduleTests
{
    [Theory]
    [InlineData("0 8 * * 1", "Runs every Monday at 8:00 AM")]
    [InlineData("0 8 * * MON", "Runs every Monday at 8:00 AM")]
    [InlineData("30 2 * * *", "Runs every day at 2:30 AM")]
    [InlineData("0 9,17 * * 1-5", "Runs every Monday to Friday at 9:00 AM and 5:00 PM")]
    [InlineData("0 0 1 * *", "Runs on day 1 of every month at 12:00 AM")]
    [InlineData("@daily", "Runs every day at 12:00 AM")]
    [InlineData("@hourly", "Runs every hour, on the hour")]
    [InlineData("*/15 * * * *", "Runs every 15 minutes")]
    [InlineData("* * * * *", "Runs every minute")]
    [InlineData("30 * * * *", "Runs every hour at 30 minutes past")]
    [InlineData("0 */6 * * *", "Runs every 6 hours at the hour")]
    [InlineData("*/5 9-17 * * 1-5", "Runs every 5 minutes, from 9:00 AM to 5:59 PM, every Monday to Friday")]
    [InlineData("0 6 * 1,7 0", "Runs every Sunday in January and July at 6:00 AM")]
    [InlineData("0 12 1 * 5", "Runs on day 1 of every month and every Friday at 12:00 PM")]
    public void Describe_InWords(string expression, string expected)
    {
        Assert.Equal(expected, CronSchedule.TryParse(expression)!.Describe());
    }

    [Theory]
    [InlineData("")]
    [InlineData("0 8 * *")]        // four fields
    [InlineData("61 * * * *")]     // minute out of range
    [InlineData("0 8 * * FUNDAY")]
    public void Invalid_IsNull(string expression)
    {
        Assert.Null(CronSchedule.TryParse(expression));
    }

    [Fact]
    public void NextRuns_InTheGivenZone()
    {
        var schedule = CronSchedule.TryParse("0 8 * * 1")!;
        var thursday = new DateTimeOffset(2025, 1, 2, 12, 0, 0, TimeSpan.Zero); // Thu 2 Jan 2025

        var runs = schedule.NextRuns(thursday, TimeZoneInfo.Utc, 2);

        Assert.Equal([new DateTimeOffset(2025, 1, 6, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2025, 1, 13, 8, 0, 0, TimeSpan.Zero)], runs);
    }

    [Fact]
    public void NextRuns_DayOfMonthOrDayOfWeek_WhenBothAreSet()
    {
        var schedule = CronSchedule.TryParse("0 0 1 * 5")!; // the 1st, or any Friday
        var runs = schedule.NextRuns(new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc, 2);

        Assert.Equal([new DateTime(2025, 1, 3), new DateTime(2025, 1, 10)], runs.Select(r => r.DateTime)); // Fridays first
    }

    [Fact]
    public void NeverRunning_StopsSearching()
    {
        Assert.Empty(CronSchedule.TryParse("0 0 30 2 *")!.NextRuns(DateTimeOffset.UtcNow, TimeZoneInfo.Utc)); // 30 February
    }
}
