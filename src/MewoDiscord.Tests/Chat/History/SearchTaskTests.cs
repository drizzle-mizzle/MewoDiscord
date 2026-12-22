using Discord;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class SearchTaskTests
{
    [Theory]
    [InlineData("В другом канале сразу нашёл одно из первых сообщений...\n<@7> Самое раннее сообщение про уточек найди любое дурилка")]
    [InlineData("В другом канале сразу нашёл")]
    [InlineData("Самое раннее сообщение про уточек найди любое дурилка")]
    [InlineData("В #игры сразу нашёл. Поищи тут")]
    [InlineData("найди в <#2>")]
    [InlineData("да в этом канале только")]
    public void УпоминаниеПрошлогоОпытаНеРасширяетОбласть(string text)
    {
        Assert.Equal(ChannelSelection.Local, ChannelSelection.Parse(text, [new(3, "сразу"), new(4, "игры")], 2));
    }

    private static ChannelMessage Row(ulong id, ulong channel = 2, ulong user = 3) =>
        new(id, user, "Alex", "уточек", new(id, [], null, false), ChannelId: channel);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ПерваяСтраницаИПродолжениеУчитываютНаправление(bool oldest)
    {
        var order = oldest ? "oldest" : "newest";
        var requests = 0;
        var history = new ChannelHistory(1, 2, 900, 1000, 160, (_, _) => throw new Exception(), _ => throw new Exception())
        {
            RequesterId = 7,
            SearchPage = f =>
            {
                requests++;
                Assert.Equal(oldest ? SortDirection.Ascending : SortDirection.Descending, f.SortDirection.Value);
                var rows = Enumerable.Range(1, 150).Select(i => (ulong)i)
                    .Where(i => i > f.MinMessageId.GetValueOrDefault() && i < f.MaxMessageId.Value).ToList();
                if (!oldest)
                {
                    rows.Reverse();
                }

                return Task.FromResult(new MessageMatches([.. rows.Take(f.Limit.Value).Select(i => Row(i))], rows.Count));
            }
        };
        var first = await history.SearchMessagesAsync("уточек", null, null, null, 0, order: order);
        Assert.Contains(oldest ? "message 1]" : "message 150]", first);
        var second = await history.SearchMessagesAsync(null, null, null, null, 0, mode: "continue");
        Assert.Contains(oldest ? "message 11]" : "message 140]", second);
        Assert.Equal(20, history.SearchHits.Count());
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task НесколькоПакетовБезДублейИПропусков(bool oldest)
    {
        var channels = Enumerable.Range(1, 126).Select(i => new ReportChannel((ulong)i, "test")).ToArray();
        var reports = new ChannelReports(() => channels, _ => true, (_, _) => throw new Exception(), (_, _) => throw new Exception(),
            "найди", selection: new(ChannelScope.All, []));
        var all = Enumerable.Range(1, 30).Select(i => Row((ulong)i, i % 2 == 0 ? 1UL : 126UL)).ToArray();
        var history = new ChannelHistory(1, 2, 900, 1000, 160, (_, _) => throw new Exception(), _ => throw new Exception())
        {
            Reports = reports,
            RequesterId = 7,
            SearchPage = f =>
            {
                var batch = all.Where(r => f.ChannelIds.Value.Contains(r.ChannelId) && r.Id > f.MinMessageId.GetValueOrDefault()
                    && r.Id < f.MaxMessageId.Value).ToArray();
                return Task.FromResult(new MessageMatches([.. (oldest ? batch : batch.Reverse()).Take(10)], batch.Length));
            }
        };
        await history.SearchMessagesAsync("игра", null, null, null, 0, order: oldest ? "oldest" : "newest");
        await history.SearchMessagesAsync(null, null, null, null, 0, mode: "continue");
        Assert.Equal(0, history.SearchesLeft);
        Assert.Equal(Enumerable.Range(oldest ? 1 : 11, 20).Select(i => (ulong)i), history.SearchHits.Select(h => h.Id).Order());
    }

    [Fact]
    public async Task СледующийХодПеречитываетПроверенныйСтарыйИсточник()
    {
        var loads = 0;
        var history = new ChannelHistory(1, 2, 900, 1000, 160, (_, _) => throw new Exception(), id =>
        {
            loads++;
            return Task.FromResult<ChannelMessage?>(Row(id));
        })
        { AroundPage = (_, _, _) => Task.FromResult<IReadOnlyList<ChannelMessage>>([Row(17)]) };
        Assert.Null(await history.ReopenAsync(17));
        Assert.Equal(0, loads);
        Assert.Null(await history.ReopenAsync(17, 2, true, 8));
        Assert.Contains("/1/2/17", await history.ReopenAsync(17, 2, true, 3));
        Assert.Contains("message 17", await history.ReadAroundAsync("17"));
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task ПрямойОтветОткрываетТолькоПроверенныйИсточникДоСессии()
    {
        var visible = true;
        var removed = false;
        var history = new ChannelHistory(1, 2, 900, 1000, 160, (_, _) => throw new Exception(), _ => Task.FromResult<ChannelMessage?>(null))
        {
            QuotedId = 17,
            CheckLocalAccess = () => visible,
            AroundPage = (_, _, _) => Task.FromResult<IReadOnlyList<ChannelMessage>>(removed ? [] : [Row(16), Row(17)])
        };
        Assert.False(history.RegisterQuote(Row(17, 9)));
        Assert.False(history.RegisterQuote(Row(16)));
        Assert.True(history.RegisterQuote(Row(17)));
        Assert.Contains("unavailable", await history.ReadMessagesAsync(["16"]));
        Assert.Contains("/1/2/17", await history.ReadMessagesAsync(["17"]));
        Assert.Contains("message 16", await history.ReadAroundAsync("17"));
        visible = false;
        Assert.Contains("unavailable", await history.ReadMessagesAsync(["17"]));
        visible = true;
        removed = true;
        Assert.Contains("unavailable", await history.ReadAroundAsync("17"));
        Assert.Contains("unavailable", await history.ReadMessagesAsync(["17"]));
    }

    [Fact]
    public async Task ПродолжениеВыбираетВариантИНеПутаетРаньшеСоСледующейСтраницей()
    {
        var now = DateTimeOffset.UtcNow;
        var old = new MessageSearch(7, now, "уток", null, 3, ChannelSelection.Local, 0, Oldest: true, After: 90, Earliest: 71);
        var last = old with { Query = "Duck", Alternatives = [old] };
        var prior = MessageSearch.Continuation(last, 7, now, null, 0, "Там ещё раньше было", ChannelSelection.Local)!;
        Assert.Null(prior.After);
        Assert.Equal(71UL, prior.Ceiling);
        Assert.Equal(last, MessageSearch.Continuation(last, 7, now, null, 0, "ищи давай", ChannelSelection.Local));
        var history = new ChannelHistory(1, 2, 900, 1000, 160, (_, _) => throw new Exception(), _ => throw new Exception())
        {
            RequesterId = 7,
            RecentSearch = last,
            SearchPage = f =>
            {
                Assert.Equal(90UL, f.MinMessageId.Value);
                Assert.Equal("уток", Uri.UnescapeDataString(f.Content.Value));
                return Task.FromResult(new MessageMatches([], 0));
            }
        };
        var tools = new ChatTools(null, history);
        Assert.Contains("choose", await history.SearchMessagesAsync(null, null, null, null, 0, mode: "continue"));
        Assert.Contains("exhausted", (await tools.ExecuteAsync("search_messages", """{"mode":"continue","variant":"2"}""")).Text);
        Assert.Equal(3, history.SearchesLeft);
    }

    [Fact]
    public async Task СообщенияЗаМестныеСуткиБезКлючевогоСлова()
    {
        var now = DateTimeOffset.Parse("2026-12-22T12:00:00Z");
        var first = SnowflakeUtils.ToSnowflake(DateTimeOffset.Parse("2026-07-10T21:00:00Z"));
        var next = SnowflakeUtils.ToSnowflake(DateTimeOffset.Parse("2026-07-11T21:00:00Z"));
        var history = new ChannelHistory(1, 2, 900, SnowflakeUtils.ToSnowflake(now), 160, (_, _) => throw new Exception(), _ => throw new Exception(),
            clock: new(now, TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(3), "test", "test")))
        {
            SearchPage = f =>
            {
                Assert.False(f.Content.IsSpecified);
                Assert.Equal(first - 1, f.MinMessageId.Value);
                Assert.Equal(next, f.MaxMessageId.Value);
                return Task.FromResult(new MessageMatches([Row(first), Row(first + 1, user: 4), Row(next)], 3));
            }
        };
        Assert.Contains("invalid", await history.SearchMessagesAsync(null, null, null, "3", 0));
        Assert.Contains("1 hits", await history.SearchMessagesAsync(null, "2026-07-11", "2026-07-11", "3", 0));
    }
}
