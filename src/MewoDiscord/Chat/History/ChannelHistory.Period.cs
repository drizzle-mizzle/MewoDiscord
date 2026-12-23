using MewoDiscord.Chat.Audit;
using System.Text;
using Discord;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.History;

internal sealed partial class ChannelHistory
{
    private const int MinExcerptBytes = 80;
    private const int HeaderBytes = 512;

    private readonly HistoryPeriod? _explicitPeriod = repeat?.Period ?? (context?.Replay == null ? clock?.Parse(query) : null);
    private HistoryPeriod? _period => _explicitPeriod ?? context?.SelectedPeriod;
    private bool _periodRead;

    internal bool CanSummarize => !_periodRead && _period != null && _historyEnabled;
    internal bool CanReadPeriod => CanSummarize && _remaining > 0;

    internal string? PeriodHint => _period is { } period
        ? $"[requested period: {clock!.Format(period.Start)} to {clock.Format(period.End)}, end exclusive]"
        : null;

    internal int PeriodMessages { get; private set; }

    internal string? PartialCoverage { get; private set; }

    internal async Task<string> ReadPeriodAsync(int byteLimit)
    {
        if (!CanReadPeriod || _period is not { } period || clock == null)
        {
            return Result(AuditCode.Unavailable, "[period unavailable]");
        }

        _periodRead = true;
        var lower = SnowflakeUtils.ToSnowflake(period.Start);
        var before = Math.Min(_current, SnowflakeUtils.ToSnowflake(period.End));
        var selected = new List<ChannelMessage>();
        var status = "complete";
        var bytes = byteLimit - HeaderBytes;

        // Один лишний элемент отличает точное совпадение с лимитом от неполной выборки.
        while (before > lower)
        {
            var count = BatchSize(before, Math.Min(DiscordConfig.MaxMessagesPerBatch, _remaining + 1));
            IReadOnlyList<ChannelMessage> batch;
            try
            {
                batch = await BatchAsync(before, count);
            }
            catch (Exception ex) when (selected.Count > 0)
            {
                BotLogger.Warning("Чат: не удалось дочитать период ({ErrorType})", ex.GetType().Name);
                status = "partial: Discord unavailable";
                break;
            }

            var items = batch.Where(item => item.Id < before).DistinctBy(item => item.Id)
                .OrderByDescending(item => item.Id).Take(count).ToArray();
            foreach (var item in items.TakeWhile(item => item.Id >= lower))
            {
                if (_remaining == 0)
                {
                    status = "partial: message limit";
                    break;
                }

                var size = Encoding.UTF8.GetByteCount(item.Describe(false, clock, MinExcerptBytes)) + 1;
                if (size > bytes)
                {
                    status = "partial: text limit";
                    break;
                }

                bytes -= size;
                selected.Add(item);
                _messages[item.Id] = item;
                _remaining--;
            }

            if (status != "complete" || items.Length < count || items[^1].Id <= lower)
            {
                break;
            }

            before = items[^1].Id;
        }

        PeriodMessages = selected.Count;
        Audit?.Record(AuditStage.HistoryRead, count: selected.Count, source: channelId);
        selected.Reverse();
        var range = $"{clock.Format(period.Start)} to {clock.Format(period.End)}";
        var coverage = selected.Count == 0 ? "none" : clock.Format(SnowflakeUtils.FromSnowflake(selected[0].Id));
        if (status != "complete")
        {
            PartialCoverage = coverage;
        }

        var rows = new List<string>();
        var shortened = 0;
        for (var i = 0; i < selected.Count; i++)
        {
            var item = selected[i];
            var minimum = Encoding.UTF8.GetByteCount(ChatInputBudget.LimitText(item.Text, MinExcerptBytes));
            var allowance = minimum + (bytes / (selected.Count - i));
            var length = Encoding.UTF8.GetByteCount(item.Text);
            if (length > allowance || item.Truncated)
            {
                shortened++;
            }

            bytes -= Math.Min(length, allowance) - minimum;
            rows.Add(item.Describe(false, clock, allowance));
        }

        return $"[channel period: {range}, end exclusive; {status}; {rows.Count} messages, oldest first; " +
            $"oldest included: {coverage}; shortened texts: {shortened}]\n" + string.Join('\n', rows);
    }
}
