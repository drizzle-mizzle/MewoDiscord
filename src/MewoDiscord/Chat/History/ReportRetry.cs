using System.Text.RegularExpressions;
using MewoDiscord.DiscordUi;

namespace MewoDiscord.Chat.History;

internal sealed partial record ReportRetry(PendingReport Original, bool Repeat)
{
    internal static bool SamePeriod(string text) => SamePeriodRegex().IsMatch(text);

    [GeneratedRegex(@"\b(?:(?:тот|этот)\s+же\s+(?:период|срок|промежуток)|те\s+же\s+(?:дни|даты|месяцы)|same\s+(?:period|dates))\b", RegexOptions.IgnoreCase)]
    private static partial Regex SamePeriodRegex();

    internal static bool IsRepeat(string text, ulong botId) =>
        RepeatRegex().IsMatch(ChatGptSessionHandler.StripBotMention(text, botId));

    internal static ReportRetry? FromQuote(ulong requester, ulong channel, ulong botId, bool mentioned, bool repeat,
        ulong author, ulong source, string question, DateTimeOffset sent)
    {
        if (requester != author || channel != source ||
            !mentioned && (!repeat || !DiscordMentions.ExplicitUserIds(question).Contains(botId)) ||
            !ChannelReports.WantsSummary(question) || ChannelReports.IsPreview(question) ||
            ChannelClock.At(sent).Parse(question) is not { } period)
        {
            return null;
        }

        return new(new(requester, period, question), repeat);
    }

    [GeneratedRegex(@"^[\s,]*(?:пожалуйста[,\s]+)?(?:(?:давай|попробуй|сделай|повтори|переделай)(?:\s+сводку)?\s+)?(?:ещ[её]\s+раз|снова|заново|повтори|переделай)(?:\s+сводку)?(?:[,\s]+пожалуйста)?[\s.!?]*$", RegexOptions.IgnoreCase)]
    private static partial Regex RepeatRegex();
}
