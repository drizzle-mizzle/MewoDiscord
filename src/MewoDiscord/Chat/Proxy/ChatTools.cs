using System.Text;
using System.Text.Json;
using MewoDiscord.Chat.History;
using MewoDiscord.Infrastructure;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed class ChatTools(VideoTurn? videos, ChannelHistory? history, DateTimeOffset? requestedAt = null)
{
    internal const int MaxCalls = 12;
    internal const int ExtraBytes = 64 * 1024;
    private readonly ChatInputBudget _budget = new();
    private readonly List<ChatTurn> _results = [];
    private readonly List<ChatTurn> _inspections = [];
    private readonly System.Diagnostics.Stopwatch _elapsed = new();
    private int _calls;
    private int _remaining = ExtraBytes;

    internal int Active => (videos?.Current?.Active ?? 0) + 1;

    internal bool Used => _calls > 0;

    internal int Reserve => Available().Any() ? ExtraBytes : 0;

    internal string TimeHint => (history?.Clock ?? ChannelClock.At(requestedAt ?? DateTimeOffset.UtcNow)).Hint;

    internal string? Hint => history?.PeriodHint is { } period ? history.Hint + "\n" + period : history?.Hint;

    internal void Start(IReadOnlyList<ChatTurn> turns)
    {
        _remaining = Math.Min(ExtraBytes, ChatInputBudget.TextLimit - turns.Sum(turn => Encoding.UTF8.GetByteCount(turn.Text)));
        foreach (var url in turns.SelectMany(turn => turn.ImageDataUrls))
        {
            var bytes = (int)(url.AsSpan(url.IndexOf(',') + 1).TrimEnd('=').Length * 3L / 4);
            _budget.TryAdd(bytes, true);
        }
    }

    internal IEnumerable<string> Available()
    {
        if (_calls >= MaxCalls || _remaining < 2048 || _elapsed.Elapsed >= TimeSpan.FromMinutes(2))
        {
            yield break;
        }

        if (history?.Reports is { Ready: true } reports)
        {
            if (reports.Ran)
            {
                yield break;
            }

            yield return "list_channels";
            if (reports.PreviewOnly)
            {
                yield break;
            }

            if (reports.CanRead)
            {
                yield return "read_channel";
            }

            if (history.CanReadPeriod && _remaining >= 4096)
            {
                yield return "summarize_channels";
            }

            if (reports.Explicit)
            {
                yield break;
            }
        }

        if (history != null)
        {
            if (history.CanReadPeriod)
            {
                yield return "read_period";
            }

            if (history.More)
            {
                yield return "read_history";
            }

            yield return "read_messages";
        }

        if (videos?.CanIdentify == true)
        {
            yield return "identify_music";
        }

        if (_budget.Available(true) > 0)
        {
            if (history?.CanInspect == true)
            {
                yield return "inspect_images";
            }

            if (history != null && videos?.CanOpen == true)
            {
                yield return "open_video";
            }

            if (videos?.ToolAvailable == true)
            {
                yield return "inspect_video";
            }
        }
    }

    internal async Task<ChatTurn> ExecuteAsync(string name, string arguments)
    {
        if (!Available().Contains(name))
        {
            return new("user", "[tool unavailable]", []);
        }

        _elapsed.Start();
        _calls++;
        ChatTurn result;
        try
        {
            using var json = JsonDocument.Parse(arguments);
            var args = json.RootElement;
            string[] Strings(string key) => [.. args.GetProperty(key).EnumerateArray().Select(value => value.GetString() ?? "")];

            result = name switch
            {
                "list_channels" => new("user", history!.Reports!.ListChannels(), []),
                "read_channel" => new("user", await history!.Reports!.ReadAsync(args.GetProperty("channel").GetString() ?? "", _remaining - 64), []),
                "summarize_channels" => new("user", await history!.Reports!.SummarizeAsync(
                    args.TryGetProperty("ids", out _) ? Strings("ids") : [], _remaining - 64), []),
                "read_period" => new("user", await history!.ReadPeriodAsync(_remaining - 64), []),
                "read_history" => new("user", await history!.ReadPageAsync(), []),
                "read_messages" => new("user", await history!.ReadMessagesAsync(Strings("ids")), []),
                "inspect_images" => await history!.InspectAsync(Strings("files"), _budget),
                "open_video" when await history!.FileAsync(args.GetProperty("file").GetString() ?? "") is { } source =>
                    await videos!.OpenAsync(source.Message.Media, source.File, _budget),
                "inspect_video" => await videos!.RefineAsync(arguments, _budget),
                "identify_music" => await videos!.IdentifyAsync(args.GetProperty("video").GetInt32(),
                    args.GetProperty("start").GetDouble(), _budget),
                _ => new("user", "[file unavailable]", [])
            };
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: инструмент {Tool} недоступен ({ErrorType})", name, ex.GetType().Name);
            result = new("user", "[tool failed or invalid arguments]", []);
        }

        var text = ChatInputBudget.LimitText(result.Text, _remaining - 64);
        _remaining -= Encoding.UTF8.GetByteCount(text) + 64;
        result = result with { Text = text.Length < result.Text.Length ? text + "\n[truncated: context limit]" : text };
        _results.Add(result);
        if (name is "inspect_images" or "open_video" or "inspect_video" or "identify_music")
        {
            _inspections.Add(result);
        }

        return result;
    }

    // Страницы канала нужны только до ответа, включая переход на другой API.
    internal IReadOnlyList<ChatTurn> ForRetry(IReadOnlyList<ChatTurn> selected) =>
        [.. selected.SkipLast(1), _results.Aggregate(selected[^1], WithInspection)];

    internal ChatTurn IncludeResults(ChatTurn turn) => _inspections.Aggregate(turn, WithInspection);
}
