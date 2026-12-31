namespace Server.Hotfix.Leaderboard;

public static class LeaderboardPeriodPolicy
{
    public static string GetCurrentPeriodStartLocalDate(DateTime utcNow, TimeZoneInfo timeZone)
    {
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(NormalizeUtc(utcNow), timeZone);
        var localDate = localNow.Date;
        var daysSinceMonday = ((int)localDate.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        return localDate.AddDays(-daysSinceMonday).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static DateTime GetNextPeriodStartUtc(DateTime utcNow, TimeZoneInfo timeZone)
    {
        var currentLocalStart = DateTime.ParseExact(
            GetCurrentPeriodStartLocalDate(utcNow, timeZone),
            "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None);
        var nextLocalStart = DateTime.SpecifyKind(currentLocalStart.AddDays(7), DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(nextLocalStart, timeZone);
    }

    private static DateTime NormalizeUtc(DateTime utcNow)
    {
        return utcNow.Kind == DateTimeKind.Utc
            ? utcNow
            : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
    }
}
