using System.Globalization;
using System.Text.RegularExpressions;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.History;

internal static partial class ReportLayout
{
    private static readonly CultureInfo _russian = CultureInfo.GetCultureInfo("ru-RU");

    internal static string Sections(string text, SortedSet<string> months)
    {
        if (months.Count < 2)
        {
            return text;
        }

        var headings = MonthHeading().Matches(text);
        if (headings.Count == 0 || headings.Any(match => !months.Contains(match.Groups[1].Value)))
        {
            return text;
        }

        var sections = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = 0; i < headings.Count; i++)
        {
            var heading = headings[i];
            var key = heading.Groups[1].Value;
            var end = i + 1 == headings.Count ? text.Length : headings[i + 1].Index;
            var body = text[(heading.Index + heading.Length)..end].Trim();
            if (body.Length == 0)
            {
                return text;
            }

            if (!sections.TryGetValue(key, out var parts))
            {
                parts = [];
                sections.Add(key, parts);
            }

            parts.Add(body);
        }

        var blocks = sections.Select(pair =>
        {
            var date = DateTime.ParseExact(pair.Key, "yyyy-MM", CultureInfo.InvariantCulture);
            var title = _russian.TextInfo.ToTitleCase(date.ToString("MMMM yyyy", _russian));
            return $"### {title}\n{string.Join('\n', pair.Value)}";
        });
        return text[..headings[0].Index] + string.Join("\n\n", blocks);
    }

    internal static List<string> Split(string text, int limit = 2000)
    {
        var chunks = BotLogger.SplitMessage(text, limit);
        for (var i = 0; i < chunks.Count - 1; i++)
        {
            var start = chunks[i].LastIndexOf("\n### ", StringComparison.Ordinal);
            if (start < 1 || chunks[i].AsSpan(start + 1).Contains('\n'))
            {
                continue;
            }

            var heading = chunks[i][(start + 1)..];
            var next = BotLogger.SplitMessage(heading + "\n" + chunks[i + 1], limit);
            if (next[0] == heading)
            {
                continue;
            }

            chunks[i] = chunks[i][..start].TrimEnd();
            chunks.RemoveAt(i + 1);
            chunks.InsertRange(i + 1, next);
        }

        return chunks;
    }

    internal static string Timestamp(string value) =>
        DateTimeOffset.ParseExact(value, "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)
            .ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^### [ \t]*(\d{4}-\d{2})[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex MonthHeading();
}
