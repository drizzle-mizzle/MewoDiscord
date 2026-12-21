using System.Runtime.CompilerServices;
using System.Text;
using Discord;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.History;

internal sealed partial class ChannelHistory
{
    internal Func<bool>? CheckLocalAccess { get; init; }
    internal string Query => query;
    internal ulong ChannelId => channelId;
    internal string? ReportStart => _period is { } period ? clock!.Format(period.Start) : null;
    internal string? ReportEnd => _period is { } period ? clock!.Format(period.End) : null;
    internal string LinkPrefix => $"https://discord.com/channels/{guildId}/";
    internal ulong RequesterId { get; init; }

    internal async Task<ReportResult> ReportAsync(ReportJob job, int bytes, bool statistics,
        Func<string, CancellationToken, Task<string>> summarize, Func<bool> allowed, bool direct)
    {
        if (_period == null || clock == null || !allowed())
        {
            throw new InvalidOperationException();
        }

        var result = new ReportResult();
        var rows = new List<string>();
        var size = 0;
        DateTimeOffset? previous = null;
        await using var reducer = new ReportReducer(job, summarize, allowed, query, PeriodHint!, channelId);
        await foreach (var item in StreamPeriodAsync(job, result, allowed, job.Token))
        {
            var time = SnowflakeUtils.FromSnowflake(item.Id);
            string row;
            try
            {
                row = statistics ? "" : item.Describe(true, clock);
            }
            catch (Exception ex) when (ex is NullReferenceException or ArgumentException or FormatException)
            {
                result.Partial = true;
                BotLogger.Warning("Чат: пропущено сообщение {MessageId} при подготовке сводки ({ErrorType}, {Method})",
                    item.Id, ex.GetType().Name, ex.TargetSite?.Name ?? "?");
                if (!job.Take(time))
                {
                    break;
                }

                continue;
            }

            var length = Encoding.UTF8.GetByteCount(row) + 1;
            var gap = size >= ReportReducer.BatchBytes * 4 / 5 && previous - time >= TimeSpan.FromHours(2);
            if (!statistics && (rows.Count == 500 || size + length > ReportReducer.BatchBytes || gap))
            {
                await reducer.PushAsync(JoinRows());
                size = 0;
            }

            if (!statistics && rows.Count == 0 && !job.ReservePart())
            {
                result.Partial = true;
                break;
            }

            if (!job.Take(time))
            {
                result.Partial = true;
                break;
            }

            result.Add(item, clock);
            if (!statistics)
            {
                rows.Add(row);
                size += length;
                previous = time;
            }
        }

        job.Token.ThrowIfCancellationRequested();
        if (!allowed())
        {
            throw new UnauthorizedAccessException();
        }

        if (result.Count == 0)
        {
            result.Text = result.Partial ? "[not scanned]" : "[no messages]";
        }
        else if (statistics)
        {
            result.Text = result.Statistics(bytes);
        }
        else if (direct && reducer.Empty && size <= bytes)
        {
            result.Text = JoinRows();
        }
        else
        {
            if (rows.Count > 0)
            {
                await reducer.PushAsync(JoinRows());
            }

            result.Text = await reducer.FinishAsync(bytes);
            result.Partial |= reducer.Incomplete;
        }

        return result;

        string JoinRows()
        {
            rows.Reverse();
            var text = string.Join('\n', rows);
            rows.Clear();
            return text;
        }
    }

    private async IAsyncEnumerable<ChannelMessage> StreamPeriodAsync(ReportJob job, ReportResult result,
        Func<bool> allowed, [EnumeratorCancellation] CancellationToken token)
    {
        var period = _period!.Value;
        var lower = SnowflakeUtils.ToSnowflake(period.Start);
        var before = Math.Min(_current, SnowflakeUtils.ToSnowflake(period.End));
        while (before > lower)
        {
            token.ThrowIfCancellationRequested();
            if (!allowed())
            {
                throw new UnauthorizedAccessException();
            }

            var count = Math.Min(DiscordConfig.MaxMessagesPerBatch, job.Remaining + 1);
            IReadOnlyList<ChannelMessage> batch;
            try
            {
                batch = await page(before, count).WaitAsync(token);
            }
            catch (Exception ex) when (result.Count > 0 && !token.IsCancellationRequested)
            {
                BotLogger.Warning("Чат: сводка прервана при чтении страницы ({ErrorType})", ex.GetType().Name);
                result.Partial = true;
                yield break;
            }

            var items = batch.Where(item => item.Id < before).DistinctBy(item => item.Id)
                .OrderByDescending(item => item.Id).Take(count).ToArray();
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (item.Id < lower)
                {
                    yield break;
                }

                yield return item;
            }

            if (items.Length < count || items[^1].Id <= lower)
            {
                yield break;
            }

            before = items[^1].Id;
        }
    }
}
