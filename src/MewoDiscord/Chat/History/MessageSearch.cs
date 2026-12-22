using System.Text.RegularExpressions;

namespace MewoDiscord.Chat.History;

internal sealed partial record MessageSearch(ulong Requester, DateTimeOffset At, string Query, HistoryPeriod? Period,
    ulong? Author, ChannelSelection Selection, int Offset, ulong[]? Dependencies = null, ulong? Before = null)
{
    internal static MessageSearch? Continuation(MessageSearch? last, ulong requester, DateTimeOffset at, ulong? reply,
        ulong anchor, string text, ChannelSelection selection)
    {
        if (last == null || last.Requester != requester || at < last.At || at - last.At > TimeSpan.FromMinutes(10) ||
            reply != null && reply != anchor || ChannelReports.WantsSummary(text) || ChannelReports.IsPreview(text))
        {
            return null;
        }

        if (selection.Explicit && AdditionalRegex().IsMatch(text))
        {
            return last with { Selection = selection, Offset = 0, Before = null };
        }

        return !selection.Explicit && NextRegex().IsMatch(text) ? last : null;
    }

    [GeneratedRegex(@"(?:\b(?:тоже|также|там\s+же|аналогично|ещ[её]\s+в)\b|^\s*(?:<@!?\d+>\s*)?(?:а|и)\s+(?:в|по)\s)", RegexOptions.IgnoreCase)]
    private static partial Regex AdditionalRegex();

    [GeneratedRegex(@"^\s*(?:<@!?\d+>\s*)?(?:(?:поищи|ищи|посмотри)\s+)?(?:дальше|продолжай|продолжи поиск|следующую страницу)[\s.!?]*$", RegexOptions.IgnoreCase)]
    private static partial Regex NextRegex();
}
