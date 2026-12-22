using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Discord;
using MewoDiscord.Chat.History;

namespace MewoDiscord.Chat.Records;

internal sealed record SearchHit(SourceRef Source, string[] Terms);
internal sealed record SearchNote(ulong Requester, ulong Request, ulong[] Dependencies, string[] Terms, SourceRef[] Hits,
    string Summary, HistoryPeriod? Dates, ulong? Author, bool Oldest, bool Partial, DateTimeOffset Saved);

internal sealed partial class SearchMemory(MemoryDatabase db, MemberRecords members, TimeProvider time)
{
    internal static SourceRef Reference(ChannelMessage item) => new(item.ChannelId, item.Id, item.AuthorId,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.Text))));

    [GeneratedRegex(@"https?://\S+|[\p{L}\d]{2,40}", RegexOptions.IgnoreCase)]
    private static partial Regex Words();

    internal static string[] Terms(string text) => [.. Words().Matches(text.ToLowerInvariant())
        .Select(m => m.Value)
        .Where(w => !w.StartsWith("http", StringComparison.Ordinal) && !ulong.TryParse(w, out _))
        .Select(w => w.Length > 5 ? w[..5] : w)
        .Distinct().Take(12)];

    private string[] Keys(ulong guild, string text) => [.. Terms(text).Select(w => db.Keyword(guild, w))];

    internal void Remember(ulong guild, ulong channel, ulong request, MessageSearch task, IEnumerable<ChannelMessage> messages)
    {
        if (members.Blocked(guild, task.Requester) || task.Author is { } author && members.Blocked(guild, author))
        {
            return;
        }

        var refs = new List<SourceRef>();
        foreach (var item in messages.DistinctBy(m => m.Id).Take(40))
        {
            if (item.ChannelId == 0 || members.Blocked(guild, item.AuthorId))
            {
                continue;
            }

            var source = Reference(item);
            refs.Add(source);
            var terms = Keys(guild, item.Text);
            if (terms.Length > 0)
            {
                Store(guild, "hit", source.Channel, source.Message, new SearchHit(source, terms));
            }
        }

        var dependencies = refs.Select(r => r.Channel).Concat(task.Dependencies ?? []).Append(channel).Distinct().ToArray();
        var keywords = task.Variants.SelectMany(v => Keys(guild, v.Query)).Distinct().Take(12).ToArray();
        var summary = refs.Count == 0 ? "no verified hits" : $"{refs.Count} matches, earliest {SnowflakeUtils.FromSnowflake(refs.Min(r => r.Message)):yyyy-MM-dd}";
        Store(guild, "task", task.Requester, request, new SearchNote(task.Requester, request, dependencies, keywords, [.. refs],
            summary, task.Period, task.Author, task.Oldest, task.Incomplete || task.More, time.GetUtcNow()));
    }

    private void Store<T>(ulong guild, string kind, ulong owner, ulong id, T value)
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var result = db.Run<bool?>(() =>
            {
                db.Put(guild, kind, owner, id.ToString(), value, time.GetUtcNow().UtcTicks);
                return true;
            }, null, false);
            if (result != false || !db.Run(db.Evict))
            {
                break;
            }
        }
    }

    internal SourceRef[] Find(ulong guild, ulong requester, ulong[] allowed, string query, ulong after, ulong before, ulong? author)
    {
        var words = Keys(guild, query);
        if (words.Length == 0 || members.Blocked(guild, requester))
        {
            return [];
        }

        bool Eligible(SourceRef source) => allowed.Contains(source.Channel) && source.Message > after &&
            source.Message < before && (author == null || source.Author == author);
        return db.Run(() =>
        {
            var personal = db.Rows<SearchNote>(guild, "task", requester)
                .Where(n => n.Dependencies.All(allowed.Contains) && n.Terms.Intersect(words).Any())
                .SelectMany(n => n.Hits).Where(Eligible).Take(3);
            var shared = allowed.Distinct().SelectMany(channel => db.Rows<SearchHit>(guild, "hit", channel))
                .Where(h => Eligible(h.Source))
                .Select(h => (h.Source, Score: h.Terms.Intersect(words).Count()))
                .Where(p => p.Score > 0).Take(64).OrderByDescending(p => p.Score).Take(3).Select(p => p.Source);
            return shared.Concat(personal).DistinctBy(r => r.Message).Take(3).ToArray();
        }, [], []);
    }

    internal void Invalidate(ulong guild, SourceRef source) => db.Run(() =>
    {
        db.Remove(guild, "hit", source.Channel, source.Message.ToString());
        foreach (var note in db.Rows<SearchNote>(guild, "task").Where(n => n.Hits.Contains(source)).ToList())
        {
            db.Remove(guild, "task", note.Requester, note.Request.ToString());
        }

        return true;
    });

    internal bool Forget(ulong guild, ulong user) => db.Run(() =>
    {
        foreach (var hit in db.Rows<SearchHit>(guild, "hit").Where(h => h.Source.Author == user).Select(h => h.Source).ToArray())
        {
            db.Remove(guild, "hit", hit.Channel, hit.Message.ToString());
        }

        foreach (var (Requester, Request) in db.Rows<SearchNote>(guild, "task").Where(n => n.Requester == user || n.Author == user ||
            n.Hits.Any(h => h.Author == user)).Select(n => (n.Requester, n.Request)).ToArray())
        {
            db.Remove(guild, "task", Requester, Request.ToString());
        }

        return true;
    });
}
