using System.Globalization;
using System.Text.RegularExpressions;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.History;

internal readonly record struct HistoryPeriod(DateTimeOffset Start, DateTimeOffset End);

internal sealed partial class ChannelClock(DateTimeOffset now, TimeZoneInfo zone)
{
    private static readonly CultureInfo _russian = CultureInfo.GetCultureInfo("ru-RU");

    private static readonly string[] _prepositionalMonths =
    [
        "январе", "феврале", "марте", "апреле", "мае", "июне",
        "июле", "августе", "сентябре", "октябре", "ноябре", "декабре"
    ];

    internal static ChannelClock At(DateTimeOffset now) =>
        new(now, TimeZoneInfo.TryFindSystemTimeZoneById(AppConfig.LocalTimeZone, out var zone) ? zone : TimeZoneInfo.Utc);

    internal string Timestamp => Format(now);

    internal string Hint => $"[current time: {Timestamp}, {Local.DayOfWeek}, {zone.Id}]";

    private DateTime Local => TimeZoneInfo.ConvertTime(now, zone).DateTime;

    internal string Format(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, zone).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    internal HistoryPeriod? ImagePeriod(string? from, string? through)
    {
        if (!DateTime.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateTime.TryParseExact(through, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            start.Year < 2015 || end < start || end.Year > Local.Year)
        {
            return null;
        }

        return LocalRange(start, end.AddDays(1));
    }

    // Интервал задаёт только текст нового запроса. Инструмент не может расширить его.
    internal HistoryPeriod? Parse(string request)
    {
        var text = request.ToLowerInvariant().Replace('ё', 'е');
        var rolling = RollingRegex().Match(text);
        if (rolling.Success)
        {
            var count = rolling.Groups["count"].Value switch
            {
                "" or "один" or "одну" => 1,
                "два" or "две" or "двое" => 2,
                "три" or "трое" => 3,
                var n => int.Parse(n, CultureInfo.InvariantCulture)
            };
            var unit = rolling.Groups["unit"].Value;
            if (unit == "месяц")
            {
                return count is > 0 and <= 1200 ? LocalRange(Local.AddMonths(-count), null) : null;
            }

            var minutes = unit switch
            {
                "мин" or "минуту" or "минуты" or "минут" => 1,
                "полчаса" => 30,
                "час" or "часа" or "часов" => 60,
                "неделю" or "недели" or "недель" => 10080,
                _ => 1440
            };
            return count > 0 ? Range(now.AddMinutes(-count * minutes), now) : null;
        }

        var today = Local.Date;
        foreach (Match months in MonthRangeRegex().Matches(text))
        {
            var first = MonthNumber(months.Groups["from"].Value);
            if (first == 0)
            {
                continue;
            }

            var last = MonthNumber(months.Groups["to"].Value);
            if (last == 0)
            {
                return null;
            }

            var crossesYear = last < first ? 1 : 0;
            var hasStart = int.TryParse(months.Groups["startYear"].Value, out var startYear);
            var hasEnd = int.TryParse(months.Groups["endYear"].Value, out var endYear);
            if (!hasStart)
            {
                startYear = hasEnd ? endYear - crossesYear : today.Year - (first > today.Month ? 1 : 0);
            }

            if (!hasEnd)
            {
                endYear = startYear + crossesYear;
            }

            if (startYear < 2015 || startYear > today.Year || endYear < startYear || endYear > today.Year + 1)
            {
                return null;
            }

            var end = new DateTime(endYear, last, 1);
            return LocalRange(new DateTime(startYear, first, 1), months.Groups["until"].Success ? end : end.AddMonths(1));
        }

        if (YearRegex().Match(text) is { Success: true } year)
        {
            var start = new DateTime(today.Year - (year.Groups["previous"].Success ? 1 : 0), 1, 1);
            return LocalRange(start, start.AddYears(1));
        }

        var calendar = CalendarRegex().Match(text);
        if (calendar.Success)
        {
            var unit = calendar.Groups["unit"].Value;
            var previous = calendar.Groups["previous"].Success;
            var start = unit switch
            {
                "часа" => today.AddHours(Local.Hour),
                "дня" => today,
                "недели" or "неделю" => today.AddDays(-((int)today.DayOfWeek + 6) % 7),
                "месяца" or "месяц" => new DateTime(today.Year, today.Month, 1),
                "года" or "год" => new DateTime(today.Year, 1, 1),
                _ => MonthStart(unit, today, calendar.Groups["year"].Value)
            };
            if (start == null)
            {
                return null;
            }

            if (calendar.Groups["to"].Success)
            {
                return Through(start.Value, calendar, today);
            }

            var end = previous ? start : null;
            if (previous)
            {
                start = unit switch
                {
                    "неделю" => start.Value.AddDays(-7),
                    "месяц" => start.Value.AddMonths(-1),
                    _ => start.Value.AddYears(-1)
                };
            }

            return LocalRange(start.Value, end);
        }

        foreach (Match month in MonthRegex().Matches(text))
        {
            var name = month.Groups["month"].Value;
            if ((!month.Groups["in"].Success || _prepositionalMonths.Contains(name)) &&
                MonthStart(name, today, month.Groups["year"].Value) is { } first)
            {
                return LocalRange(first, first.AddMonths(1));
            }
        }

        var days = DayRegex().Match(text);
        if (days.Success)
        {
            var day = today.AddDays(days.Groups["day"].Value switch
            {
                "вчера" => -1,
                "позавчера" => -2,
                _ => 0
            });
            var hours = HoursRegex().Match(text);
            if (hours.Success)
            {
                return Hours(hours, day);
            }

            return LocalRange(day, days.Groups["since"].Success ? null : day.AddDays(1));
        }

        // Общее название месяца в «с 1 по 5 декабря».
        text = SharedMonthRegex().Replace(text, "с $1 $4 $2 $3 $4");
        var dates = DatesRegex().Match(text);
        if (dates.Success)
        {
            var from = Date(dates.Groups["from"].Value, today);
            var to = dates.Groups["to"].Value;
            if (from == null)
            {
                return null;
            }

            if (to.Length == 0)
            {
                return LocalRange(from.Value, dates.Groups["single"].Success ? from.Value.AddDays(1) : null);
            }

            return Through(from.Value, dates, today);
        }

        var time = HoursRegex().Match(text);
        return time.Success ? Hours(time, today) : null;
    }

    private HistoryPeriod? Through(DateTime from, Match match, DateTime today)
    {
        var end = Date(match.Groups["to"].Value, today);
        return end == null ? null : LocalRange(from, match.Groups["inclusive"].Success ? end.Value.AddDays(1) : end);
    }

    private static int MonthNumber(string name)
    {
        var index = Array.IndexOf(_russian.DateTimeFormat.MonthGenitiveNames, name);
        if (index < 0)
        {
            index = Array.IndexOf(_russian.DateTimeFormat.MonthNames, name);
        }

        if (index < 0)
        {
            index = Array.IndexOf(_prepositionalMonths, name);
        }

        return index is < 0 or >= 12 ? 0 : index + 1;
    }

    private static DateTime? MonthStart(string name, DateTime today, string year)
    {
        var month = MonthNumber(name);
        if (month == 0)
        {
            return null;
        }

        var selectedYear = year.Length == 0 ? today.Year - (month > today.Month ? 1 : 0) : int.Parse(year, CultureInfo.InvariantCulture);
        return selectedYear >= 2015 && selectedYear <= today.Year ? new DateTime(selectedYear, month, 1) : null;
    }

    private static DateTime? Date(string raw, DateTime today)
    {
        if (DateTime.TryParseExact(raw, ["yyyy-MM-dd", "d.M.yyyy", "d MMMM yyyy"], _russian,
            DateTimeStyles.None, out var date))
        {
            return date.Year >= 2015 && date.Year <= today.Year ? date : null;
        }

        if (!DateTime.TryParseExact($"{raw} {today.Year}", ["d.M yyyy", "d MMMM yyyy"], _russian,
            DateTimeStyles.None, out date))
        {
            return null;
        }

        return date > today ? date.AddYears(-1) : date;
    }

    private HistoryPeriod? Hours(Match hours, DateTime day)
    {
        if (!TimeOnly.TryParseExact(hours.Groups["from"].Value, "H:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var start))
        {
            return null;
        }

        var from = day.Add(start.ToTimeSpan());
        if (!hours.Groups["to"].Success)
        {
            return LocalRange(from, day.AddDays(1));
        }

        return TimeOnly.TryParseExact(hours.Groups["to"].Value, "H:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var end) ? LocalRange(from, day.Add(end.ToTimeSpan())) : null;
    }

    private HistoryPeriod? LocalRange(DateTime start, DateTime? end)
    {
        if (zone.IsInvalidTime(start) || zone.IsAmbiguousTime(start) ||
            end is { } stop && (zone.IsInvalidTime(stop) || zone.IsAmbiguousTime(stop)))
        {
            return null;
        }

        return Range(TimeZoneInfo.ConvertTimeToUtc(start, zone), end == null ? now : TimeZoneInfo.ConvertTimeToUtc(end.Value, zone));
    }

    private HistoryPeriod? Range(DateTimeOffset start, DateTimeOffset end)
    {
        end = end > now ? now : end;
        return start < end && start >= Discord.SnowflakeUtils.FromSnowflake(0)
            ? new HistoryPeriod(start, end)
            : null;
    }

    [GeneratedRegex(@"\bза\s+(?:(?:последн|прошедш)\w*\s+)?(?:(?<count>[0-9]{1,4}|один|одну|два|две|двое|три|трое)\s+)?(?<unit>мин(?:ут[уы]?)?|полчаса|месяц|час(?:а|ов)?|сутки|суток|день|дня|дней|недел[юиь])\b")]
    private static partial Regex RollingRegex();

    [GeneratedRegex(@"\b(?:с\s+начала\s+(?:этой\s+|этого\s+)?(?<unit>[а-я]+)(?:\s+(?<year>[0-9]{4}))?|за\s+(?<previous>прошлую|прошлый)\s+(?<unit>неделю|месяц|год))" + EndDatePattern)]
    private static partial Regex CalendarRegex();

    [GeneratedRegex(@"\b(?:за|в|с(?:\s+начала)?)\s+(?<from>[а-я]+)(?:\s+(?<startYear>[0-9]{4}))?(?:\s*[-–—]\s*|\s+(?:по|(?<until>до))\s+)(?<to>[а-я]+)(?:\s+(?<endYear>[0-9]{4}))?\b")]
    private static partial Regex MonthRangeRegex();

    [GeneratedRegex(@"\b(?:за|(?<in>в))\s+(?<month>[а-я]+)(?:\s+(?<year>[0-9]{4}))?\b")]
    private static partial Regex MonthRegex();

    [GeneratedRegex(@"\bв\s+(?:этом|текущем|(?<previous>прошлом))\s+году\b")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"\b(?:(?<since>с|со)\s+)?(?<day>сегодня|вчера|позавчера)\b")]
    private static partial Regex DayRegex();

    [GeneratedRegex(@"\bс\s+(?<from>\d{1,2}:\d\d)(?:\s+(?:до|по)\s+(?<to>\d{1,2}:\d\d))?\b")]
    private static partial Regex HoursRegex();

    [GeneratedRegex(@"\bс\s+([0-9]{1,2})\s+(до|по)\s+([0-9]{1,2})\s+([а-я]+(?: [0-9]{4})?)\b")]
    private static partial Regex SharedMonthRegex();

    private const string DatePattern = @"(?:\d{4}-\d\d-\d\d|\d{1,2}\.\d{1,2}(?:\.\d{4})?|\d{1,2} [а-я]+(?: \d{4})?)";

    private const string EndDatePattern = @"(?:\s+(?:до|(?<inclusive>по))\s+(?<to>" + DatePattern + @"))?\b(?!\s+(?:до|по)\s+\d|\s+\d{1,2}:)";

    [GeneratedRegex(@"\b(?:с|(?<single>за))\s+(?<from>" + DatePattern + ")" + EndDatePattern)]
    private static partial Regex DatesRegex();
}
