using MewoDiscord.Chat.Audit;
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
    PendingReport? repeat = null, TurnContext? context = null)
{
    internal const int PageSize = 20;
    private readonly Dictionary<ulong, ChannelMessage?> _messages = [];
    private readonly VideoDownloadBudget _downloads = new(MaxInputFileBytes);
    private readonly ulong _current = current;
    private ulong _before = current;
    private readonly bool _historyEnabled = limit > 0;
    private int _remaining = limit;
    private bool _end;
    private int _lookups = 10;
    private int _images = 12;
    private int _sheets = 2;

    internal ChannelReports? Reports { get; init; }
    internal TurnContext? Turn => context;
    internal CallerRequest? Caller { get; init; } = context is { Route: not TurnRoute.Review } ? context.Caller : null;
    internal ChannelMessage[]? FirstPage { get; init; }
    internal int FirstPageSize { get; init; }
    internal bool FirstPageFailed { get; init; }

    private int BatchSize(ulong before, int count) =>
        before == _current && FirstPageSize > 0 ? Math.Min(count, FirstPageSize) : count;

    private Task<IReadOnlyList<ChannelMessage>> BatchAsync(ulong before, int count) =>
        before != _current || FirstPage == null ? page(before, count) :
        FirstPageFailed ? Task.FromException<IReadOnlyList<ChannelMessage>>(new IOException()) :
        Task.FromResult<IReadOnlyList<ChannelMessage>>(FirstPage);
    internal Records.NoteWork? Notes { get; set; }
    internal Records.MemberTools? Members { get; set; }
    internal OperationContext? Audit { get; set; }
    internal AuditCode Outcome { get; set; }

    private string Result(AuditCode code, string text)
    {
        Outcome = code;
        return text;
    }

    internal ChannelReports? Directory { get; init; }
    internal Func<bool>? CheckSession { get; init; }
    internal Func<ulong[], bool, Task<bool>>? VerifyChannels { get; init; }
    internal Func<ulong, ulong, Task<ChannelMessage?>>? FetchSource { get; init; }
    internal bool Reviewing => Reports?.Reviewing == true;
    internal bool CanUseSources => CheckSession?.Invoke() != false && CheckLocalAccess?.Invoke() != false && Reports?.CanDeliver != false;
    internal HashSet<ulong> Sources { get; } = [];
    internal ulong? QuotedId { get; init; }
    internal ulong GuildId => guildId;
    internal HttpClient? DownloadClient => client;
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

        return () => guild.GetUser(viewer.Id) is { } member && HasHistory(member) && HasHistory(guild.CurrentUser);
    }

    internal static RequestOptions HistoryOptions(CancellationToken token) => new()
    {
        Timeout = 30000,
        RetryMode = RetryMode.RetryRatelimit,
        CancelToken = token
    };

    internal static async Task<ChannelHistory?> CreateAsync(SocketUserMessage request, SocketGuild guild,
        DiscordSocketRestClient rest, ChatGptSessionStore.SessionEntry session, ReportRetry? retry, CancellationToken reportToken,
        SocketGuildUser? reviewer = null, ChannelSelection? requested = null, MessageSearch? previous = null,
        TurnRoute route = TurnRoute.Direct, TurnContext? review = null, CallerRequest? replay = null)
    {
        var count = AppConfig.ChatGptSettings.ChannelHistoryLimit;
        var id = request.Channel.Id;
        var viewer = reviewer ?? request.Author as IGuildUser;
        if (count == 0 || session.GuildId != guild.Id || session.ChannelId != id ||
            session.StartMessageId == 0 || request.Id <= session.StartMessageId ||
            viewer == null || viewer.GuildId != guild.Id ||
            ChatGptSessionVisibility.ResolveAccess(guild, guild.CurrentUser, id) is not { Permissions.ReadMessageHistory: true } ||
            !await ChatGptSessionVisibility.CanReadAsync(id, key => ChatGptSessionVisibility.ResolveAccess(guild, viewer, key),
                async key => await rest.GetChannelAsync(key, new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail }) is RestThreadChannel thread &&
                    thread.GuildId == guild.Id && (await thread.GetUserAsync(viewer.Id))?.Id == viewer.Id))
        {
            return null;
        }

        var active = ChatGptSessionStore.FindLastActive(id);
        var cached = request.Channel.GetCachedMessages(request.Id, Direction.Before, 100);
        var recent = cached.Where(item => item.Id > session.LastMessageId && item.Id < request.Id)
            .Select(item => new ChannelActivity(item.Id, item.Author.Id, ChatMedia.Read(item).Files.Count))
            .Concat(session.Activity.Since(session.LastMessageId)).DistinctBy(item => item.Message).ToArray();
        var clock = ChannelClock.At(request.Timestamp);
        var repeat = retry is { Repeat: true } ? retry.Original : null;
        var quote = request.Reference?.MessageId.IsSpecified == true ? request.Reference.MessageId.Value : (ulong?)null;
        var turn = review == null ? new TurnContext(guild.Id, id, session.Id, request.Author.Id, request.Id, quote, route,
            new(request.Id, request.Content, guild.CurrentUser.Id, session.LastMessageId))
        { AuthorCanInstruct = request.Source == MessageSource.User && request.ForwardedMessages.Count == 0 } :
            review with { Route = TurnRoute.Review, Member = null };
        var localAccess = LocalAccess(guild, viewer, id);
        RestGuildChannel? localChannel = null;
        ChannelMessage[]? first = null;
        var failed = false;
        if (turn.Route == TurnRoute.Mention)
        {
            try
            {
                first = await turn.CollectAsync(session.StartMessageId, count, localAccess, async (before, size) =>
                {
                    localChannel = await rest.GetChannelAsync(id, HistoryOptions(reportToken)) as RestGuildChannel;
                    if (localChannel is not IRestMessageChannel source || localChannel.GuildId != guild.Id || localChannel.Id != id)
                    {
                        throw new UnauthorizedAccessException();
                    }

                    var rows = await source.GetMessagesAsync(before, Direction.Before, size, HistoryOptions(reportToken)).FlattenAsync();
                    return [.. rows.Select(item => ChannelMessage.Read(item, guild, CallerRequest.IsOriginal(item, request.Author.Id)))];
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BotLogger.Warning("Чат: история перед упоминанием недоступна ({Type})", ex.GetType().Name);
                first = [];
                failed = true;
            }

            if (!localAccess())
            {
                return null;
            }
        }

        var query = repeat?.Question ?? replay?.Original ?? turn.Query;
        if (review == null && repeat == null)
        {
            turn = (turn with { Replay = replay }).WithPeriod(clock, session.Runtime.History, session.LastMessageId);
        }

        var selection = requested ?? ChannelSelection.Parse(query, guild.TextChannels.Select(c => new ReportChannel(c.Id, c.Name)), id);
        var recentSearch = turn.HasRequest && turn.Replay == null && (quote == null || quote == session.LastMessageId)
            ? MessageSearch.Recent(session.LastSearch, request.Author.Id, request.Timestamp) : null;
        var prior = reviewer != null ? previous : !turn.HasRequest ? null : MessageSearch.Continuation(recentSearch, request.Author.Id, request.Timestamp,
            request.Reference?.MessageId.IsSpecified == true ? request.Reference.MessageId.Value : null, session.LastMessageId, query, selection);
        if (selection.Explicit || prior?.Selection.Explicit == true || prior?.Dependencies is { Length: > 0 })
        {
            await MemberDirectory.EnsureAsync(guild, rest, reportToken);
        }

        if (prior?.Dependencies is { Length: > 0 } dependencies &&
            !dependencies.All(new ReportChannels(guild, viewer, id, false, ChannelSelection.Local).SnapshotAccess()))
        {
            prior = null;
        }

        if (prior != null)
        {
            selection = prior.Selection;
        }

        var reports = ChannelReports.Create(guild, viewer, id, query, selection, reviewer == null ? null : request.Author.Id, (target, allowed, token) =>
            ForChannel(target, allowed, token, null, null));
        if (reviewer == null && turn.HasRequest)
        {
            turn = turn with { Member = session.Focus?.ForRequest(request.Author.Id, turn.At, quote, reports) };
        }

        var local = ForChannel(id, _ => true, reportToken, recent, reports);
        if (local.Caller is { } caller && Records.GuildMemory.Current is { } memory)
        {
            local.Notes = new(memory.Members, () => guild.GetUser(request.Author.Id) is { } actor && Records.MemberTools.Writer(actor));
            local.Members = new(guild, request, rest, session, local, memory.Members, caller);
        }

        if (retry is { Repeat: false })
        {
            local.BindQuotedReport(retry.Original);
        }

        return local;

        ChannelHistory ForChannel(ulong target, Func<RestGuildChannel, bool> allowed, CancellationToken token,
            ChannelActivity[]? activity, ChannelReports? crossChannel)
        {
            RestGuildChannel? channel = target == id ? localChannel : null;
            return new ChannelHistory(guild.Id, target, session.StartMessageId, request.Id, count, PageAsync, MessageAsync, activity,
                clock: clock, query: query, repeat: repeat, context: turn)
            {
                FirstPage = target == id ? first : null,
                FirstPageSize = target == id && first != null ? Math.Min(count, PageSize) : 0,
                FirstPageFailed = failed,
                Index = crossChannel == null || reviewer != null ? null : Records.GuildMemory.Current?.Searches,
                ImagePage = crossChannel == null ? null : ImagePageAsync,
                SearchPage = crossChannel == null ? null : SearchAsync,
                AroundPage = crossChannel == null ? null : AroundAsync,
                PreviousSearch = crossChannel == null ? null : prior,
                RecentSearch = crossChannel == null || reviewer != null ? null :
                    prior ?? (recentSearch is { Selection.Explicit: false, Dependencies: null or { Length: 0 } } && !selection.Explicit ? recentSearch : null),
                VerifyChannels = crossChannel == null ? null : (ids, refresh) => crossChannel.Permissions!.VerifyAsync(rest, ids, token, refresh),
                FetchSource = crossChannel == null ? null : async (source, key) =>
                    await ForChannel(source, crossChannel.Permissions!.Allowed, token, null, null).FetchMessageAsync(key),
                Directory = crossChannel,
                Reports = selection.Explicit ? crossChannel : null,
                QuotedId = quote,
                RequesterId = request.Author.Id,
                ResolveAuthor = name => (guild.HasAllMembers ? guild.Users : request.MentionedUsers).Where(u => u.Username.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                        DiscordUi.DiscordMentions.DisplayNameOf(u).Equals(name, StringComparison.OrdinalIgnoreCase))
                    .Select(u => u.Id).Take(2).ToArray() is [var match] ? match : 0,
                CheckSession = () => ChatGptSessionStore.FindLastActive(id) == active,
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
                [.. (await FetchAsync(before, size)).Select(item => ChannelMessage.Read(item, guild,
                    before == request.Id && target == id && CallerRequest.IsOriginal(item, request.Author.Id)))];

            async Task<MessageMatches> SearchAsync(SearchGuildMessages filters)
            {
                var result = await SearchDiscordAsync(guild, filters, token);
                if (result.IndexNotYetAvailable)
                {
                    return new([], 0, true);
                }

                var ids = filters.ChannelIds.Value.ToHashSet();
                return new([.. result.Messages.Where(item => item.Channel != null && ids.Contains(item.Channel.Id)).Select(item => ChannelMessage.Read(item, guild))],
                    result.TotalResults, result.DoingDeepHistoricalIndex);
            }

            async Task<IReadOnlyList<ChannelMessage>> AroundAsync(ulong origin, ulong anchor, int size)
            {
                var source = origin == target ? await ChannelAsync() :
                    await rest.GetChannelAsync(origin, HistoryOptions(token)) as IRestMessageChannel;
                if (source == null || origin != target && (source is not RestGuildChannel remote ||
                    remote.Id != origin || crossChannel?.Permissions?.Allowed(remote) != true))
                {
                    return [];
                }

                var items = await source.GetMessagesAsync(anchor, Direction.Around, size, HistoryOptions(token)).FlattenAsync();
                return [.. items.Where(item => item.Channel.Id == origin).Select(item => ChannelMessage.Read(item, guild))];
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

    private Task<ChannelMessage?> FetchMessageAsync(ulong id) => message(id);

    internal async Task<string> ReadPageAsync(bool bareMention = false)
    {
        if (!More)
        {
            return Result(AuditCode.HistoryExhausted, "[history exhausted]");
        }

        var count = Math.Min(PageSize, _remaining);
        var items = (await BatchAsync(_before, count)).Where(item => item.Id > start && item.Id < _before)
            .DistinctBy(item => item.Id).OrderByDescending(item => item.Id).Take(count).ToArray();
        var instruction = bareMention && _before == _current && items.Length > 0 && Caller != null && CanUseSources &&
            (Caller.MentionId == _current && Caller.Id == items[0].Id || context == null && Caller.Bind(items[0], RequesterId, channelId))
            ? Caller.Hint : null;
        _end = items.Length < count;
        _remaining -= items.Length;
        foreach (var item in items)
        {
            _messages[item.Id] = item;
            _before = item.Id;
        }

        var status = More ? $"up to {_remaining} older messages allowed" : "end or limit";
        Outcome = items.Length == 0 ? AuditCode.Empty : AuditCode.Ok;
        Audit?.Record(AuditStage.HistoryRead, Outcome, count: items.Length, source: channelId);
        return $"[channel history: {items.Length} messages, oldest first; {status}]\n{Hint}\n" +
            (instruction == null ? "" : instruction + "\n") +
            string.Join('\n', items.Reverse().Select(item => item.Describe(false, clock,
                instruction != null && item.Id == items[0].Id ? 2048 : 240)));
    }

    internal bool CanConvertMessage(ulong id) =>
        CanUseSources && id < _current && _messages.TryGetValue(id, out var row) && row?.ChannelId == channelId;

    internal async Task<string> ReadMessagesAsync(string[] ids)
    {
        if (ids.Length is < 1 or > 5)
        {
            return Result(AuditCode.InvalidArguments, "[select 1 to 5 message IDs]");
        }

        var rows = new List<string>();
        var read = 0;
        foreach (var key in ids.Distinct())
        {
            if (await FindAsync(key) is { } item)
            {
                read++;
                Sources.Add(item.Id);
                rows.Add($"{item.Describe(true, clock)}\n[link: {LinkPrefix}{SourceChannel(item.Id)}/{item.Id}]");
            }
            else
            {
                Outcome = AuditCode.SourceUnavailable;
                rows.Add("[message unavailable]");
            }
        }

        Audit?.Record(AuditStage.HistoryRead, Outcome, count: read);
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
            return new("user", "[image selection exceeds limit]", []) { Outcome = AuditCode.Limit };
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
        var available = _downloads.Remaining;
        var sheet = selected.Count == 0 ? null :
            await ImageSheet.RenderAsync(selected, client ?? MediaDownload.ChatHttp, _downloads, NextPrefix());
        var accepted = sheet != null && budget.TryAdd(sheet.Jpeg.Length, true);
        Audit?.Record(AuditStage.Attachment, !accepted ? AuditCode.SourceUnavailable :
            sheet!.Cells.Count < requested ? AuditCode.PartialCoverage : AuditCode.Ok,
            count: requested, bytes: available - _downloads.Remaining, images: accepted ? sheet!.Cells.Count : 0);
        return accepted ? sheet : null;
    }

    internal async Task<string?> ReopenAsync(ulong id, ulong origin = 0, bool verifiedSource = false, ulong? author = null)
    {
        var remote = origin != 0 && origin != channelId;
        if (!remote && id <= start && !verifiedSource && !_anchors.ContainsKey(id) || id == 0 || id >= _current || _lookups <= 0 || !CanUseSources ||
            remote && (Reports?.SearchTargets().Contains(origin) != true || FetchSource == null || !Reports.Track([origin])))
        {
            return null;
        }

        _lookups--;
        var fresh = remote ? await FetchSource!(origin, id) : await message(id);
        if (fresh?.Id != id || !CanUseSources || author != null && fresh.AuthorId != author ||
            (remote ? fresh.ChannelId != origin : fresh.ChannelId != 0 && fresh.ChannelId != channelId))
        {
            _anchors.Remove(id);
            _messages.Remove(id);
            return null;
        }

        _messages[id] = fresh;
        if (verifiedSource)
        {
            RegisterAnchor(id);
        }

        Sources.Add(id);
        Audit?.Record(AuditStage.HistoryRead, count: 1, source: SourceChannel(id));
        return $"{fresh.Describe(true, clock)}\n[link: {LinkPrefix}{SourceChannel(id)}/{id}]";
    }

    internal bool RegisterQuote(ChannelMessage item)
    {
        if (Reports?.Explicit == true || !CanUseSources || item.ChannelId != channelId || item.Id != QuotedId ||
            item.Id == 0 || item.Id >= _current || _remaining == 0)
        {
            return false;
        }

        _messages[item.Id] = item;
        RegisterAnchor(item.Id);
        return true;
    }

    private void RegisterAnchor(ulong id)
    {
        var after = _period is { } p ? SnowflakeUtils.ToSnowflake(p.Start) - 1 : 0;
        var before = _period is { } q ? Math.Min(_current, SnowflakeUtils.ToSnowflake(q.End)) : _current;
        if (id > after && id < before)
        {
            _anchors[id] = (after, before);
        }
    }

    internal Dictionary<ulong, ulong>? Origins(ulong[] sources)
    {
        var map = sources.Where(id => SourceChannel(id) != channelId).ToDictionary(id => id, SourceChannel);
        return map.Count == 0 ? null : map;
    }

    private async Task<ChannelMessage?> FindAsync(string key)
    {
        if (!ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id >= _current)
        {
            return null;
        }

        if (!CanUseSources)
        {
            return null;
        }

        if (!_messages.TryGetValue(id, out var item) && Reports?.Explicit != true && id > start && _lookups > 0)
        {
            _lookups--;
            var fetched = await message(id);
            _messages[id] = item = fetched?.Id == id ? fetched : null;
        }

        return CanUseSources ? item : null;
    }
}
