using System.Text.RegularExpressions;

namespace MewoDiscord.Chat.History;

internal sealed partial record MessageSearch(ulong Requester, DateTimeOffset At, string Query, HistoryPeriod? Period,
    ulong? Author, ChannelSelection Selection, int Offset, ulong[]? Dependencies = null, ulong? Before = null,
    bool Oldest = false, ulong? After = null, ulong? Ceiling = null, int Hits = 0, bool More = true,
    bool Incomplete = false, ulong? Earliest = null, MessageSearch[]? Alternatives = null)
{
    internal IEnumerable<MessageSearch> Variants => new[] { this }.Concat(Alternatives ?? []);

    internal static MessageSearch? Recent(MessageSearch? last, ulong requester, DateTimeOffset at) =>
        last != null && last.Requester == requester && at >= last.At && at - last.At <= TimeSpan.FromMinutes(10) ? last : null;

    internal MessageSearch Restart(ChannelSelection scope) => new(Requester, At, Query, Period, Author, scope, 0, Dependencies, Oldest: Oldest);

    internal static MessageSearch? Continuation(MessageSearch? last, ulong requester, DateTimeOffset at, ulong? reply,
        ulong anchor, string text, ChannelSelection selection)
    {
        if (last == null || last.Requester != requester || at < last.At || at - last.At > TimeSpan.FromMinutes(10) ||
            reply != null && reply != anchor || ChannelReports.WantsSummary(text) || ChannelReports.IsPreview(text))
        {
            return null;
        }

        if (ChannelSelection.LocalOnly(text))
        {
            return last.Restart(ChannelSelection.Local);
        }

        if (selection.Explicit && AdditionalRegex().IsMatch(text))
        {
            return last.Restart(selection);
        }

        if (selection.Explicit)
        {
            return null;
        }

        if (EarlierRegex().IsMatch(text) && last.Earliest != null)
        {
            return last.Restart(last.Selection) with { Ceiling = last.Earliest, Oldest = true };
        }

        if (!NextRegex().IsMatch(text))
        {
            return null;
        }

        var active = last.Variants.FirstOrDefault(v => v.More);
        return active == null || active == last ? active : active with
        {
            Dependencies = last.Dependencies,
            Alternatives = [.. last.Variants.Where(v => v != active).Select(v => v with { Alternatives = null })]
        };
    }

    [GeneratedRegex(@"(?:\b(?:тоже|также|там\s+же|аналогично|ещ[её]\s+в)\b|^\s*(?:<@!?\d+>\s*)?(?:а|и)\s+(?:в|по)\s)", RegexOptions.IgnoreCase)]
    private static partial Regex AdditionalRegex();

    [GeneratedRegex(@"^\s*(?:<@!?\d+>\s*)?(?:(?:поищи|ищи|посмотри)\s+)?(?:давай|дальше|продолжай|продолжи поиск|следующую страницу)[\s.!?]*$", RegexOptions.IgnoreCase)]
    private static partial Regex NextRegex();

    [GeneratedRegex(@"^\s*(?:<@!?\d+>\s*)?(?:там\s+)?(?:ещ[её]\s+)?раньше(?:\s+было)?[\s.!?]*$", RegexOptions.IgnoreCase)]
    private static partial Regex EarlierRegex();
}
