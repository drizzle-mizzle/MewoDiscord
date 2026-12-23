using Discord;
using System.Text.Json;
using MewoDiscord.Chat.History;

namespace MewoDiscord.Chat.Records;

internal enum RecordKind { Joined, Observed, Left, Missing, Ban, Unban, Kick, Note, Welcome }

internal sealed record SourceRef(ulong Channel, ulong Message, ulong Author, string Version = "");

internal sealed record MemberEvent(string Key, RecordKind Kind, DateTimeOffset At, DateTimeOffset Recorded,
    string? Text = null, ulong Writer = 0, SourceRef[]? Sources = null, DateTimeOffset? Since = null,
    bool Official = false, ulong RequestChannel = 0)
{
    internal string Category => Kind switch
    {
        RecordKind.Note => "notes",
        RecordKind.Kick or RecordKind.Ban or RecordKind.Unban => "moderation",
        _ => "membership"
    };
}

internal sealed record MemberCard(ulong User, string Name, DateTimeOffset Created,
    DateTimeOffset Seen = default, bool Present = false, DateTimeOffset? Joined = null,
    SourceRef? First = null, SourceRef? Last = null, bool Complete = false, int Batch = 0, string? Scope = null, DateTimeOffset Retry = default);

internal sealed record Participant(ulong Id, string Name, DateTimeOffset? Joined);
internal sealed record MemberPage<T>(T[] Items, bool More);

internal sealed class MemberRecords(MemoryDatabase db)
{
    private const string Cards = "cards";
    private const string Events = "events";
    private const string Deleted = "deleted";

    internal bool Blocked(ulong guild, ulong user) =>
        db.Run(() => Forbidden(guild, user), true, true);

    private bool Forbidden(ulong guild, ulong user) => guild == 0 || user == 0 ||
        db.Read<string>(guild, Deleted, user, "-") != null;

    internal ulong[] ByName(ulong guild, string name) => db.Run(() =>
        db.Rows<MemberCard>(guild, Cards).Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).Select(c => c.User).ToArray(), [], []);

    internal MemberCard? Get(ulong guild, ulong user) => db.Run(() => Card(guild, user));
    private MemberCard? Card(ulong guild, ulong user) => db.Read<MemberCard>(guild, Cards, user, "-");
    private void Save(ulong guild, MemberCard card)
    {
        db.Put(guild, Cards, card.User, "-", card, card.Created.UtcTicks);
        if (!card.Complete)
        {
            db.Put(guild, "pending", card.User, "-", card, -card.Retry.UtcTicks);
        }
        else
        {
            db.Remove(guild, "pending", card.User);
        }
    }

    private void Append(ulong guild, ulong user, MemberEvent item) => db.Put(guild, Events, user, item.Key, item, item.At.UtcTicks);

    internal bool Forget(ulong guild, ulong user) => db.Run(() =>
    {
        db.Put(guild, Deleted, user, "-", "blocked", DateTimeOffset.UtcNow.UtcTicks);
        db.Remove(guild, Cards, user);
        db.Remove(guild, "pending", user);
        db.Remove(guild, Events, user);
        foreach (var owner in db.Rows<MemberCard>(guild, Cards).Select(c => c.User).ToList())
        {
            foreach (var note in db.Rows<MemberEvent>(guild, Events, owner)
                .Where(e => e.Writer == user || e.Sources?.Any(s => s.Author == user) == true).ToList())
            {
                db.Remove(guild, Events, owner, note.Key);
            }
        }

        return true;
    });

    internal bool DeleteNote(ulong guild, ulong user, ulong request) => db.Run(() =>
    {
        db.Remove(guild, Events, user, $"note:{request}");
        db.Put(guild, "removed", user, request.ToString(), "blocked", DateTimeOffset.UtcNow.UtcTicks);
        return true;
    });

    internal bool Note(ulong guild, ulong user, ulong request, ulong channel, ulong writer, string text, SourceRef[] refs) =>
        db.Run(() =>
        {
            if (request == 0 || channel == 0 || string.IsNullOrWhiteSpace(text) || text.Length > 400 ||
                Card(guild, user) == null || Forbidden(guild, writer) || refs.Any(r => Forbidden(guild, r.Author)) ||
                db.Read<string>(guild, "removed", user, request.ToString()) != null)
            {
                return false;
            }

            var key = $"note:{request}";
            if (db.Read<MemberEvent>(guild, Events, user, key) is { } existing)
            {
                return existing.Writer == writer && existing.Text == text && existing.Sources!.SequenceEqual(refs);
            }

            Append(guild, user, new(key, RecordKind.Note, SnowflakeUtils.FromSnowflake(request), DateTimeOffset.UtcNow,
                text, writer, refs, RequestChannel: channel));
            return true;
        });

    internal bool Snapshot(ulong guild, IReadOnlyList<Participant> present, DateTimeOffset at, bool complete) =>
        complete && present.Count > 0 && db.Run(() =>
        {
            var ids = present.Select(p => p.Id).ToHashSet();
            foreach (var card in db.Rows<MemberCard>(guild, Cards).Where(c => c.Present && !ids.Contains(c.User)).ToArray())
            {
                Exit(guild, card, at, true);
            }

            foreach (var member in present)
            {
                Enter(guild, member, at);
            }

            return true;
        });

    internal bool Join(ulong guild, Participant participant, DateTimeOffset at) => db.Run(() => Enter(guild, participant, at));
    private bool Enter(ulong guild, Participant participant, DateTimeOffset at)
    {
        var user = participant.Id;
        if (Forbidden(guild, user))
        {
            return false;
        }

        var card = Card(guild, user) ?? new(user, participant.Name, at);
        if (card.Seen > at || participant.Joined < card.Joined || !card.Present && card.Seen != default && participant.Joined <= card.Seen)
        {
            return false;
        }

        if (!card.Present || participant.Joined != null && participant.Joined != card.Joined)
        {
            if (card.Present && participant.Joined > card.Seen)
            {
                Exit(guild, card, participant.Joined.Value, true);
            }

            var joined = participant.Joined ?? at;
            Append(guild, user, new($"join:{joined.UtcTicks}", participant.Joined == null ? RecordKind.Observed : RecordKind.Joined,
                joined, at));
        }

        Save(guild, card with { Name = participant.Name, Present = true, Seen = at, Joined = participant.Joined ?? card.Joined });
        return true;
    }

    internal bool Leave(ulong guild, ulong user, DateTimeOffset at) =>
        db.Run(() => Card(guild, user) is { } card && Exit(guild, card, at, false));

    private bool Exit(ulong guild, MemberCard card, DateTimeOffset at, bool missed)
    {
        if (!card.Present || card.Seen > at)
        {
            return false;
        }

        Append(guild, card.User, new($"leave:{at.UtcTicks}", missed ? RecordKind.Missing : RecordKind.Left, at,
            DateTimeOffset.UtcNow, Since: missed ? card.Seen : null));
        Save(guild, card with { Present = false, Seen = at });
        return true;
    }

    internal bool Ensure(ulong guild, ulong user, string name, SourceRef? evidence = null, bool welcome = false) => db.Run(() =>
    {
        if (Forbidden(guild, user) || evidence != null && evidence.Author != user)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var card = Card(guild, user) ?? new(user, name, now);
        if (welcome && evidence != null)
        {
            Append(guild, user, new($"welcome:{evidence.Message}", RecordKind.Welcome,
                SnowflakeUtils.FromSnowflake(evidence.Message), now, Sources: [evidence]));
        }

        Save(guild, evidence == null || welcome ? card : Track(card, evidence));
        return true;
    });

    internal bool Moderate(ulong guild, ulong user, RecordKind kind, DateTimeOffset at, ulong auditId = 0, string? reason = null) =>
        db.Run(() =>
        {
            if (Card(guild, user) == null || kind is not (RecordKind.Ban or RecordKind.Unban or RecordKind.Kick))
            {
                return false;
            }

            var official = auditId != 0;
            var key = official ? $"audit:{auditId}" : $"{kind}:{at.UtcTicks}";
            var related = db.Rows<MemberEvent>(guild, Events, user)
                .Where(e => e.Kind == kind && (e.At - at).Duration() < TimeSpan.FromSeconds(15)).ToArray();
            if (!official && related.Length > 0)
            {
                return true;
            }

            if (official && related.Where(e => !e.Official).ToArray() is [var observation])
            {
                db.Remove(guild, Events, user, observation.Key);
            }

            Append(guild, user, new(key, kind, at, DateTimeOffset.UtcNow, official ? reason : null, Official: official));
            return true;
        });

    private static MemberCard Track(MemberCard card, SourceRef source) => card with
    {
        First = card.First == null || source.Message < card.First.Message ? source : card.First,
        Last = card.Last == null || source.Message > card.Last.Message ? source : card.Last
    };

    internal bool CaptureActivity(ulong guild, SourceRef source) => db.Run(() =>
    {
        if (Card(guild, source.Author) is not { } card)
        {
            return false;
        }

        Save(guild, Track(card, source));
        return true;
    });

    internal bool Observe(ulong guild, SourceRef source) => db.Run(() =>
    {
        if (Card(guild, source.Author) is not { } card || card.First?.Message <= source.Message)
        {
            return false;
        }

        Save(guild, Track(card, source));
        return true;
    });

    internal MemberCard? Pending(ulong guild) => db.Run(() => db.Rows<MemberCard>(guild, "pending", limit: 1).FirstOrDefault(c => c.Retry <= DateTimeOffset.UtcNow));

    internal bool Progress(ulong guild, ulong user, string scope, int batch, SourceRef? hit, bool complete, DateTimeOffset retry = default) => db.Run(() =>
    {
        if (Card(guild, user) is not { } card || hit != null && hit.Author != user)
        {
            return false;
        }

        Save(guild, (hit == null ? card : Track(card, hit)) with { Batch = batch, Complete = complete, Scope = scope, Retry = retry });
        return true;
    });

    internal MemberPage<MemberCard>? List(ulong guild, int page, int size) => db.Run(() =>
    {
        var items = db.Rows<MemberCard>(guild, Cards, limit: size + 1, offset: page * size).ToArray();
        return new MemberPage<MemberCard>([.. items.Take(size)], items.Length > size);
    });

    internal MemberPage<MemberEvent>? Page(ulong guild, ulong user, string filter, int page, int size) => db.Run(() =>
    {
        var items = db.Rows<MemberEvent>(guild, Events, user).Where(e => filter == "all" || e.Category == filter)
            .Skip(page * size).Take(size + 1).ToArray();
        return new MemberPage<MemberEvent>([.. items.Take(size)], items.Length > size);
    });

    internal string Info(ulong guild, ulong user, string topic, ChannelClock clock, HistoryPeriod? period = null) => db.Run(() =>
    {
        if (Card(guild, user) is not { } card)
        {
            return "[dossier exists=false]";
        }

        if (topic == "dossier")
        {
            return "[dossier exists=true]";
        }

        if (topic == "first")
        {
            return card.First == null ? "[first message unknown]" :
                $"[earliest message {clock.Format(SnowflakeUtils.FromSnowflake(card.First.Message))}; complete={card.Complete}]";
        }

        var rows = db.Rows<MemberEvent>(guild, Events, user).Where(e =>
            (period == null || e.At >= period.Value.Start && e.At < period.Value.End) && (topic switch
            {
                "notes" => e.Kind == RecordKind.Note,
                "joins" => e.Kind is RecordKind.Joined or RecordKind.Observed or RecordKind.Welcome,
                "leaves" => e.Kind is RecordKind.Left or RecordKind.Missing,
                "moderation" => e.Category == "moderation",
                _ => false
            })).Take(21).ToArray();
        return $"[dossier exists=true; topic={topic}; truncated={rows.Length > 20}] " + JsonSerializer.Serialize(rows.Take(20).Select(e =>
            topic == "notes" ? e.Text : $"{e.Kind} {clock.Format(e.At)}" +
            (e.Since is { } from ? $" (interval from {clock.Format(from)})" : "") +
            (topic == "moderation" ? $" reason: {(e.Official ? e.Text ?? "none specified" : "unavailable")}" : "")));
    }, "[member store unavailable]", "[member store unavailable]");
}
