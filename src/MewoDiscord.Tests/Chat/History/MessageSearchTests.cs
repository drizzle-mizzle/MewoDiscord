using System.Text.Json;
using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class MessageSearchTests
{
    private static readonly TimeZoneInfo _zone = TimeZoneInfo.CreateCustomTimeZone("UTC+3", TimeSpan.FromHours(3), "UTC+3", "UTC+3");
    private static readonly DateTimeOffset _now = new(2026, 12, 22, 18, 0, 0, _zone.BaseUtcOffset);
    private static readonly ulong _june = Id(6);
    private static readonly ulong _july = Id(7);
    private static readonly ulong _september = Id(9);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task МодельМеняетСловоИЧитаетРепликиВокругСтарогоСовпадения(bool responses)
    {
        var requests = new List<SearchGuildMessages>();
        var windows = new List<ulong>();
        var hit = Item(_july, new string('я', 500) + " смотрели вчера?", 7);
        var history = History(filters =>
        {
            requests.Add(filters);
            return new(requests.Count == 1 ? [] : [hit], requests.Count == 1 ? 0 : 1);
        }, (anchor, size) =>
        {
            windows.Add(anchor);
            Assert.Equal(11, size);
            return [Item(_july + 1, "Фрирен", 8), hit, Item(_july - 1, "А что вы", 7)];
        });

        var tools = new ChatTools(null, history);
        var turn = new ChatTurn("user", "Какое аниме мы обсуждали полгода назад летом?", []);
        var request = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var step = 0;
        var reply = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", request, tools, json =>
        {
            using var doc = JsonDocument.Parse(json);
            var active = doc.RootElement.GetProperty("tools").EnumerateArray().Where(item => item.GetProperty("type").GetString() == "function")
                .Select(item => (responses ? item : item.GetProperty("function")).GetProperty("name").GetString()).ToArray();
            Assert.Contains("search_messages", active);
            Assert.Equal(step >= 2, active.Contains("read_around"));
            Assert.DoesNotContain("secret", json);
            if (step == 3)
            {
                Assert.Contains($"https://discord.com/channels/1/2/{_july + 1}", json);
                return Task.FromResult(new ProxyResponse("answer"));
            }

            var name = step == 2 ? "read_around" : "search_messages";
            var arguments = step switch
            {
                0 => """{"query":"аниме","from":"2026-06-01","through":"2026-08-31"}""",
                1 => """{"query":"смотрели","author":"self"}""",
                _ => JsonSerializer.Serialize(new { id = _july.ToString() })
            };
            var id = $"call-{step++}";
            var body = responses
                ? JsonSerializer.Serialize(new { output = new[] { new { type = "function_call", call_id = id, name, arguments } } })
                : JsonSerializer.Serialize(new { choices = new[] { new { message = new { tool_calls = new[] { new { id, type = "function", function = new { name, arguments } } } } } } });
            return Task.FromResult(new ProxyResponse(body));
        });
        Assert.Equal("answer", reply.Body);
        Assert.Equal(2, requests.Count);
        Assert.Equal("аниме", Uri.UnescapeDataString(requests[0].Content.Value));
        Assert.Equal("смотрели", Uri.UnescapeDataString(requests[1].Content.Value));
        Assert.Equal(7UL, Assert.Single(requests[1].AuthorIds.Value));
        Assert.All(requests, filter =>
        {
            Assert.Equal(2UL, Assert.Single(filter.ChannelIds.Value));
            Assert.Equal(_june - 1, filter.MinMessageId.Value);
            Assert.Equal(_september, filter.MaxMessageId.Value);
        });
        Assert.Equal([_july], windows);
        var text = Assert.Single(tools.WithResults([turn])).Text;
        Assert.Contains("смотрели вчера?", text);
        Assert.Contains("Фрирен", text);
        Assert.True(text.IndexOf("А что вы", StringComparison.Ordinal) < text.IndexOf("Фрирен", StringComparison.Ordinal));
        Assert.Same(turn, tools.IncludeResults(turn));
        Assert.Equal(157, history.Remaining);
        Assert.True(history.HasVisibleAuthor(8));
        Assert.NotNull(await history.FileAsync($"{_july + 1}:1"));
        Assert.Contains("Фрирен", await history.ReadMessagesAsync([(_july + 1).ToString()]));
        Assert.Contains("unavailable", await history.ReadMessagesAsync([(_july + 2).ToString()]));
        Assert.False(history.CanReadPeriod);
    }

    [Fact]
    public async Task ОграниченияДатДействуютИДляСоседейАФильтрАвтораТолькоДляПоиска()
    {
        var windows = new List<ulong>();
        var history = History(filter =>
        {
            Assert.Equal(_july - 1, filter.MinMessageId.Value);
            Assert.Equal(Id(8), filter.MaxMessageId.Value);
            Assert.Equal(7UL, Assert.Single(filter.AuthorIds.Value));
            return new([Item(_july - 1), Item(_july), Item(_july), Item(_july + 1, "другой", 8), Item(Id(8))], 32);
        }, (anchor, _) =>
        {
            windows.Add(anchor);
            return [Item(_july - 1), Item(_july), Item(_july + 1, "другой", 8), Item(Id(8))];
        }, query: "Что обсуждали за июль?");
        var result = await history.SearchMessagesAsync("тема", "2026-01-01", "2026-12-31", "Alex", 0);
        Assert.Contains("1 hits", result);
        Assert.Contains("next offset: 10", result);
        Assert.DoesNotContain("другой", result);
        Assert.Contains("unavailable", await history.ReadAroundAsync((_july + 1).ToString()));
        Assert.Empty(windows);
        var around = await history.ReadAroundAsync(_july.ToString());
        Assert.Contains("другой", around);
        Assert.DoesNotContain($"{_july - 1}", around);
        Assert.DoesNotContain($"{Id(8)}", around);
        await history.ReadAroundAsync((_july + 1).ToString());
        Assert.Equal([_july, _july + 1], windows);
        Assert.Equal(158, history.Remaining);
    }

    [Fact]
    public async Task БезНекорректныхИлиНеоднозначныхЗапросовКDiscord()
    {
        var history = History(_ => throw new InvalidOperationException(), query: "за июль");
        Assert.Contains("invalid", await history.SearchMessagesAsync(" ", null, null, null, 0));
        Assert.Contains("invalid", await history.SearchMessagesAsync("слово", null, null, null, -1));
        Assert.Contains("invalid", await history.SearchMessagesAsync("слово", "2026-06-01", null, null, 0));
        Assert.Contains("invalid", await history.SearchMessagesAsync("слово", "2026-06-01", "2026-06-30", null, 0));
        Assert.Contains("ambiguous", await history.SearchMessagesAsync("слово", null, null, "Unknown", 0));
        Assert.Equal(4, history.SearchesLeft);
        Assert.False(history.CanReadAround);
        Assert.DoesNotContain("search_messages", new ChatTools(null, null).Available());
    }

    [Fact]
    public async Task ОграниченияЧислаЗапросовИОбщегоБюджетаИстории()
    {
        var history = History(_ => new([Item(_july)], 1), (_, _) => [Item(_july)]);
        var tools = new ChatTools(null, history);
        for (var i = 0; i < 4; i++)
        {
            await tools.ExecuteAsync("search_messages", """{"query":"слово"}""");
            await tools.ExecuteAsync("read_around", JsonSerializer.Serialize(new { id = _july.ToString() }));
        }

        Assert.DoesNotContain("search_messages", tools.Available());
        Assert.DoesNotContain("read_around", tools.Available());
        var small = History(_ => new([Item(_july), Item(_july + 1)], 2),
            (_, _) => [Item(_july), Item(_july + 1), Item(_july + 2)], limit: 1);
        Assert.Contains("1 hits", await small.SearchMessagesAsync("слово", null, null, null, 0));
        Assert.Equal(0, small.Remaining);
        Assert.False(small.CanSearchMessages);
        Assert.False(small.CanReadAround);
    }

    [Fact]
    public async Task ОжиданиеИндексаИОтзывДоступаНеСчитаютсяПустойВыдачей()
    {
        var memory = new SessionMemory();
        var tools = new ChatTools(null, History(_ => new([], 0, true)), memory: memory);
        var pending = await tools.ExecuteAsync("search_messages", """{"query":"слово"}""");
        Assert.Contains("not ready", pending.Text);
        Assert.Equal("indexing", Assert.Single(memory.Operations).Code);
        Assert.DoesNotContain("search_messages", tools.Available());

        var allowed = true;
        var history = History(_ =>
        {
            allowed = false;
            return new([Item(_july, "скрыто")], 1);
        }, access: () => allowed);
        var denied = new ChatTools(null, history);
        var reply = await denied.ExecuteAsync("search_messages", """{"query":"слово"}""");
        Assert.DoesNotContain("скрыто", reply.Text);
        Assert.Contains("unavailable", reply.Text);
        Assert.False(denied.CanSend);
        Assert.False(denied.CanDeliver);
    }

    private static ulong Id(int month) => SnowflakeUtils.ToSnowflake(new DateTimeOffset(2026, month, 1, 0, 0, 0, _zone.BaseUtcOffset));

    private static ChannelMessage Item(ulong id, string text = "тема", ulong author = 7) =>
        new(id, author, "Alex", text, new(id, [new(id, "https://cdn.discordapp.com/a.png?secret", "a.png", "image/png", 12)], null, false));

    private static ChannelHistory History(Func<SearchGuildMessages, MessageMatches> search,
        Func<ulong, int, IReadOnlyList<ChannelMessage>>? around = null, string query = "", int limit = 160, Func<bool>? access = null) =>
        new(1, 2, Id(12), SnowflakeUtils.ToSnowflake(_now), limit, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), clock: new(_now, _zone), query: query)
        {
            RequesterId = 7,
            ResolveAuthor = name => name == "Alex" ? 7UL : 0UL,
            SearchPage = filters => Task.FromResult(search(filters)),
            AroundPage = (_, anchor, count) => Task.FromResult(around!(anchor, count)),
            CheckLocalAccess = access
        };
}
