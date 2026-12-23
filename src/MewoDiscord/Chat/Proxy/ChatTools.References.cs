using MewoDiscord.Chat.History;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed partial class ChatTools
{
    private sealed record Candidate(string Kind, string Value, string Origin, string Action, object? Binding = null);
    private readonly Dictionary<Candidate, string> _issued = [];
    private readonly string _turnKey = Guid.NewGuid().ToString("N")[..8];

    private string Issue(Candidate item)
    {
        if (!_issued.TryGetValue(item, out var key))
        {
            _issued[item] = key = $"{item.Kind}:{_issued.Count + 1}-{_turnKey}";
        }

        return key;
    }

    private IEnumerable<Candidate> Candidates()
    {
        if (history == null || PrivateReview || !history.CanUseSources || Context?.HasRequest == false)
        {
            yield break;
        }

        foreach (var id in history.MemberCandidates().Take(5))
        {
            yield return new("member", id.ToString(), history.Caller?.Mentions.Contains(id) == true ? "request" :
                Context?.Member?.User == id ? "previous" : "reply", "get_member_info");
        }

        if (Context?.Replay is { } original)
        {
            yield return new("request", original.Id.ToString(), "reply", "read_messages");
        }

        if (Context?.PeriodSource != null)
        {
            yield return new("report", "period", "previous", Remote ? "summarize_channels" : "summarize_period");
        }

        if ((history.LastSearch ?? history.PreviousSearch ?? history.RecentSearch) is { } search)
        {
            foreach (var (index, variant) in search.Variants.Take(5).Index())
            {
                if (variant.More || variant.Earliest != null)
                {
                    yield return new("search", (index + 1).ToString(), $"variant_{index + 1}", "search_messages", variant);
                }
            }
        }

        if (history.HasImageCursor)
        {
            yield return new("search", "images", "image_cursor", "search_images");
        }

        if (videos?.Current is { } active && FileScope)
        {
            foreach (var (index, source) in active.Sources.Index())
            {
                yield return new("video", $"active:{index + 1}", $"video_{index + 1}",
                    source.Duration > 0 ? "inspect_video" : "open_video", (source.MessageId, source.AttachmentId));
            }
        }

        foreach (var tile in history.LastTiles.Concat(history.Tiles).TakeLast(12))
        {
            yield return new("image", tile.Label, "tile", "inspect_images", tile);
        }

        foreach (var row in history.ReadSources.OrderByDescending(row => row.Id == history.QuotedId)
            .ThenByDescending(row => history.IsHit(row.Id)).ThenByDescending(row => row.Id).Take(20))
        {
            if (row.Id == history.QuotedId)
            {
                yield return new("message", row.Id.ToString(), "reply", "read_messages");
            }
            else if (history.IsHit(row.Id))
            {
                yield return new("message", row.Id.ToString(), "search_hit", "read_messages");
            }

            foreach (var (index, file) in row.Media.Files.Take(10).Index())
            {
                if (file.Video && videos?.Current?.Sources.Any(v => v.MessageId == row.Id && v.AttachmentId == file.Id) != true)
                {
                    yield return new("video", $"{row.Id}:{index + 1}", "message", "open_video", file.Id);
                }
                else if (!file.Video && ChannelMessage.IsImage(file))
                {
                    yield return new("image", $"{row.Id}:{index + 1}", "message", "inspect_images", file.Id);
                }
            }
        }
    }

    private Candidate[] Choices(string kind) => [.. Candidates().Where(c => c.Kind == kind).Distinct().Take(12)];

    private string? SingleReference(string kind) => Choices(kind) is [var one] ? _issued.GetValueOrDefault(one) : null;

    private string? ReferenceHint(bool newOnly = false)
    {
        if (PrivateReview || history == null || !history.CanUseSources)
        {
            return null;
        }

        var choices = Candidates().Distinct().GroupBy(c => c.Kind).SelectMany(group => group.Take(12))
            .Where(c => !newOnly || !_issued.ContainsKey(c)).Take(newOnly ? 12 : 24).ToArray();
        if (choices.Length == 0)
        {
            return null;
        }

        _requiresHistory = true;
        if (Context?.Member is { } member)
        {
            _dependencies.UnionWith(member.Dependencies);
        }

        return "[turn references: " + string.Join(", ", choices.Select(c => $"{Issue(c)}={c.Value} ({c.Origin})")) + "]";
    }

    private string? ResolveKey(string kind, string? key)
    {
        if (kind == "member" && key == "previous")
        {
            return Choices(kind) is [var one] ? one.Value : "ambiguous";
        }

        if (key == null || !key.StartsWith(kind + ":", StringComparison.Ordinal))
        {
            return key;
        }

        return Choices(kind).FirstOrDefault(c => _issued.GetValueOrDefault(c) == key)?.Value ?? "invalid_reference";
    }

    private string MessageKey(string key) =>
        ResolveKey(key.StartsWith("request:", StringComparison.Ordinal) ? "request" : "message", key)!;

    private Task<ChatTurn> ResolveReference(ToolArguments args)
    {
        var kind = args.Get("kind")!;
        var key = args.Get("ref");
        var choices = Choices(kind);
        var chosen = key == null ? choices.Length == 1 ? choices[0] : null :
            choices.FirstOrDefault(c => _issued.GetValueOrDefault(c) == key);
        if (chosen == null)
        {
            return Task.FromResult(Result(new
            {
                state = "needs_input",
                reason = key != null ? "invalid_reference" : kind + (choices.Length > 0 ? "_ambiguous" : "_missing"),
                candidates = choices.Select(c => new { @ref = Issue(c), c.Origin, c.Value }),
                next = "clarify"
            }));
        }

        if (kind == "report")
        {
            Context!.SelectPeriod();
        }

        var reference = Issue(chosen);
        return Task.FromResult(Result(new
        {
            state = "ready",
            @ref = reference,
            chosen.Value,
            chosen.Origin,
            period = kind == "report" ? history?.PeriodHint : null,
            next = new NextStep(chosen.Action, reference)
        }));
    }
}
