using Discord;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Chat.Records;

namespace MewoDiscord.Chat.History;

internal enum TurnRoute { Direct, Reply, Mention, Continuation, Review }

internal sealed record TurnContext(ulong Guild, ulong Channel, string Session, ulong Actor, ulong Trigger, ulong? Quote,
    TurnRoute Route, CallerRequest Caller)
{
    internal DateTimeOffset At => SnowflakeUtils.FromSnowflake(Trigger);
    internal bool AuthorCanInstruct { get; init; } = true;
    internal bool HasRequest => Route != TurnRoute.Mention || Caller.MentionId != null;
    internal MemberFocus? Member { get; init; }
    internal CallerRequest? Replay { get; init; }
    internal string Query => Replay?.Original ?? Caller.Original;
    internal PendingReport? PeriodSource { get; init; }
    internal HistoryPeriod? SelectedPeriod { get; private set; }

    internal TurnContext WithPeriod(ChannelClock clock, IReadOnlyList<ChatGptClient.ChatTurn> turns, ulong anchor)
    {
        if (Replay != null)
        {
            return this with { SelectedPeriod = ChannelClock.At(SnowflakeUtils.FromSnowflake(Replay.Id)).Parse(Query) };
        }

        if (!HasRequest || clock.Parse(Query) != null)
        {
            return this;
        }

        var source = PreviousReport(turns, anchor);
        return this with { PeriodSource = source, SelectedPeriod = ReportRetry.SamePeriod(Query) ? source?.Period : null };
    }

    internal static CallerRequest? ReplayOf(ulong requester, ulong channel, ulong author, ulong source, ulong id,
        ulong bot, bool repeat, string text)
    {
        if (!repeat || requester != author || channel != source || !DiscordUi.DiscordMentions.ExplicitUserIds(text).Contains(bot) ||
            MemberTools.ExplicitWrite(text) || ChannelReports.WantsSummary(text))
        {
            return null;
        }

        return new(id, text, bot, 0);
    }

    internal bool SelectPeriod()
    {
        if (PeriodSource == null || !HasRequest)
        {
            return false;
        }

        SelectedPeriod = PeriodSource.Period;
        return true;
    }

    internal static bool Recent(DateTimeOffset now, DateTimeOffset then) =>
        now >= then && now - then <= TimeSpan.FromMinutes(10);

    internal bool Accepts(ulong owner, DateTimeOffset then, ulong anchor) =>
        HasRequest && Actor != 0 && Actor == owner && (Quote == null || Quote == anchor) && Recent(At, then);

    internal PendingReport? PreviousReport(IReadOnlyList<ChatGptClient.ChatTurn> turns, ulong anchor)
    {
        if (Route == TurnRoute.Review || !HasRequest)
        {
            return null;
        }

        foreach (var turn in turns.Reverse().Take(ChatGptClient.MaxHistoryTurns))
        {
            if (turn is { Role: "assistant", Trace: { Channels.Length: 0, PendingReport: { } report } trace } &&
                Accepts(report.Requester, trace.At, trace.ReplyId ?? anchor))
            {
                return report;
            }
        }

        return null;
    }

    internal async Task<ChannelMessage[]> CollectAsync(ulong start, int limit, Func<bool> allowed,
        Func<ulong, int, Task<IReadOnlyList<ChannelMessage>>> read)
    {
        if (Route != TurnRoute.Mention || limit <= 0 || !allowed())
        {
            return [];
        }

        var count = Math.Min(limit, ChannelHistory.PageSize);
        var page = await read(Trigger, count);
        if (!allowed())
        {
            throw new UnauthorizedAccessException();
        }

        var rows = page.Where(m => m.ChannelId == Channel && m.Id < Trigger)
            .DistinctBy(m => m.Id).OrderByDescending(m => m.Id).Take(count).ToArray();
        if (rows.Length > 0 && rows[0].Id > start)
        {
            Caller.Bind(rows[0], Actor, Channel);
        }

        return rows;
    }
}
