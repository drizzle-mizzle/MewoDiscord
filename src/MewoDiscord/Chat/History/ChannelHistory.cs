using System.Globalization;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.History;

internal sealed partial class ChannelHistory(
    ulong guildId, ulong channelId, ulong start, ulong current, int limit,
    Func<ulong, int, Task<IReadOnlyList<ChannelMessage>>> page,
    Func<ulong, Task<ChannelMessage?>> message,
    ChannelActivity[]? activity = null, HttpClient? client = null, ChannelClock? clock = null, string query = "",
    PendingReport? repeat = null)
{
    internal const int PageSize = 20;
    private readonly Dictionary<ulong, ChannelMessage?> _messages = [];
    private readonly VideoDownloadBudget _downloads = new(MaxInputFileBytes);
    private readonly ulong _current = current;
    private ulong _before = current;
    private int _remaining = limit;
    private bool _end;
    private int _lookups = 10;
    private int _images = 12;
    private int _sheets = 2;

    internal ChannelReports? Reports { get; init; }
    internal ChannelReports? Directory { get; init; }
    internal HashSet<ulong> Sources { get; } = [];
    internal ulong? QuotedId { get; init; }
    internal ulong GuildId => guildId;
    internal int Remaining => _remaining;
    internal int Lookups => _lookups;
    internal int ImageSlots => _images;
    internal int Sheets => _sheets;

    internal ChannelClock? Clock => clock;

    internal string Hint => ChannelActivity.Summary(activity ?? [], _before);

    internal bool More => !_end && _remaining > 0 && _before > start;

    internal bool CanInspect => _images > 0 && _sheets > 0 && _downloads.Remaining > 0;

    private static Func<bool> LocalAccess(SocketGuild guild, IGuildUser viewer, ulong target)
    {
        bool HasHistory(IGuildUser user) => ChatGptSessionVisibility.ResolveAccess(guild, user, target)
            is { Permissions: { ViewChannel: true, ReadMessageHistory: true } };

        return () => HasHistory(guild.GetUser(viewer.Id) ?? viewer) && HasHistory(guild.CurrentUser);
    }

    internal static RequestOptions HistoryOptions(CancellationToken token) => new()
    {
        Timeout = 30000,
        RetryMode = RetryMode.RetryRatelimit,
        CancelToken = token
    };

    internal static async Task<ChannelHistory?> CreateAsync(SocketUserMessage request, SocketGuild guild,
        DiscordSocketRestClient rest, ChatGptSessionStore.SessionEntry session, ReportRetry? retry, CancellationToken reportToken)
    {
        var count = AppConfig.ChatGptSettings.ChannelHistoryLimit;
        var id = request.Channel.Id;
        if (count == 0 || session.GuildId != guild.Id || session.ChannelId != id ||
            session.StartMessageId == 0 || request.Id <= session.StartMessageId ||
            request.Author is not IGuildUser viewer || viewer.GuildId != guild.Id ||
            ChatGptSessionVisibility.ResolveAccess(guild, guild.CurrentUser, id) is not { Permissions.ReadMessageHistory: true } ||
            !await ChatGptSessionVisibility.CanReadAsync(id, key => ChatGptSessionVisibility.ResolveAccess(guild, viewer, key),
                async key => await rest.GetChannelAsync(key, new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail }) is RestThreadChannel thread &&
                    thread.GuildId == guild.Id && (await thread.GetUserAsync(viewer.Id))?.Id == viewer.Id))
        {
            return null;
        }

        var cached = request.Channel.GetCachedMessages(request.Id, Direction.Before, 100);
        var recent = cached.Where(item => item.Id > session.LastMessageId && item.Id < request.Id)
            .Select(item => new ChannelActivity(item.Id, item.Author.Id, ChatMedia.Read(item).Files.Count))
            .Concat(session.Activity.Since(session.LastMessageId)).DistinctBy(item => item.Message).ToArray();
        var clock = ChannelClock.At(request.Timestamp);
        var repeat = retry is { Repeat: true } ? retry.Original : null;
        var query = repeat?.Question ?? request.Content;
        var reports = ChannelReports.Create(guild, viewer, id, query, (target, allowed, token) =>
            ForChannel(target, allowed, token, null, null));
        var local = ForChannel(id, _ => true, reportToken, recent, reports);
        if (retry is { Repeat: false })
        {
            local.BindQuotedReport(retry.Original);
        }

        return local;

        ChannelHistory ForChannel(ulong target, Func<RestGuildChannel, bool> allowed, CancellationToken token,
            ChannelActivity[]? activity, ChannelReports? crossChannel)
        {
            RestGuildChannel? channel = null;
            return new ChannelHistory(guild.Id, target, session.StartMessageId, request.Id, count, PageAsync, MessageAsync, activity,
                clock: clock, query: query, repeat: repeat)
            {
                ImagePage = crossChannel == null ? null : ImagePageAsync,
                SearchPage = crossChannel == null ? null : SearchAsync,
                AroundPage = crossChannel == null ? null : AroundAsync,
                Directory = crossChannel,
                Reports = ChannelReports.Requested(query) ? crossChannel : null,
                QuotedId = request.Reference?.MessageId.IsSpecified == true ? request.Reference.MessageId.Value : null,
                RequesterId = viewer.Id,
                ResolveAuthor = name => (guild.HasAllMembers ? guild.Users : request.MentionedUsers).Where(u => u.Username.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                        DiscordUi.DiscordMentions.DisplayNameOf(u).Equals(name, StringComparison.OrdinalIgnoreCase))
                    .Select(u => u.Id).Take(2).ToArray() is [var match] ? match : 0,
                CheckLocalAccess = LocalAccess(guild, viewer, target)
            };

            async Task<IRestMessageChannel> ChannelAsync()
            {
                channel ??= await rest.GetChannelAsync(target, HistoryOptions(token)) as RestGuildChannel;
                if (channel is not IRestMessageChannel messages || channel.Id != target || channel.GuildId != guild.Id)
                {
                    throw new InvalidOperationException();
                }

                if (!allowed(channel))
                {
                    throw new UnauthorizedAccessException();
                }

                return messages;
            }

            async Task<IEnumerable<IMessage>> FetchAsync(ulong before, int size)
            {
                var source = await ChannelAsync();
                var items = await source.GetMessagesAsync(before, Direction.Before, size, HistoryOptions(token)).FlattenAsync();
                return items.Where(item => item.Channel.Id == target && item.Id < before);
            }

            async Task<IReadOnlyList<ChannelMessage>> PageAsync(ulong before, int size) =>
                [.. (await FetchAsync(before, size)).Select(item => ChannelMessage.Read(item, guild))];

            async Task<MessageMatches> SearchAsync(SearchGuildMessages filters)
            {
                var result = await SearchDiscordAsync(guild, filters, token);
                if (result.IndexNotYetAvailable)
                {
                    return new([], 0, true);
                }

                return new([.. result.Messages.Where(item => item.Channel?.Id == target).Select(item => ChannelMessage.Read(item, guild))],
                    result.TotalResults, result.DoingDeepHistoricalIndex);
            }

            async Task<IReadOnlyList<ChannelMessage>> AroundAsync(ulong anchor, int size)
            {
                var source = await ChannelAsync();
                var items = await source.GetMessagesAsync(anchor, Direction.Around, size, HistoryOptions(token)).FlattenAsync();
                return [.. items.Where(item => item.Channel.Id == target).Select(item => ChannelMessage.Read(item, guild))];
            }

            async Task<IReadOnlyList<ChatMedia>> ImagePageAsync(ulong before, int size) =>
                [.. (await FetchAsync(before, size)).Select(ReadSearchMedia)];

            async Task<ChannelMessage?> MessageAsync(ulong key)
            {
                var source = await ChannelAsync();
                var item = await source.GetMessageAsync(key, HistoryOptions(token));
                return item?.Channel.Id == target && item.Id == key ? ChannelMessage.Read(item, guild) : null;
            }
        }
    }

    internal async Task<string> ReadPageAsync()
    {
        if (!More)
        {
            return "[history exhausted]";
        }

        var count = Math.Min(PageSize, _remaining);
        var items = (await page(_before, count)).Where(item => item.Id > start && item.Id < _before)
            .DistinctBy(item => item.Id).OrderByDescending(item => item.Id).Take(count).ToArray();
        _end = items.Length < count;
        _remaining -= items.Length;
        foreach (var item in items)
        {
            _messages[item.Id] = item;
            _before = item.Id;
        }

        var status = More ? $"up to {_remaining} older messages allowed" : "end or limit";
        return $"[channel history: {items.Length} messages, oldest first; {status}]\n{Hint}\n" +
            string.Join('\n', items.Reverse().Select(item => item.Describe(false, clock)));
    }

    internal async Task<string> ReadMessagesAsync(string[] ids)
    {
        if (ids.Length is < 1 or > 5)
        {
            return "[select 1 to 5 message IDs]";
        }

        var rows = new List<string>();
        foreach (var key in ids.Distinct())
        {
            if (await FindAsync(key) is { } item)
            {
                Sources.Add(item.Id);
                rows.Add($"{item.Describe(true, clock)}\n[link: {LinkPrefix}{channelId}/{item.Id}]");
            }
            else
            {
                rows.Add("[message unavailable]");
            }
        }

        return string.Join('\n', rows);
    }

    internal async Task<(ChannelMessage Message, int Index, ChatMediaFile File)?> FileAsync(string key)
    {
        if (key.Split(':') is [var id, var number] && int.TryParse(number, NumberStyles.None,
            CultureInfo.InvariantCulture, out var index) && index is >= 1 and <= 10 &&
            await FindAsync(id) is { } item && index <= item.Media.Files.Count)
        {
            Sources.Add(item.Id);
            return (item, index, item.Media.Files[index - 1]);
        }

        return null;
    }

    internal async Task<ChatTurn> InspectAsync(string[] keys, ChatInputBudget budget)
    {
        if (!CanInspect || keys.Length is < 1 or > 10 || keys.Length > _images || budget.Available(true) == 0)
        {
            return new("user", "[image selection exceeds limit]", []);
        }

        var selected = new List<SheetImage>();
        foreach (var key in keys.Distinct())
        {
            if (await SelectImageAsync(key) is { } image && !selected.Contains(image))
            {
                selected.Add(image);
            }
        }

        if (CheckLocalAccess?.Invoke() == false)
        {
            return new("user", "[images unavailable]", []);
        }

        var sheet = await RenderAsync(selected, keys.Length, budget);
        return sheet == null || CheckLocalAccess?.Invoke() == false
            ? new("user", "[images unavailable]", []) : DescribeSheet(sheet);
    }

    private async Task<ImageSheet?> RenderAsync(IReadOnlyList<SheetImage> selected, int requested, ChatInputBudget budget)
    {
        _sheets--;
        _images -= requested;
        var sheet = selected.Count == 0 ? null :
            await ImageSheet.RenderAsync(selected, client ?? MediaDownload.ChatHttp, _downloads, NextPrefix());
        return sheet != null && budget.TryAdd(sheet.Jpeg.Length, true) ? sheet : null;
    }

    internal async Task<string?> ReopenAsync(ulong id)
    {
        if (id <= start || id >= _current || _lookups <= 0 || CheckLocalAccess?.Invoke() == false)
        {
            return null;
        }

        _lookups--;
        var fresh = await message(id);
        _messages[id] = fresh?.Id == id ? fresh : null;
        if (fresh?.Id != id || CheckLocalAccess?.Invoke() == false)
        {
            return null;
        }

        Sources.Add(id);
        return $"{fresh.Describe(true, clock)}\n[link: {LinkPrefix}{channelId}/{id}]";
    }

    private async Task<ChannelMessage?> FindAsync(string key)
    {
        if (!ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id >= _current)
        {
            return null;
        }

        if (!_messages.TryGetValue(id, out var item) && id > start && _lookups > 0)
        {
            _lookups--;
            var fetched = await message(id);
            _messages[id] = item = fetched?.Id == id ? fetched : null;
        }

        return item;
    }
}
