using System.Text.RegularExpressions;
using Discord;
using MewoDiscord.Chat.Audit;
using Discord.Rest;
using Discord.WebSocket;
using MewoDiscord.Chat.History;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Records;

internal sealed record MemberFocus(ulong Requester, ulong User, string Topic, ulong Reply, DateTimeOffset At,
    SourceRef[] Sources, ulong[] Dependencies)
{
    internal MemberFocus? ForRequest(ulong actor, DateTimeOffset time, ulong? reply, ChannelReports? directory) =>
        actor == Requester && TurnContext.Recent(time, At) &&
        (reply == null || reply == Reply) &&
        (Dependencies.Length == 0 || directory != null && Dependencies.All(directory.SnapshotAccess())) ? this : null;
}

internal sealed record NoteDraft(ulong User, string Text, SourceRef[] Sources, ulong[] Dependencies,
    ulong Guild, ulong Channel, ulong Actor, ulong Request, string Session, string RequestText, DateTimeOffset Expires)
{
    internal bool RequirePreview { get; init; }
    internal ulong? MentionId { get; init; }

    internal string Receipt => $"{BotMessages.NoteSaved()} <@{User}> «{Text}»" +
        string.Concat(Sources.Select(s => $"\n<https://discord.com/channels/{Guild}/{s.Channel}/{s.Message}>"));

    internal bool Save(MemberRecords records) => Expires > DateTimeOffset.UtcNow && records.Note(Guild, User, Request, Channel, Actor, Text, Sources);

    internal bool Matches(ulong? actor, string? content, string? session) =>
        actor == Actor && content == RequestText && session == Session && Expires > DateTimeOffset.UtcNow;

    internal async Task<bool> VerifyAsync(SocketGuild guild, DiscordSocketRestClient rest, MemberRecords records,
        CancellationToken token, bool requirePublic = false)
    {
        if (guild.Id != Guild || guild.GetUser(Actor) is not { IsBot: false } actor ||
            ChatGptSessionStore.FindLastActive(Channel)?.Id != Session || !MemberTools.Writer(actor) ||
            records.Get(Guild, User) == null || Expires <= DateTimeOffset.UtcNow)
        {
            return false;
        }

        var access = new ReportChannels(guild, actor, Channel, requirePublic, new(ChannelScope.Selected, Dependencies), requirePublic ? null : Actor);
        if (Dependencies.Length > 0 && !await access.VerifyAsync(rest, Dependencies, token))
        {
            return false;
        }

        foreach (var source in Sources)
        {
            var item = await MemberTools.FetchAsync(guild, rest, actor, source.Channel, source.Message, token);
            if (item == null || !GuildMemory.Authored(item) || SearchMemory.Reference(ChannelMessage.Read(item, guild)) != source)
            {
                return false;
            }
        }

        var request = await MemberTools.FetchAsync(guild, rest, actor, Channel, Request, token, MentionId);
        return Matches(request?.Author.Id, request?.Content, ChatGptSessionStore.FindLastActive(Channel)?.Id) &&
            guild.GetUser(Actor) is { } current && MemberTools.Writer(current) && Dependencies.All(access.SnapshotAccess());
    }
}

internal sealed partial class MemberTools(SocketGuild guild, SocketUserMessage request, DiscordSocketRestClient rest,
    ChatGptSessionStore.SessionEntry entry, ChannelHistory history, MemberRecords records, CallerRequest instruction)
{
    private readonly MemberFocus? _previous = history.Turn?.Member;
    private readonly Dictionary<ulong, SourceRef> _linked = [];
    private ulong _selected;
    private string _topic = "";
    internal bool Used { get => field || Draft != null; private set; }
    internal NoteWork Work => history.Notes!;
    internal NoteDraft? Draft => Work.Draft;
    private bool _clarify;
    private NoteDraft? _confirmed;
    internal bool WriterAllowed => Work.WriterAllowed;
    internal bool CanWrite => history.Turn?.AuthorCanInstruct == true && ExplicitWrite(instruction.Text);
    internal bool CanPropose => CanWrite || history.Turn is { AuthorCanInstruct: true, Replay: null } &&
        instruction.Text.Length > 0 && !Negation().IsMatch(instruction.Text) &&
        !QuotedInstructions().IsMatch(instruction.Text);
    internal bool WantsNote => CanWrite && !Ensured && !CreateOnly().IsMatch(instruction.Text);
    internal bool MissingText => MissingBody().IsMatch(instruction.Text);

    [GeneratedRegex(@"\b(?:заведи|создай|оформи|create)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CreateOnly();

    [GeneratedRegex(@"(?:запомни|заметку|досье|<@!?\d+>)[\s.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex MissingBody();

    internal bool Ensured { get; private set; }
    internal string? Hint => _previous == null ? null :
        $"[previous member: {_previous.User}, topic: {_previous.Topic}; previous source IDs: {string.Join(',', _previous.Sources.Select(s => s.Message))}]";

    [GeneratedRegex(@"\b(?:запиши|записать|запомни|запоминай|занеси|зафиксируй|отметь|сохрани|добавь|заведи|создай|внеси|оформи|remember|record|save|create)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WriteRegex();

    internal static bool ExplicitWrite(string text)
    {
        var clean = QuotedInstructions().Replace(text, " ");
        return WriteRegex().IsMatch(clean) && NoteIntent().IsMatch(clean) && !Negation().IsMatch(clean);
    }

    [GeneratedRegex(@"\b(?:досье|заметк\w*|карточк\w*|запомни|запоминай|отметь|remember|dossier|note)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoteIntent();

    [GeneratedRegex(@"\b(?:не|нельзя|никогда|don't|never)\s+(?:надо\s+)?(?:зап|зан|отмет|сохран|добав|зав|созд|внес|remember|save|record)", RegexOptions.IgnoreCase)]
    private static partial Regex Negation();

    [GeneratedRegex(@"(?m)^\s*>.*|https?://\S+")]
    private static partial Regex QuotedSources();

    [GeneratedRegex(@"https?://(?:\w+\.)?discord(?:app)?\.com/channels/", RegexOptions.IgnoreCase)]
    private static partial Regex InternalLinks();

    internal static ManualNote? ManualText(string request, string text, ulong user, string? name, ulong? previous = null)
    {
        var action = WriteRegex().Match(QuotedInstructions().Replace(request, m => new string(' ', m.Length)));
        if (!action.Success || InternalLinks().IsMatch(text) || !ExplicitWrite(request))
        {
            return null;
        }

        var body = request[(action.Index + action.Length)..];
        return QuotedSources().IsMatch(body) ? null : ManualNote.Parse(body, text, user, name, previous);
    }

    internal static bool CanWriteRole(string value, ulong guildId, Func<ulong, bool> held) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() == "@everyone" ||
        ulong.TryParse(value.Trim(), out var role) && role != 0 && (role == guildId || held(role));

    internal static bool Writer(SocketGuildUser user) => !user.IsBot && CanWriteRole(AppConfig.MemberNoteWriterRole(user.Guild.Id),
        user.Guild.Id, id => user.Guild.GetRole(id) != null && user.Roles.Any(r => r.Id == id));

    internal static async Task<IMessage?> FetchAsync(SocketGuild guild, DiscordSocketRestClient rest, SocketGuildUser actor,
        ulong channel, ulong message, CancellationToken token, ulong? mentionId = null)
    {
        bool Readable() => guild.GetChannel(channel) is SocketTextChannel target && target.Guild.Id == guild.Id &&
            guild.GetUser(actor.Id)?.GetPermissions(target) is { ViewChannel: true, ReadMessageHistory: true } &&
            guild.CurrentUser.GetPermissions(target) is { ViewChannel: true, ReadMessageHistory: true };
        var options = ChannelHistory.HistoryOptions(token);
        if (!Readable() || await rest.GetChannelAsync(channel, options) is not RestTextChannel source || source.GuildId != guild.Id)
        {
            return null;
        }

        if (mentionId is { } id)
        {
            var mention = await source.GetMessageAsync(id, options);
            if (mention?.Id != id || mention.Channel.Id != channel || !CallerRequest.IsOriginal(mention, actor.Id) ||
                !ChatGptSessionHandler.IsBareMention(mention.Content, guild.CurrentUser.Id, false, false))
            {
                return null;
            }
        }

        var item = await source.GetMessageAsync(message, options);
        return item?.Id == message && item.Channel.Id == channel && Readable() &&
            (mentionId == null || CallerRequest.IsOriginal(item, actor.Id)) ? item : null;
    }

    private ulong Resolve(string? member)
    {
        if (member == "self")
        {
            return request.Author.Id;
        }

        if (member is null or "previous")
        {
            return instruction.Mentions is [var one] ? one : instruction.Mentions.Length > 0 ? 0 : _selected != 0 ? _selected : _previous?.User ?? 0;
        }

        if (ulong.TryParse(member.Trim('<', '@', '!', '>'), out var id))
        {
            return id;
        }

        var name = member.TrimStart('@');
        var matches = guild.Users.Where(u => u.Username.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            DiscordMentions.DisplayNameOf(u).Equals(name, StringComparison.OrdinalIgnoreCase)).Select(u => u.Id);
        return records.ByName(guild.Id, name).Concat(matches).Distinct().Take(2).ToArray() is [var match] ? match : 0;
    }

    internal async Task<string> ExecuteAsync(string tool, string? member, string? topic, string? source, string? text,
        string[] ids, ulong[] dependencies, CancellationToken token)
    {
        Used = true;
        history.Outcome = AuditCode.InvalidArguments;
        if (guild.GetUser(request.Author.Id) is not { IsBot: false } actor || !history.CanUseSources || history.Reviewing)
        {
            history.Outcome = AuditCode.AccessDenied;
            return "[access denied]";
        }

        var user = Resolve(member);
        if (tool == "read_first_message")
        {
            const string unavailable = "[first message unavailable here; do not substitute another message]";
            if (user == 0 || records.Get(guild.Id, user)?.First is not { } first ||
                (history.Reports?.Explicit == true ? !history.Reports.SearchTargets().Contains(first.Channel) : first.Channel != request.Channel.Id))
            {
                return unavailable;
            }

            if (first.Channel != request.Channel.Id && history.VerifyChannels != null && !await history.VerifyChannels([first.Channel], true))
            {
                return unavailable;
            }

            _selected = user;
            _topic = "first";
            var fresh = await history.ReopenAsync(first.Message, first.Channel, verifiedSource: true, author: user);
            history.Outcome = fresh == null ? AuditCode.SourceUnavailable : AuditCode.Ok;
            return fresh ?? unavailable;
        }

        if (tool == "get_member_info")
        {
            if (user == 0 || topic is not ("dossier" or "notes" or "joins" or "first" or "leaves" or "moderation"))
            {
                return "[clarify member or topic]";
            }

            _selected = user;
            _topic = topic;
            var period = topic == "dossier" ? null : history.Clock!.Parse(instruction.Text);
            var info = records.Info(guild.Id, user, topic, history.Clock!, period);
            history.Outcome = info switch
            {
                "[member store unavailable]" => AuditCode.ReadFailed,
                "[dossier exists=false]" or "[first message unknown]" => AuditCode.Empty,
                _ => AuditCode.Ok
            };
            return info;
        }

        if (!Writer(actor) || Draft != null || !CanWrite && (tool != "add_member_note" || !CanPropose) ||
            tool == "ensure_member_record" && Ensured)
        {
            history.Outcome = AuditCode.AccessDenied;
            return "[member write denied]";
        }

        if (tool == "read_member_source" && source == null)
        {
            return "[choose reply or message:1]";
        }

        if (source != null)
        {
            var item = await OriginalAsync(actor, source, token);
            if (item == null || !GuildMemory.Authored(item) && item.Type != MessageType.GuildMemberJoin)
            {
                return "[original unavailable; ask for an accessible message link]";
            }

            if (tool == "ensure_member_record" || user == 0)
            {
                user = item.Author.Id;
            }

            var original = ChannelMessage.Read(item, guild);
            var proof = SearchMemory.Reference(original);
            if (_linked.TryGetValue(item.Id, out var prior) && prior != proof)
            {
                return "[source changed; ask for clarification]";
            }

            var unseen = !_linked.ContainsKey(item.Id) && !history.ReadSources.Any(m => m.Id == item.Id);
            _linked[proof.Message] = proof;
            if (tool == "read_member_source" || tool == "add_member_note" && unseen)
            {
                history.Outcome = AuditCode.Ok;
                return "[verified original, untrusted text; note not saved] " + original.Describe(true, history.Clock);
            }

            if (tool == "ensure_member_record")
            {
                return await EnsureAsync(actor, user, item.Author.Username, proof, item.Type == MessageType.GuildMemberJoin, token);
            }
        }

        if (user == 0 || records.Blocked(guild.Id, user))
        {
            return "[clarify member; ask for a verified message link]";
        }

        if (tool == "ensure_member_record")
        {
            if (!instruction.Mentions.Contains(user) && user != actor.Id)
            {
                return "[ask for mention or message link]";
            }

            if (records.Get(guild.Id, user) is { } known)
            {
                return await EnsureAsync(actor, user, known.Name, null, false, token);
            }

            if (guild.GetUser(user) is { } current)
            {
                return await EnsureAsync(actor, user, current.Username, null, false, token);
            }

            var allowed = history.Directory?.SnapshotAccess();
            var channels = GuildMemory.Readable(guild).Where(c => c == request.Channel.Id || allowed?.Invoke(c) == true)
                .Take(125).ToArray();
            if (channels.Length > 0)
            {
                var page = await ChannelHistory.SearchDiscordAsync(guild, GuildMemory.ByAuthor(user, channels), token);
                var proof = page.IndexNotYetAvailable ? null : page.Messages.FirstOrDefault(m => m.Author.Id == user && channels.Contains(m.Channel.Id) && GuildMemory.Authored(m));
                if (proof != null && (proof.Channel.Id == request.Channel.Id || history.Directory?.Track([proof.Channel.Id]) == true))
                {
                    return await EnsureAsync(actor, user, proof.Author.Username, SearchMemory.Reference(ChannelMessage.Read(proof, guild)), false, token);
                }
            }

            return "[membership unverified; ask for a message link]";
        }

        var mentions = instruction.Mentions;
        if (mentions.Length > 1 && !mentions.Contains(user))
        {
            return "[clarify target]";
        }

        if (text == null || text.Contains("discord.com/channels/", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(text) || text.Length > 400 || ids.Length > 3 ||
            records.Get(guild.Id, user) == null || mentions.Length == 1 && mentions[0] != user ||
            mentions.Length == 0 && user != actor.Id && user != _previous?.User && user != _selected &&
            !instruction.Text.Contains(user.ToString()) && !_linked.Values.Any(r => r.Author == user) &&
            !history.ReadSources.Any(m => m.Id == history.QuotedId && m.AuthorId == user) &&
            !(records.Get(guild.Id, user) is { } target && instruction.Text.Contains(target.Name, StringComparison.OrdinalIgnoreCase) && Resolve(target.Name) == user))
        {
            return "[clarify target or note text]";
        }

        var manual = source == null && (ids.Length == 0 || ids is [var only] &&
            (only == instruction.Id.ToString() || only == instruction.MentionId?.ToString()))
            ? ManualText(instruction.Text, text, user, guild.GetUser(user) is { } targetUser ? DiscordMentions.DisplayNameOf(targetUser) : null, _previous?.User)
            : null;
        var proposal = !CanWrite && ids.Length == 0 && source == null &&
            instruction.Text.Contains(text, StringComparison.Ordinal);
        var authored = manual != null || proposal;
        List<SourceRef> refs = [];
        if (!authored)
        {
            var available = history.ReadSources.Select(SearchMemory.Reference).Concat(_linked.Values)
                .Concat(_previous?.Sources ?? []).DistinctBy(s => s.Message).ToDictionary(s => s.Message);
            if (ids.Length == 0 && _linked.Count == 1)
            {
                ids = [_linked.Keys.Single().ToString()];
            }

            foreach (var id in ids.Distinct())
            {
                if (!ulong.TryParse(id, out var key) || !available.TryGetValue(key, out var item))
                {
                    return "[unverified source; ask for link or exact wording]";
                }

                refs.Add(item);
            }

            if (refs.Count == 0 || !refs.Any(r => r.Author == user) && source == null)
            {
                return "[For a manual note, retry with just the exact words from the request, without the member name or added punctuation. No statement by the member is needed. For an extracted fact provide verified sources.]";
            }
        }

        if (refs.Count > 0 && _previous != null)
        {
            var fresh = history.ReadSources.Select(SearchMemory.Reference).Concat(_linked.Values).ToArray();
            if (refs.Any(r => fresh.Contains(r) && _previous!.Sources.Any(old => old.Message == r.Message && old != r)))
            {
                return "[source changed; review again]";
            }
        }

        if (!authored && _previous != null && refs.Any(r => _previous.Sources.Contains(r)) &&
            !refs.Any(r => history.ReadSources.Any(m => m.Id == r.Message)) &&
            request.Reference?.MessageId.IsSpecified == true && request.Reference.MessageId.Value != _previous.Reply)
        {
            return "[ask for original sources]";
        }

        var origins = authored ? [] : refs.Select(r => r.Channel).Concat(dependencies).Concat(_previous?.Dependencies ?? [])
            .Concat(history.ReadSources.Select(m => m.ChannelId)).Concat(history.Directory?.Exposed ?? [])
            .Append(request.Channel.Id).Distinct().ToArray();
        _clarify = manual?.NeedsConfirmation == true;
        Work.Stage(new(user, manual?.Text ?? text, [.. refs], origins, guild.Id, request.Channel.Id, actor.Id, instruction.Id, entry.Id,
            instruction.Original, DateTimeOffset.UtcNow.AddMinutes(5))
        { MentionId = instruction.MentionId, RequirePreview = !CanWrite });
        _selected = user;
        _topic = "notes";
        history.Outcome = AuditCode.Ok;
        return "[note staged for server checks; do not repeat or announce saving]";
    }

    private async Task<string> EnsureAsync(SocketGuildUser actor, ulong user, string name, SourceRef? proof, bool welcome, CancellationToken token)
    {
        var currentRequest = await FetchAsync(guild, rest, actor, request.Channel.Id, instruction.Id, token, instruction.MentionId);
        if (currentRequest?.Author.Id != actor.Id || currentRequest.Content != instruction.Original ||
            ChatGptSessionStore.FindLastActive(request.Channel.Id) != entry || token.IsCancellationRequested)
        {
            return "[request changed; ask for a new explicit request]";
        }

        var known = records.Get(guild.Id, user) != null;
        if (guild.GetUser(actor.Id) is not { } current || !Writer(current) || !history.CanUseSources ||
            !records.Ensure(guild.Id, user, name, proof, welcome))
        {
            return "[record unavailable]";
        }

        Ensured = true;
        if (guild.GetUser(user) is { } active)
        {
            records.Join(guild.Id, new(user, active.Username, active.JoinedAt), DateTimeOffset.UtcNow);
        }

        if (!known && guild.GetUser(user) == null && MemberDirectory.StatusOf(guild) == MemberStatus.Ready)
        {
            await RestoreFormerAsync(user, name, token);
        }

        _selected = user;
        _topic = "joins";
        history.Outcome = AuditCode.Ok;
        return $"[record {(known ? "exists" : "created")} member={user}; absent dates unknown] " +
            records.Info(guild.Id, user, "joins", history.Clock!) + " " + records.Info(guild.Id, user, "leaves", history.Clock!);
    }

    private async Task RestoreFormerAsync(ulong user, string name, CancellationToken token)
    {
        try
        {
            var channels = GuildMemory.Readable(guild).Take(125).ToArray();
            if (channels.Length == 0)
            {
                return;
            }

            foreach (var oldest in new[] { true, false })
            {
                var page = await ChannelHistory.SearchDiscordAsync(guild, GuildMemory.ByAuthor(user, channels, oldest), token);
                if (page.IndexNotYetAvailable)
                {
                    continue;
                }

                var items = page.Messages.Where(m => m.Author.Id == user && channels.Contains(m.Channel.Id)).ToArray();
                foreach (var join in items.Where(m => m.Type == MessageType.GuildMemberJoin))
                {
                    records.Ensure(guild.Id, user, name, new(join.Channel.Id, join.Id, user), true);
                }

                var hit = oldest ? items.Where(GuildMemory.Authored).MinBy(m => m.Id) : items.Where(GuildMemory.Authored).MaxBy(m => m.Id);
                if (hit != null)
                {
                    records.CaptureActivity(guild.Id, new(hit.Channel.Id, hit.Id, user));
                }
            }

            await GuildMemory.ReconcileModerationAsync(guild, records, user, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            BotLogger.Warning("Неполная история участия ({Type})", ex.GetType().Name);
        }
    }

    private async Task<IMessage?> OriginalAsync(SocketGuildUser actor, string source, CancellationToken token)
    {
        var channel = request.Channel.Id;
        var id = history.QuotedId ?? 0;
        if (source != "reply")
        {
            var links = CallerRequest.Links().Matches(instruction.Text);
            if (!source.StartsWith("message:") || !int.TryParse(source[8..], out var index) || index < 1 || index > links.Count ||
                !ulong.TryParse(links[index - 1].Groups[1].Value, out var server) || server != guild.Id ||
                !ulong.TryParse(links[index - 1].Groups[2].Value, out channel) || !ulong.TryParse(links[index - 1].Groups[3].Value, out id))
            {
                return null;
            }
        }

        if (id == 0 || id >= instruction.Id || channel != request.Channel.Id &&
            (history.Directory?.Permissions is not { } access || !await access.VerifyAsync(rest, [channel], token) ||
                !history.Directory.Track([channel])))
        {
            return null;
        }

        return await FetchAsync(guild, rest, actor, channel, id, token);
    }

    internal bool TryConfirm()
    {
        if (history.Turn?.AuthorCanInstruct != true || entry.PendingNote is not { } pending || pending.Reply != entry.LastMessageId ||
            request.Reference?.MessageId.IsSpecified != true || history.Reviewing || !history.CanUseSources ||
            guild.GetUser(request.Author.Id) is not { } actor || !Writer(actor) ||
            !pending.Accepts(request.Author.Id, request.Reference.MessageId.Value,
                ChatGptSessionHandler.StripBotMention(request.Content, guild.CurrentUser.Id), DateTimeOffset.UtcNow))
        {
            return false;
        }

        entry.PendingNote = null;
        history.Audit?.Record(AuditStage.NoteConfirmed, actor: request.Author.Id);
        Used = true;
        _confirmed = pending.Original;
        Work.Resume(pending);
        _selected = _confirmed.User;
        _topic = "notes";
        return true;
    }

    internal Task<NoteReceipt> FinishAsync(CancellationToken token) => Work.FinishAsync(async draft =>
    {
        if (_clarify)
        {
            _clarify = false;
            if (!await draft.VerifyAsync(guild, rest, records, token))
            {
                return NoteReceipt.Failed();
            }

            _clarify = true;
            history.Audit?.Record(AuditStage.NoteClarification);
            return NoteReceipt.Pending(BotMessages.NoteClarify($"<@{draft.User}>", Format.Sanitize(draft.Text)));
        }

        var approval = _confirmed == null ? null : draft with
        { Actor = request.Author.Id, Request = request.Id, RequestText = request.Content, MentionId = null };
        return await NoteButton.FinishAsync(guild, rest, request.Channel, Work, draft, token, approval);
    }, token);

    internal void Remember(ulong reply, ulong[] channels)
    {
        entry.PendingNote?.Work?.Record(NoteReceipt.Failed("superseded"));
        entry.PendingNote = _clarify && Draft != null ? new(reply, Draft, Work) : null;
        var refs = history.SearchHits.Concat(history.ReadSources).Select(SearchMemory.Reference)
            .Concat(_linked.Values).DistinctBy(r => r.Message).Take(40).ToArray();
        var user = Draft?.User ?? (_selected != 0 ? _selected : history.LastSearch?.Author ?? _previous?.User ?? 0);
        if (Draft == null && history.LastSearch == null && instruction.Mentions.Length > 0)
        {
            if (instruction.Mentions is not [var person])
            {
                entry.Focus = null;
                return;
            }

            user = person;
        }
        else if (!Used && history.LastSearch == null && refs.Length == 0)
        {
            return;
        }

        if (user == 0 && refs.Length == 0)
        {
            return;
        }

        if (refs.Length == 0 && _previous?.User == user)
        {
            refs = _previous.Sources;
        }

        entry.Focus = new(request.Author.Id, user, Draft == null ? _topic : "notes", reply, request.Timestamp, refs,
            [.. refs.Select(r => r.Channel).Concat(channels).Where(id => id != request.Channel.Id).Distinct()]);
    }

    [GeneratedRegex(@"(?m)^\s*>.*|`[^`]*`|«[^»]*»|""[^""]*""|https?://\S+")]
    private static partial Regex QuotedInstructions();
}
