using System.Globalization;
using System.Text.RegularExpressions;

namespace MewoDiscord.Media.Analysis;

internal static partial class VideoTimeParser
{
    internal static int? Index(string text)
    {
        var match = NumberRegex().Match(text);
        if (!match.Success)
        {
            return null;
        }

        return (match.Groups[2].Success ? match.Groups[2].Value : match.Groups[1].Value.ToLowerInvariant()) switch
        {
            "перв" => 0,
            "втор" => 1,
            "трет" => 2,
            var value => int.Parse(value, CultureInfo.InvariantCulture) - 1
        };
    }

    internal static VideoWindow? Parse(string text, double duration, VideoWindow? last)
    {
        var query = text.ToLowerInvariant().Replace('ё', 'е');
        var range = RangeRegex().Match(query);
        if (range.Success)
        {
            var a = Seconds(range.Groups[1].Value);
            var b = Seconds(range.Groups[2].Value);
            return new VideoWindow(a, b > a ? b : -1);
        }

        var offset = OffsetRegex().Match(query);
        if (offset.Success && last != null)
        {
            var step = Value(offset.Groups[1].Value, 2);
            var length = last.End - last.Start;
            var start = Math.Clamp(last.Start + (offset.Groups[2].Value == "раньше" ? -step : step), 0,
                Math.Max(0, duration - Math.Max(length, 0.001)));
            return new VideoWindow(start, Math.Min(duration, start + length), last.Region);
        }

        var edge = EdgeRegex().Match(query);
        if (edge.Success && (edge.Groups[2].Success || edge.Groups[1].Value is "начале" or "конце"))
        {
            var length = Math.Min(duration, Value(edge.Groups[2].Value, 5));
            return edge.Groups[1].Value.StartsWith("послед", StringComparison.Ordinal) || edge.Groups[1].Value == "конце"
                ? new VideoWindow(duration - length, duration)
                : new VideoWindow(0, length);
        }

        var region = Region(query);
        var instant = InstantRegex().Match(query);
        if (instant.Success)
        {
            var time = Seconds(instant.Groups[1].Value);
            return new VideoWindow(time, time, region);
        }

        if (region != null && last is { IsFrame: true })
        {
            return last with { Region = region };
        }

        return null;
    }

    private static double Value(string raw, double fallback) => raw switch
    {
        "одну" => 1,
        "две" or "пару" => 2,
        "три" => 3,
        "четыре" => 4,
        "пять" => 5,
        "десять" => 10,
        "" => fallback,
        _ => double.Parse(raw.Replace(',', '.'), CultureInfo.InvariantCulture)
    };

    private static double Seconds(string raw)
    {
        var parts = raw.Split(':');
        var seconds = 0d;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = Value(parts[i], 0);
            if (i > 0 && part >= 60)
            {
                return double.NaN;
            }

            seconds = seconds * 60 + part;
        }

        return seconds;
    }

    private static string? Region(string text)
    {
        var side = text.Contains("справа") || text.Contains("правом") ? "r"
            : text.Contains("слева") || text.Contains("левом") ? "l" : null;
        if (side == null)
        {
            return null;
        }

        return text.Contains("верх") ? "t" + side : text.Contains("низ") || text.Contains("нижн") ? "b" + side : null;
    }

    private const string Time = @"((?:[0-9]{1,3}:){0,2}[0-9]{1,5}(?:[.,][0-9]{1,3})?)";
    private const string Unit = @"(?:с|сек\w*|s|seconds?)\b";
    private const string Count = @"([0-9]{1,4}|одну|две|три|четыре|пять|десять|пару)";

    [GeneratedRegex(@"\b(?:(перв|втор|трет)\w*\s+(?:видео|ролик\w*|гиф\w*)|(?:видео|ролик\w*)\s+№?([0-9]{1,2})(?![\d:.-]|\s*(?:сек|по\b|до\b|[–—-])))", RegexOptions.IgnoreCase)]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"(?<![\d:.-])(?=(?:[0-9]+:|[\d.,]+\s*(?:-|–|—|по|до)\s*[\d.,]+\s*" + Unit + "))" +
        Time + @"\s*(?:-|–|—|по|до)\s*" + Time + @"(?![\d:])")]
    private static partial Regex RangeRegex();

    [GeneratedRegex(@"(?<![\d:.-])(?=(?:[0-9]+:|[\d.,]+(?:-?(?:й|я|ю|ой|ую))?\s*" + Unit + "))" + Time + @"(?![\d:])")]
    private static partial Regex InstantRegex();

    [GeneratedRegex(@"(?:" + Count + @"\s*" + Unit + @"\s+)?\b(раньше|позже)\b")]
    private static partial Regex OffsetRegex();

    [GeneratedRegex(@"\b(последн\w*|первые|первых|начале|конце)\b(?:\s+" + Count + @"\s*" + Unit + ")?")]
    private static partial Regex EdgeRegex();
}
