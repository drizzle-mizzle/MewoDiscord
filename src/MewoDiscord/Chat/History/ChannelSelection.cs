using System.Text.RegularExpressions;

namespace MewoDiscord.Chat.History;

internal enum ChannelScope { Current, Selected, All, Public }

internal enum AccessRoute { Direct, Preview, Unavailable, VerifyFailed }

internal sealed partial record ChannelSelection(ChannelScope Scope, ulong[] Ids)
{
    internal static readonly ChannelSelection Local = new(ChannelScope.Current, []);
    internal bool Explicit => Scope != ChannelScope.Current;
    internal bool Includes(ulong id) => Scope != ChannelScope.Selected || Ids.Contains(id);

    internal static ChannelSelection Parse(string text, IEnumerable<ReportChannel> channels, ulong current = 0)
    {
        HashSet<ulong> ids = [];
        var input = NarrativeRegex().Replace(IgnoredRegex().Replace(text, " "), " ");
        if (LocalOnly(input))
        {
            return Local;
        }

        var candidates = new Lazy<ILookup<string, ReportChannel>>(() =>
            channels.ToLookup(item => item.Name, StringComparer.OrdinalIgnoreCase));
        foreach (Match match in TargetRegex().Matches(input))
        {
            var name = match.Groups["target"].Value.TrimEnd('.', ',', '!', '?', ')', '»', '"');
            if (ulong.TryParse(name, out var number))
            {
                ids.Add(number);
                continue;
            }

            var found = candidates.Value[name].Take(2).ToArray();
            if (match.Groups["bare"].Success && found.Length == 0)
            {
                continue;
            }

            ids.Add(found is [var channel] ? channel.Id : 0);
        }

        if (ids.Count == 1 && current != 0 && ids.Contains(current))
        {
            return Local;
        }

        if (ids.Count > 0)
        {
            return new(ChannelScope.Selected, [.. ids.Order()]);
        }

        if (ChannelReports.PublicOnly(input))
        {
            return new(ChannelScope.Public, []);
        }

        return ChannelReports.GroupRequested(input) || ChannelReports.IsPreview(input)
            ? new(ChannelScope.All, []) : Local;
    }

    [GeneratedRegex(@"(?m)^\s*>[^\r\n]*|<@(?:[!&])?\d+>|https?://\S+|`[^`]*`|«[^»]*»|""[^""]*""", RegexOptions.IgnoreCase)]
    private static partial Regex IgnoredRegex();

    internal static bool LocalOnly(string text) => LocalRegex().IsMatch(text);

    [GeneratedRegex(@"\b(?:только\s+(?:тут|здесь|в (?:этом|текущем) канале)|в (?:этом|текущем) канале только)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LocalRegex();

    [GeneratedRegex(@"\bв\s+(?:другом|ином|соседнем|прошлом)\s+канале\b|\bв\s+(?:канале\s+)?(?:<#\d+>|#\S+)\s+(?:ты\s+)?(?:сразу\s+)?(?:наш[её]л|искал)\w*", RegexOptions.IgnoreCase)]
    private static partial Regex NarrativeRegex();

    // Упоминание пользователя, ID сообщения и слово из темы поиска не задают область чтения.
    [GeneratedRegex(@"<#(?<target>\d+)>|(?<![\w<])#(?<target>[^\s,;!?<>]+)|" +
        @"\b(?:канал(?:е|а|у|ом|ах|ов|ы)?|channels?)\s+(?:id\s*[:=]?\s*)?(?<target>\d{17,20})\b|" +
        @"\b(?:в|из|по|in)\s+(?<target>\d{17,20})\b|" +
        @"(?<!этом )(?<!этого )(?<!текущем )(?<!текущего )(?<!всех )(?<!каком )(?<!какого )" +
        @"\b(?:канал[ае]?|channel)\s+(?!(?:за|с|в|по|о|и|для|тоже|на|от|из|это[тм]|for|in)\b)(?<target>[^\s,;!?<>#]+)|" +
        @"\b(?<bare>в|из|in)\s+(?!(?:канал\w*|этом|текущем|всех|all|channels?)\b)(?<target>[\p{L}][\p{L}\d_-]*)",
        RegexOptions.IgnoreCase)]
    private static partial Regex TargetRegex();
}
