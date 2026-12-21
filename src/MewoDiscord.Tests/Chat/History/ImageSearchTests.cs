using System.Text.Json;
using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class ImageSearchTests
{
    private const string Query = "найди в этом канале картинку с пивом мотор";
    private static readonly DateTimeOffset _time = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("найди в этом канале картинку с пивом мотор", false)]
    [InlineData("<@!123> поищи тут мой скрин", false)]
    [InlineData("Покажи фото Яни за октябрь", false)]
    [InlineData("найди в канале <#123> картинку", false)]
    [InlineData("найди в интернете картинку", false)]
    [InlineData("сделай картинку с котом", false)]
    [InlineData("что он сказал в этом канале?", false)]
    [InlineData("не ищи тут картинки", false)]
    public void ПервыйПоискЖдётВыбораФильтров(string query, bool expected)
    {
        Assert.Equal(expected, History(query).DirectImageSearch);
    }

    [Fact]
    public async Task НетДоступаИлиОтключенаИсторияНеЧитаемСтраницы()
    {
        Assert.DoesNotContain("search_images", new ChatTools(null, History(Query, limit: 0)).Available());
        var tools = new ChatTools(null, History(Query, allowed: () => false));
        var result = await tools.ExecuteAsync("search_images", "{}");
        Assert.Contains("unavailable", result.Text);
        Assert.False(tools.CanSend);
        Assert.False(tools.CanDeliver);
    }

    [Fact]
    public async Task ОтозванныйДоступПослеЗагрузкиСтраницыБлокируетОтвет()
    {
        var access = true;
        var history = History(Query, (_, _) =>
        {
            access = false;
            return [new(10, [new(1, "https://cdn.discordapp.com/image.png", "a.png", "image/png")], null, false)];
        }, allowed: () => access);
        var tools = new ChatTools(null, history);
        var result = await tools.ExecuteAsync("search_images", "{}");
        Assert.Empty(result.ImageDataUrls);
        Assert.Empty(history.Sources);
        Assert.False(tools.CanSend);
        Assert.False(tools.CanDeliver);
    }

    [Fact]
    public async Task ПустойКаналИОграничениеСканированияРазличаются()
    {
        var requests = 0;
        var memory = new SessionMemory();
        var history = History(Query, (before, count) =>
        {
            requests++;
            return [.. Enumerable.Range(1, count).Select(i => new ChatMedia(before - (ulong)i, [], null, false))];
        });
        var tools = new ChatTools(null, history, memory: memory);
        var result = await tools.ExecuteAsync("search_images", "{}");
        Assert.Equal(10, requests);
        Assert.Contains("partial", result.Text);
        Assert.Contains("message limit", result.Text);
        Assert.Contains("messages scanned: 1000", result.Text);
        Assert.Empty(result.ImageDataUrls);
        Assert.Equal("partial_coverage", Assert.Single(memory.Operations).Code);
        await tools.ExecuteAsync("search_images", "{}");
        Assert.Equal(10, requests);
        var next = History("ищи дальше", (_, _) => []);
        next.BindImageFollowUp([Previous(history.SearchProgress!.Before)], 42);
        Assert.True(next.DirectImageSearch);
        Assert.Equal(SnowflakeUtils.ToSnowflake(_time) - 1000, history.SearchProgress.Before);
        var empty = await History(Query, (_, _) => []).SearchImagesAsync(new());
        Assert.Contains("complete", empty.Text);
        Assert.Contains("messages scanned: 0", empty.Text);
    }

    [Fact]
    public async Task ЯвныйПериодОграничиваетВыборкуДажеДоНачалаСессии()
    {
        var from = SnowflakeUtils.ToSnowflake(_time.AddHours(-36));
        var to = SnowflakeUtils.ToSnowflake(_time.AddHours(-12));
        var history = History("найди вчера в этом канале картинку", (before, _) =>
        {
            Assert.Equal(to, before);
            return [new(to, [], null, false), new(from, [], null, false), new(from, [], null, false),
                new(from - 1, [], null, false)];
        });
        var result = await history.SearchImagesAsync(new());
        Assert.Contains("messages scanned: 1", result.Text);
        Assert.Contains("complete", result.Text);
    }

    [Fact]
    public async Task НедоступноеИзображениеНеСчитаетсяПросмотренным()
    {
        var history = History(Query, (_, _) =>
            [new(10, [new(1, "https://example.org/a.png?secret", "a.png", "image/png")], null, false)]);
        var result = await history.SearchImagesAsync(new());
        Assert.Contains("images loaded: 0; skipped: 1", result.Text);
        Assert.Contains("partial", result.Text);
        Assert.DoesNotContain("secret", result.Text);
        Assert.Empty(history.Sources);
    }

    [Theory]
    [InlineData("в сентябре")]
    [InlineData("поищи за сентябрь 2026 года")]
    [InlineData("<@123> да, в сентябре!")]
    public async Task УточнениеМесяцаЗапускаетНовыйПоискВместоПовтораПервойСтраницы(string reply)
    {
        var from = SnowflakeUtils.ToSnowflake(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));
        var end = SnowflakeUtils.ToSnowflake(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero));
        ulong requested = 0;
        var history = History(reply, (before, _) =>
        {
            requested = before;
            return [new(end, [], null, false), new(end - 1, [], null, false),
                new(from, [], null, false), new(from - 1, [], null, false)];
        });
        history.BindImageFollowUp([Previous(before: from + 10)], 42);
        var tools = new ChatTools(null, history);
        var result = Assert.Single((await tools.PrepareAsync([new("user", reply, [])]))!);
        Assert.Equal(end, requested);
        Assert.Contains("messages scanned: 2", result.Text);
        Assert.Contains("can continue: no", result.Text);
        Assert.DoesNotContain("search_images", tools.Available());
        Assert.Equal(history.Clock!.Parse("за сентябрь"), history.SearchProgress!.Period);
    }

    [Theory]
    [InlineData("ищи дальше")]
    [InlineData("Поищи ещё!")]
    [InlineData("<@!123> продолжи поиск")]
    [InlineData("давай глубже")]
    public async Task СледующаяСтраницаСохраняетНижнююГраницуИНеОткрываетСтарыйТекст(string reply)
    {
        var period = new ChannelClock(_time, TimeZoneInfo.Utc).Parse("в сентябре")!.Value;
        var lower = SnowflakeUtils.ToSnowflake(period.Start);
        ulong requested = 0;
        var history = History(reply, (before, _) =>
        {
            requested = before;
            return [new(lower, [], null, false), new(lower - 1, [], null, false)];
        });
        history.BindImageFollowUp([Previous(lower + 123, period)], 42);
        var tools = new ChatTools(null, history);
        var result = Assert.Single((await tools.PrepareAsync([new("user", reply, [])]))!);
        Assert.Equal(lower + 123, requested);
        Assert.Contains("messages scanned: 1", result.Text);
        Assert.Contains("continued", result.Text);
        Assert.False(history.CanReadPeriod);
        Assert.Equal(0UL, history.SearchProgress!.Before);
        Assert.Contains("message unavailable", await history.ReadMessagesAsync([lower.ToString()]));
    }

    [Theory]
    [InlineData("не ищи дальше")]
    [InlineData("в сентябре 2028")]
    [InlineData("ищи дальше в <#123>")]
    [InlineData("в сентябре какая была погода?")]
    [InlineData("почему не нашёл?")]
    public void ПосторонняяРепликаНеЗапускаетПоиск(string reply)
    {
        var history = History(reply);
        history.BindImageFollowUp([Previous(123)], 42);
        Assert.False(history.DirectImageSearch);
    }

    [Fact]
    public void ПродолжениеТолькоДляАвтораПослеСвоегоПоискаСОставшимисяФайлами()
    {
        const string reply = "ищи дальше";
        foreach (var history in new[] { History(reply, requester: 9), History(reply, quoted: 40), History(reply, limit: 0) })
        {
            history.BindImageFollowUp([Previous(123)], 42);
            Assert.False(history.DirectImageSearch);
        }

        foreach (var last in new ChatGptClient.ChatTurn?[] { null, new("assistant", "[image search]", []), Previous(0) })
        {
            var history = History(reply);
            history.BindImageFollowUp(last == null ? [] : [last], 42);
            Assert.False(history.DirectImageSearch);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task МодельВозвращаетсяКПоискуЧерезНесколькоРепликБезКлючевыхСлов(bool responses)
    {
        const string question = "та самая была ещё раньше";
        ulong requested = 0;
        var history = History(question, (before, _) =>
        {
            requested = before;
            return [];
        });
        history.BindImageFollowUp([Previous(997), new("user", "как ты это делаешь?", []),
            new("assistant", "Смотрю коллажи.", [])], 42);
        var tools = new ChatTools(null, history);
        Assert.Contains("can continue: yes", tools.Hint);
        var turn = new ChatGptClient.ChatTurn("user", tools.Hint + "\n" + question, []);
        await tools.PrepareAsync([turn]);
        Assert.Equal(0UL, requested);
        var request = responses ? ChatGptClient.BuildResponsesRequestJson("m", 100, [], turn)
            : ChatGptClient.BuildChatRequestJson("m", 100, [], turn);
        var calls = 0;
        var result = await ChatGptClient.PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions",
            request, tools, json =>
            {
                if (calls++ > 0)
                {
                    Assert.Contains("continued from previous page", json);
                    return Task.FromResult(new ChatGptClient.ProxyResponse("answer"));
                }

                const string name = "search_images";
                const string arguments = """{"mode":"continue"}""";
                Assert.Contains(name, json);
                Assert.Contains("through", json);
                var body = responses
                    ? JsonSerializer.Serialize(new { output = new[] { new { type = "function_call", call_id = "1", name, arguments } } })
                    : JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { tool_calls = new[]
                        { new { id = "1", type = "function", function = new { name, arguments } } } } } }
                    });
                return Task.FromResult(new ChatGptClient.ProxyResponse(body));
            });
        Assert.Equal("answer", result.Body);
        Assert.Equal(997UL, requested);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("проверь первую неделю осени", "2026-09-01", "2026-09-08")]
    [InlineData("может она была в мае?", "2026-05-01", "2026-06-01")]
    public async Task МодельЗадаётДатыТолькоДляКартинокЯвныйПериодПриоритетнее(string question, string start, string end)
    {
        var history = History(question, (_, _) => []);
        var tools = new ChatTools(null, history);
        Assert.Contains("search_images", tools.Available());
        var canRead = history.CanReadPeriod;
        var result = await tools.ExecuteAsync("search_images",
            """{"mode":"new","from":"2026-09-01","through":"2026-09-07"}""");
        Assert.Contains($"period: {start} 00:00:00 +00:00 to {end} 00:00:00 +00:00", result.Text);
        Assert.Equal(canRead, history.CanReadPeriod);
        Assert.DoesNotContain("search_images", tools.Available());
    }

    [Theory]
    [InlineData("""{"mode":"continue"}""")]
    [InlineData("""{"mode":"new","from":"2026-10-01"}""")]
    [InlineData("""{"mode":"new","from":"2026-11-31","through":"2026-12-01"}""")]
    [InlineData("""{"mode":"new","from":"2026-10-01","through":"2026-09-30"}""")]
    [InlineData("""{"mode":"other"}""")]
    public async Task НеверныеАргументыИЧужойКурсорНеЗапускаютПоискСНачала(string args)
    {
        var reads = 0;
        var history = History("а раньше?", (_, _) =>
        {
            reads++;
            return [];
        }, requester: 9);
        history.BindImageFollowUp([Previous(123)], 42);
        var tools = new ChatTools(null, history);
        await tools.ExecuteAsync("search_images", args);
        Assert.Equal(0, reads);
        Assert.Null(history.SearchProgress);
        Assert.Null(history.ImageSearchHint);
    }

    [Theory]
    [InlineData("ищи дальше")]
    [InlineData("в сентябре")]
    public async Task ПриПродолженииИУточненииДатыСохраняетсяАвтор(string reply)
    {
        var last = new ChatGptClient.ChatTurn("assistant", "Не нашёл", [],
            Trace: new(_time, "images", [1], [], ImageSearch: new(7, null, 123, 0, Author: 9)));
        var history = History(reply, (_, _) => []);
        history.BindImageFollowUp([last], 42);
        var tools = new ChatTools(null, history);
        await tools.PrepareAsync([new("user", reply, [])]);
        Assert.Equal(9UL, history.SearchProgress!.Author);
    }

    [Fact]
    public async Task НеразрешённоеИмяНеПревращаетЗапросВПоискПоВсемАвторам()
    {
        var reads = 0;
        var history = History(Query, (_, _) =>
        {
            reads++;
            return [];
        });
        var tools = new ChatTools(null, history);
        var failed = await tools.ExecuteAsync("search_images", """{"author":"unknown"}""");
        Assert.Contains("ambiguous", failed.Text);
        Assert.Equal(0, reads);
        await tools.ExecuteAsync("search_images", """{"author":"9"}""");
        Assert.Equal(1, reads);
        Assert.Equal(9UL, history.SearchProgress!.Author);
    }

    [Fact]
    public async Task ПодменаИлиУдалениеСтарогоФайлаНеДаётСсылкуНаСоседний()
    {
        var trace = new TurnTrace(_time, "images", [12], [], Tiles: [new("AA1", 12, 1, 34)]);
        var history = new ChannelHistory(1, 2, 100, 120, 160, (_, _) => throw new InvalidOperationException(),
            id => Task.FromResult<ChannelMessage?>(new(id, 7, "Alex", "секрет", new(id,
                [new(99, "https://cdn.discordapp.com/replaced.png", "a.png", "image/png")], null, false))));
        history.BindImageFollowUp([new("assistant", "ответ", [], Trace: trace)], 110);
        var tools = new ChatTools(null, history);
        var result = await tools.ExecuteAsync("inspect_images", """{"files":["AA1","AA2"]}""");
        Assert.Empty(result.ImageDataUrls);
        Assert.DoesNotContain("https:", history.ResolveImageLinks("[[photo:AA1]] [[photo:AA2]]"));
        Assert.Equal(9, history.Lookups);
    }

    [Fact]
    public async Task ПодписьВТекстеНеДаётДоступБезПривязкиИПрав()
    {
        var history = History("сверь ссылки");
        history.BindImageFollowUp([new("user", "[[tile:AA1]] [tile AA1] [[file:12:1]]", [])], 42);
        Assert.Empty((await history.InspectAsync(["AA1", "12:1"], new())).ImageDataUrls);
        Assert.DoesNotContain("https:", history.ResolveImageLinks("[[photo:AA1]]"));
        Assert.Equal(10, history.Lookups);

        var allowed = true;
        var restricted = History("сверь ссылки", allowed: () => allowed);
        var trace = new TurnTrace(_time, "images", [12], [], Tiles: [new("AA1", 12, 1, 34)]);
        restricted.BindImageFollowUp([new("assistant", "ответ", [], Trace: trace)], 42);
        var tools = new ChatTools(null, restricted);
        var reply = tools.ResolveImageLinks(new("[[photo:AA1]]", []));
        Assert.Contains("https://discord.com/channels/1/2/12", reply.Text);
        allowed = false;
        Assert.False(tools.CanDeliver);
        Assert.Empty((await restricted.InspectAsync(["AA1"], new())).ImageDataUrls);
        Assert.Equal(10, restricted.Lookups);
    }

    private static ChatGptClient.ChatTurn Previous(ulong before, HistoryPeriod? period = null) =>
        new("assistant", "Не нашёл", [], Trace: new(_time, "images", [1], [],
            ImageSearch: new(7, period, before, 0)));

    private static ChannelHistory History(string query, Func<ulong, int, IReadOnlyList<ChatMedia>>? page = null,
        int limit = 160, Func<bool>? allowed = null, ulong requester = 7, ulong? quoted = 42) =>
        new(1, 2, SnowflakeUtils.ToSnowflake(_time.AddMinutes(-1)), SnowflakeUtils.ToSnowflake(_time), limit,
            (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            clock: new(_time, TimeZoneInfo.Utc), query: query)
        {
            ImagePage = (before, count) => Task.FromResult(page?.Invoke(before, count) ?? throw new InvalidOperationException()),
            RequesterId = requester,
            QuotedId = quoted,
            CheckLocalAccess = allowed
        };
}
