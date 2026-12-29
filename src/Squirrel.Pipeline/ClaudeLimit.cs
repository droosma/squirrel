using System.Globalization;
using System.Text.RegularExpressions;

namespace Squirrel.Pipeline;

/// <summary>Reads the time that the message of a usage limit names, for example <c>resets Jan 1, 2027, 3am (Europe/Amsterdam)</c>.</summary>
public static partial class ClaudeLimit
{
    private static readonly TimeSpan Longest = TimeSpan.FromDays(31);

    /// <summary>The time the limit ends, or null when the text names no time that can be read, a past one or one more than 31 days away.</summary>
    public static DateTimeOffset? ResetsAt(string? message, DateTimeOffset now)
    {
        if (Reset().Match(message ?? "") is not { Success: true } match
            || !TimeZoneInfo.TryFindSystemTimeZoneById(match.Groups["zone"].Value.Trim(), out var zone))
        {
            return null;
        }

        var hour = Number(match, "hour");
        var minute = match.Groups["minute"].Success ? Number(match, "minute") : 0;
        if (hour is < 1 or > 12 || minute > 59)
        {
            return null;
        }

        var clock = new TimeSpan(hour % 12 + (match.Groups["half"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase) ? 12 : 0), minute, 0);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        DateTimeOffset at;
        if (!match.Groups["month"].Success)
        {
            at = At(today + clock, zone);
            at = at > now ? at : At(today.AddDays(1) + clock, zone);
        }
        else
        {
            var year = match.Groups["year"].Success ? Number(match, "year") : today.Year;
            var text = $"{match.Groups["month"].Value[..3]} {match.Groups["day"].Value} {year}";
            if (!DateTime.TryParseExact(text, "MMM d yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return null;
            }

            at = At(date + clock, zone);
            if (at <= now && !match.Groups["year"].Success)
            {
                at = At(date.AddYears(1) + clock, zone);
            }
        }

        return at > now && at - now <= Longest ? at : null;
    }

    private static int Number(Match match, string group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    private static DateTimeOffset At(DateTime local, TimeZoneInfo zone)
    {
        local = zone.IsInvalidTime(local) ? local.AddHours(1) : local;
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    [GeneratedRegex(@"resets\s+(?:at\s+)?(?:(?<month>[a-z]{3,9})\s+(?<day>\d{1,2}),?\s+(?:(?<year>\d{4}),?\s+)?(?:at\s+)?)?(?<hour>\d{1,2})(?::(?<minute>\d{2}))?\s*(?<half>am|pm)\s*\((?<zone>[^)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex Reset();
}
