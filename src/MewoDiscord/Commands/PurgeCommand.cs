using System.Globalization;
using Discord;
using Discord.Interactions;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Commands;

[Group("purge", "Удаление сообщений в канале")]
[DefaultMemberPermissions(GuildPermission.Administrator)]
public class PurgeCommand : InteractionModuleBase<SocketInteractionContext>
{
    private const int MaxScannedMessages = 1000;
    private const int MaxAgeDays = 14;

    [SlashCommand("by-count", "Удалить последние N сообщений")]
    public async Task ByCount(
        [Summary("count", "Сколько сообщений удалить (1–100)")]
        [MinValue(1), MaxValue(100)]
        int count,
        [Summary("user", "Удалить только сообщения этого пользователя")]
        IUser? user = null)
    {
        if (Context.Channel is not ITextChannel textChannel)
        {
            await RespondAsync(embed: BotEmbeds.Error(BotMessages.PurgeNotTextChannel()), ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);

        var cutoff = DateTimeOffset.UtcNow.AddDays(-MaxAgeDays);
        List<ulong> deletable;
        int scanned;
        bool exhausted;

        try
        {
            (deletable, scanned, exhausted) = user is null
                ? await TakeLatestAsync(textChannel, count, cutoff)
                : await CollectFromUserAsync(textChannel, user, count, cutoff);
        }
        catch (Exception ex)
        {
            await ReportReadFailureAsync("by-count", textChannel, ex);
            return;
        }

        if (!await DeleteAsync("by-count", textChannel, deletable))
        {
            return;
        }

        var reply = BotMessages.PurgeDone(deletable.Count);
        var incomplete = false;

        if (user is not null)
        {
            if (deletable.Count == count || exhausted)
            {
                reply += "\n" + BotMessages.PurgeScanned(scanned);
            }

            if (deletable.Count < count)
            {
                reply += "\n" + (exhausted
                    ? BotMessages.PurgeScanStopped(deletable.Count, count)
                    : BotMessages.PurgeScanLimit(deletable.Count, count, scanned));

                incomplete = true;
            }
        }
        else if (scanned > deletable.Count)
        {
            reply += "\n" + BotMessages.PurgeTooOld(scanned - deletable.Count);
            incomplete = true;
        }

        var embed = incomplete ? BotEmbeds.Warning(reply) : BotEmbeds.Success(reply);

        BotLogger.LogCommand(
            "/purge by-count — {User} удалил {Count} сообщений в #{Channel} (просмотрено {Scanned})",
            Context.User.Username, deletable.Count, textChannel.Name, scanned);

        await FollowupAsync(embed: embed, ephemeral: true);
    }

    [SlashCommand("by-time", "Удалить сообщения за указанный период")]
    public async Task ByTime(
        [Summary("from", "Начало периода (формат: yyyy-MM-dd HH:mm)")]
        string from,
        [Summary("user", "Удалить только сообщения этого пользователя")]
        IUser? user = null,
        [Summary("to", "Последняя минута включительно (yyyy-MM-dd HH:mm), по умолчанию — сейчас")]
        string? to = null)
    {
        if (Context.Channel is not ITextChannel textChannel)
        {
            await RespondAsync(embed: BotEmbeds.Error(BotMessages.PurgeNotTextChannel()), ephemeral: true);
            return;
        }

        var error = ParsePeriod(from, to, AppConfig.LocalTimeZone, DateTimeOffset.UtcNow, out var period);

        if (error != PeriodError.None)
        {
            var reason = error switch
            {
                PeriodError.TimeZone => BotMessages.PurgeBadTimeZone(),
                PeriodError.LocalTime => BotMessages.PurgeInvalidLocalTime(),
                PeriodError.Order => BotMessages.PurgeBadPeriod(),
                _ => BotMessages.PurgeBadDateFormat()
            };

            await RespondAsync(embed: BotEmbeds.Error(reason), ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        List<ulong> ids;

        try
        {
            ids = await CollectPeriodAsync(textChannel, user?.Id, period);
        }
        catch (Exception ex)
        {
            await ReportReadFailureAsync("by-time", textChannel, ex);
            return;
        }

        if (!await DeleteAsync("by-time", textChannel, ids))
        {
            return;
        }

        var reply = BotMessages.PurgeDone(ids.Count);

        if (period.Clamped)
        {
            reply += "\n" + BotMessages.PurgePeriodClamped();
        }

        BotLogger.LogCommand("/purge by-time — {User} удалил {Count} сообщений в #{Channel}", Context.User.Username, ids.Count, textChannel.Name);
        await FollowupAsync(embed: period.Clamped ? BotEmbeds.Warning(reply) : BotEmbeds.Success(reply), ephemeral: true);
    }

    internal enum PeriodError
    {
        None,
        TimeZone,
        Format,
        LocalTime,
        Order
    }

    internal readonly record struct Period(DateTimeOffset Start, DateTimeOffset EndExclusive, bool Clamped)
    {
        internal bool Contains(DateTimeOffset time) => time >= Start && time < EndExclusive;
    }

    internal static PeriodError ParsePeriod(string from, string? to, string zoneId, DateTimeOffset now, out Period period)
    {
        period = default;

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone))
        {
            return PeriodError.TimeZone;
        }

        const string format = "yyyy-MM-dd HH:mm";
        var toLocal = default(DateTime);

        if (!DateTime.TryParseExact(from, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fromLocal)
            || (to != null && !DateTime.TryParseExact(to, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out toLocal)))
        {
            return PeriodError.Format;
        }

        if (zone.IsInvalidTime(fromLocal) || zone.IsAmbiguousTime(fromLocal)
            || (to != null && (zone.IsInvalidTime(toLocal) || zone.IsAmbiguousTime(toLocal))))
        {
            return PeriodError.LocalTime;
        }

        DateTimeOffset start = TimeZoneInfo.ConvertTimeToUtc(fromLocal, zone);
        DateTimeOffset end = to == null ? now : TimeZoneInfo.ConvertTimeToUtc(toLocal, zone);

        if (start > end || start > now)
        {
            return PeriodError.Order;
        }

        // Последняя минута входит целиком, но новые сообщения во время поиска не удаляем.
        var endExclusive = end <= now.AddMinutes(-1) ? end.AddMinutes(1) : now;
        var cutoff = now.AddDays(-MaxAgeDays);
        period = new Period(start < cutoff ? cutoff : start, endExclusive, start < cutoff);
        return PeriodError.None;
    }

    private static async Task<List<ulong>> CollectPeriodAsync(ITextChannel channel, ulong? userId, Period period)
    {
        var ids = new List<ulong>();

        if (period.Start >= period.EndExclusive)
        {
            return ids;
        }

        var cursor = SnowflakeUtils.ToSnowflake(period.Start) - 1;

        while (true)
        {
            var page = (await channel.GetMessagesAsync(cursor, Direction.After, DiscordConfig.MaxMessagesPerBatch)
                .FlattenAsync()).ToList();

            foreach (var message in page)
            {
                if (period.Contains(message.CreatedAt) && (userId == null || message.Author.Id == userId))
                {
                    ids.Add(message.Id);
                }
            }

            if (page.Count < DiscordConfig.MaxMessagesPerBatch || page.Any(m => m.CreatedAt >= period.EndExclusive))
            {
                return ids;
            }

            cursor = page.Max(m => m.Id);
        }
    }

    private static async Task<(List<ulong> Deletable, int Scanned, bool Exhausted)> TakeLatestAsync(
        ITextChannel channel, int count, DateTimeOffset cutoff)
    {
        var messages = (await channel.GetMessagesAsync(count).FlattenAsync()).ToList();
        var deletable = messages.Where(m => m.CreatedAt > cutoff).Select(m => m.Id).ToList();

        return (deletable, messages.Count, messages.Count < count);
    }

    private static async Task<(List<ulong> Deletable, int Scanned, bool Exhausted)> CollectFromUserAsync(
        ITextChannel channel, IUser user, int count, DateTimeOffset cutoff)
    {
        var collected = new List<ulong>(count);
        var scanned = 0;
        ulong? oldestSeen = null;
        var exhausted = false;

        while (collected.Count < count && scanned < MaxScannedMessages)
        {
            var page = (oldestSeen == null
                ? await channel.GetMessagesAsync(DiscordConfig.MaxMessagesPerBatch).FlattenAsync()
                : await channel.GetMessagesAsync(oldestSeen.Value, Direction.Before, DiscordConfig.MaxMessagesPerBatch).FlattenAsync())
                .ToList();

            if (page.Count == 0)
            {
                exhausted = true;
                break;
            }

            foreach (var message in page)
            {
                scanned++;

                if (message.CreatedAt <= cutoff)
                {
                    exhausted = true;
                    break;
                }

                if (message.Author.Id == user.Id)
                {
                    collected.Add(message.Id);

                    if (collected.Count == count)
                    {
                        break;
                    }
                }
            }

            if (exhausted || page.Count < DiscordConfig.MaxMessagesPerBatch)
            {
                exhausted = true;
                break;
            }

            oldestSeen = page[^1].Id;
        }

        return (collected, scanned, exhausted);
    }

    private async Task ReportReadFailureAsync(string command, ITextChannel channel, Exception ex)
    {
        BotLogger.LogCommand("/purge {Command} — {User}, канал {Channel}: ошибка чтения {ErrorType}, удалено 0",
            command, Context.User.Username, channel.Id, ex.GetType().Name);
        await FollowupAsync(embed: BotEmbeds.Error(BotMessages.PurgeReadFailed()), ephemeral: true);
    }

    private async Task<bool> DeleteAsync(string command, ITextChannel channel, List<ulong> ids)
    {
        var (deleted, error) = await DeleteBatchesAsync(ids, batch => batch.Length == 1
            ? channel.DeleteMessageAsync(batch[0])
            : channel.DeleteMessagesAsync(batch));

        if (error == null)
        {
            return true;
        }

        BotLogger.LogCommand("/purge {Command} — {User}, канал {Channel}: удалено {Deleted} из {Selected}, ошибка {ErrorType}",
            command, Context.User.Username, channel.Id, deleted, ids.Count, error.GetType().Name);

        var text = error is Discord.Net.HttpException { HttpCode: System.Net.HttpStatusCode.Forbidden }
            ? BotMessages.PurgeNoPermission()
            : BotMessages.PurgeFailed();

        if (deleted > 0)
        {
            text = BotMessages.PurgePartial(deleted, ids.Count) + "\n" + text;
        }

        await FollowupAsync(embed: BotEmbeds.Error(text), ephemeral: true);
        return false;
    }

    internal static async Task<(int Deleted, Exception? Error)> DeleteBatchesAsync(
        IEnumerable<ulong> ids, Func<ulong[], Task> delete)
    {
        var deleted = 0;

        foreach (var batch in ids.Chunk(DiscordConfig.MaxMessagesPerBatch))
        {
            try
            {
                await delete(batch);
                deleted += batch.Length;
            }
            catch (Exception ex)
            {
                return (deleted, ex);
            }
        }

        return (deleted, null);
    }
}
