using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class CrossChannelSearchTests
{
    private static readonly ReportChannel[] _channels = [new(3, "аниме"), new(4, "general"), new(5, "hidden")];

    [Theory]
    [InlineData("найди аниме за лето", "Current")]
    [InlineData("найди в этом канале аниме", "Current")]
    [InlineData("как работает read_channel на сервере?", "Current")]
    [InlineData("найди «во всех каналах»", "Current")]
    [InlineData("поищи тут https://example.com/#general <@123456789012345678>\n> в <#4>", "Current")]
    [InlineData("поищи во всех доступных каналах", "All")]
    [InlineData("поищи везде", "All")]
    [InlineData("поищи по всем публичным каналам", "Public")]
    [InlineData("какие общедоступные каналы доступны?", "Public")]
    [InlineData("search all public channels", "Public")]
    [InlineData("найди в #аниме и <#4>", "Selected", 3L, 4L)]
    [InlineData("поищи ещё в GENERAL", "Selected", 4L)]
    [InlineData("сводка канала general за месяц", "Selected", 4L)]
    [InlineData("найди в канале 123456789012345678", "Selected", 123456789012345678L)]
    [InlineData("сводка из #нет и #general", "Selected", 0L, 4L)]
    public void ОбластьИзПросьбыПользователя(string text, string scope, params long[] expected)
    {
        var selection = ChannelSelection.Parse(text, _channels);
        Assert.Equal(scope, selection.Scope.ToString());
        Assert.Equal(expected.Select(id => (ulong)id), selection.Ids);
    }

    [Fact]
    public void НеоднозначноеИмяНельзяРазрешитьЗаСчётСкрытогоКанала()
    {
        var parsed = ChannelSelection.Parse("найди в #general", [.. _channels, new(9, "GENERAL")]);
        Assert.Equal(ChannelScope.Selected, parsed.Scope);
        Assert.Equal(0UL, Assert.Single(parsed.Ids));
    }

    [Fact]
    public void ВесьСмешанныйОтветЗакрытЕслиХотяБыОдинУчастникНеЧитаетИсточник()
    {
        var read = new ChannelPermissions(viewChannel: true, readMessageHistory: true);
        var see = new ChannelPermissions(viewChannel: true);
        var audience = ChannelAudience.Create(4, 1, 2, false, [(1, false), (2, true), (3, false), (4, true)],
            id => id == 3 ? see : read)!;
        Assert.Equal(AccessRoute.Direct, audience.Decide(1, 2, [7, 8], (id, _) => id == 4 ? null : read));
        Assert.Equal(AccessRoute.Preview, audience.Decide(1, 2, [7, 8], (id, c) => (id, c) == (3, 8) ? see : read));
        Assert.Equal(AccessRoute.Unavailable, audience.Decide(1, 2, [7, 8], (id, c) => id == 1 || c == 7 ? see : read));
        Assert.Equal(AccessRoute.Unavailable, audience.Decide(1, 2, [7, 8], (id, _) => id == 2 ? see : read));
        Assert.Equal(AccessRoute.VerifyFailed, audience.Decide(1, 2, [7], (_, _) => null));
        Assert.Equal(AccessRoute.Unavailable, audience.Decide(1, 2, [], (_, _) => read));
        Assert.False(audience.SameReaders(ChannelAudience.Create(2, 1, 2, false, [(1, false), (2, true)], _ => read)!));
    }

    [Fact]
    public async Task ПроверкаДоступаНеЧитаетИсториюИНеПринимаетРешенияМодели()
    {
        var tools = new ChatTools(null, History(Reports(new(ChannelScope.Selected, [3])), _ => throw new InvalidOperationException()));
        var ok = await tools.ExecuteAsync("check_channel_access",
            """{"operation":"search","actor":"self","audience":"here","scope":"selected","sources":["<#3>"]}""");
        Assert.Contains("direct", ok.Text);
        foreach (var invalid in new[]
        {
            """{"operation":"search","actor":"7","audience":"here"}""",
            """{"operation":"search","actor":"self","audience":"elsewhere"}""",
            """{"operation":"search","actor":"self","audience":"here","approved":true}""",
            """{"operation":"search","actor":"self","audience":"here","sources":["4"]}""",
            """{"operation":"search","actor":"self","audience":"here","scope":"all"}"""
        })
        {
            var rejected = await tools.ExecuteAsync("check_channel_access", invalid);
            Assert.Contains("unavailable", rejected.Text);
            Assert.DoesNotContain("hidden", rejected.Text);
        }
    }

    [Fact]
    public async Task МодельНеМожетРасширитьЛокальнуюОбластьИлиОбойтиОтказ()
    {
        var calls = 0;
        MessageMatches Search(SearchGuildMessages filters)
        {
            calls++;
            Assert.Equal(2UL, Assert.Single(filters.ChannelIds.Value));
            return new([], 0);
        }

        var local = new ChatTools(null, History(null, Search));
        foreach (var args in new[]
        {
            """{"query":"тема","ids":["3"]}""", """{"query":"тема","ids":[]}""",
            """{"query":"тема","scope":"all"}""", """{"query":"тема","approved":true}"""
        })
        {
            Assert.Contains("unavailable", (await local.ExecuteAsync("search_messages", args)).Text);
        }

        var denied = History(Reports(new(ChannelScope.Selected, [3, 5])), Search);
        Assert.Contains("unavailable", await denied.SearchMessagesAsync("тема", null, null, null, 0));
        Assert.Equal(0, calls);
        await local.ExecuteAsync("search_messages", """{"query":"тема"}""");
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ПоискИОкноУчитываютИсточникАвтораИОтзывДоступа()
    {
        var allow = true;
        var reports = Reports(new(ChannelScope.All, []), id => allow && id != 5);
        var hit = Item(401, 4, "лето");
        var history = History(reports, filters =>
        {
            Assert.Equal([3UL, 4UL], filters.ChannelIds.Value);
            Assert.Equal(7UL, Assert.Single(filters.AuthorIds.Value));
            return new([hit, Item(402, 5, "скрыто"), Item(403, 4, "лишнее") with { AuthorId = 8 }], 3);
        }, (origin, anchor, count) =>
        {
            Assert.Equal(4UL, origin);
            Assert.Equal(401UL, anchor);
            Assert.Equal(11, count);
            return [hit, Item(400, 4, "ответ") with { AuthorId = 8 }, Item(410, 3, "лишнее")];
        });
        var tools = new ChatTools(null, history);
        var result = await tools.ExecuteAsync("search_messages", """{"query":"лето","author":"self"}""");
        Assert.Contains("https://discord.com/channels/1/4/401", result.Text);
        Assert.DoesNotContain("скрыто", result.Text);
        Assert.DoesNotContain("лишнее", result.Text);
        Assert.Contains("unavailable", await history.ReadAroundAsync("402"));
        var around = await history.ReadAroundAsync("401");
        Assert.Contains("ответ", around);
        Assert.DoesNotContain("лишнее", around);
        Assert.Contains("/1/4/400", around);
        Assert.Equal(4UL, history.Origins([401])![401]);
        Assert.True(tools.CanSend);
        allow = false;
        Assert.False(tools.CanSend);
        Assert.Contains("unavailable", await history.ReadAroundAsync("401"));
        Assert.Null(await history.FileAsync("401:1"));
    }

    [Fact]
    public async Task ОтзывВоВремяПоискаНеВыпускаетТекстДажеВПромежуточныйРезультат()
    {
        var granted = true;
        var history = History(Reports(new(ChannelScope.Selected, [3]), _ => granted), _ =>
        {
            granted = false;
            return new([Item(405, 3, "конфиденциально")], 1);
        });
        Assert.Contains("unavailable", await history.SearchMessagesAsync("слово", null, null, null, 0));
        Assert.False(history.HasSearchHits);
        Assert.False(history.CanUseSources);
    }

    [Fact]
    public async Task БезУспешнойСверкиКаналовПоискНеЗапускается()
    {
        var reports = Reports(new(ChannelScope.Selected, [3, 4]));
        var checkedIds = Array.Empty<ulong>();
        var searched = false;
        var history = new ChannelHistory(1, 2, 900, 1000, 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException())
        {
            Reports = reports,
            VerifyChannels = (ids, _) =>
            {
                checkedIds = ids;
                return Task.FromResult(false);
            },
            SearchPage = _ =>
            {
                searched = true;
                return Task.FromResult(new MessageMatches([], 0));
            }
        };
        var text = await history.SearchMessagesAsync("тема", null, null, null, 0);
        Assert.Contains("unavailable", text);
        Assert.Equal([3UL, 4UL], checkedIds);
        Assert.False(searched);
    }

    [Fact]
    public async Task КОтветуПрикладываетсяТолькоВложениеИзНайденногоСообщения()
    {
        var handler = new ImageHandler();
        using var client = new HttpClient(handler);
        var history = new ChannelHistory(1, 2, 900, 1000, 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), client: client)
        {
            Reports = Reports(new(ChannelScope.Selected, [3])),
            SearchPage = _ => Task.FromResult(new MessageMatches(
                [new ChannelMessage(401, 7, "Alex", "тема", new(401,
                [
                    new(101, "https://cdn.discordapp.com/attachments/3/101/a.png", "a.png", "image/png", 8),
                    new(102, "https://cdn.discordapp.com/attachments/9/102/b.png", "b.png", "image/png", 8)
                ], null, false), ChannelId: 3)], 1))
        };
        var tools = new ChatTools(null, history);
        Assert.DoesNotContain("attach_search_image", tools.Available());
        await tools.ExecuteAsync("search_messages", """{"query":"тема"}""");
        Assert.Contains("attach_search_image", tools.Available());
        await tools.ExecuteAsync("attach_search_image", """{"file":"409:1"}""");
        await tools.ExecuteAsync("attach_search_image", """{"file":"401:2"}""");
        Assert.Equal(0, handler.Calls);
        await tools.ExecuteAsync("attach_search_image", """{"file":"401:1"}""");
        await tools.ExecuteAsync("attach_search_image", """{"file":"401:1"}""");
        var reply = tools.WithAttachments(new("вот", []));
        Assert.Equal("image-401-1", Assert.Single(reply.Images).ReferenceId);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class ImageHandler : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10])
            });
        }
    }

    [Fact]
    public async Task ПакетыДелятБюджетИСливаютсяВОднуСтраницу()
    {
        var channels = Enumerable.Range(1, 500).Select(i => new ReportChannel((ulong)i, "name")).ToArray();
        var reports = Reports(new(ChannelScope.All, []), _ => true, channels);
        var history = History(reports, filters =>
        {
            var ids = filters.ChannelIds.Value.ToArray();
            Assert.Equal(125, ids.Length);
            return new([.. ids.Take(10).Select(id => Item(id, id, "слово"))], 10);
        });
        var text = await history.SearchMessagesAsync("слово", null, null, null, 0);
        Assert.Contains("10 hits", text);
        Assert.Contains("/385/385", text);
        Assert.DoesNotContain("/1/1/1]", text);
        Assert.Equal(376UL, history.LastSearch!.Before);
        Assert.Equal(0, history.SearchesLeft);
        Assert.Equal(150, history.Remaining);
    }

    [Fact]
    public async Task ПродолжениеМеняетТолькоВыбранныеКаналыИСбрасываетСмещение()
    {
        var now = DateTimeOffset.UtcNow;
        var previous = new MessageSearch(7, now, "аниме", new(now.AddMonths(-2), now.AddMonths(-1)), 8,
            ChannelSelection.Local, 10);
        var next = new ChannelSelection(ChannelScope.Selected, [4]);
        var follow = MessageSearch.Continuation(previous, 7, now, null, 0, "ой, и в #general тоже поищи тогда", next)!;
        Assert.Equal(previous with { Selection = next, Offset = 0 }, follow);
        Assert.Null(MessageSearch.Continuation(previous, 9, now, null, 0, "продолжай", next));
        Assert.Null(MessageSearch.Continuation(previous, 7, now.AddMinutes(11), null, 0, "продолжай", ChannelSelection.Local));
        Assert.Null(MessageSearch.Continuation(previous, 7, now, 12, 14, "дальше", ChannelSelection.Local));
        Assert.Null(MessageSearch.Continuation(previous, 7, now, null, 0, "найди собаку", ChannelSelection.Local));
        Assert.Same(previous, MessageSearch.Continuation(previous, 7, now, null, 0, "дальше", ChannelSelection.Local));
        var request = new ChannelHistory(1, 2, 90, SnowflakeUtils.ToSnowflake(now), 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException())
        {
            Reports = Reports(next),
            PreviousSearch = follow,
            RequesterId = 7,
            SearchPage = filters =>
            {
                Assert.Equal(4UL, Assert.Single(filters.ChannelIds.Value));
                Assert.Equal(8UL, Assert.Single(filters.AuthorIds.Value));
                Assert.Equal(SnowflakeUtils.ToSnowflake(previous.Period!.Value.Start) - 1, filters.MinMessageId.Value);
                return Task.FromResult(new MessageMatches([], 0));
            }
        };
        var turns = await new ChatTools(null, request).PrepareAsync([new ChatTurn("user", "и там тоже", [])]);
        Assert.Contains("automatic tool: search_messages", Assert.Single(turns!).Text);
        Assert.Equal("аниме", request.LastSearch!.Query);
    }

    [Fact]
    public async Task ПослеСжатияПамятиИсточникОткрываетсяТолькоВРазрешённойОбласти()
    {
        var memory = new SessionMemory();
        var trace = new TurnTrace(DateTimeOffset.UtcNow, "conversation", [312], [3], Origins: new() { [312] = 3 });
        memory.Observe(trace, "вопрос", "ответ", 500);
        memory.Replace([.. memory.Events], "кратко", false);
        var entry = Assert.Single(memory.Events);
        Assert.Equal(3UL, entry.Origins![312]);
        var history = History(Reports(new(ChannelScope.Selected, [3])), _ => throw new InvalidOperationException());
        Assert.Null(await history.ReopenAsync(312, 4));
        Assert.Contains("/1/3/312", await history.ReopenAsync(312, 3));
        Assert.Null(await History(null, _ => throw new InvalidOperationException()).ReopenAsync(312, 3));
    }

    private static ChannelMessage Item(ulong id, ulong origin, string text) =>
        new(id, 7, "Alex", text, new(id, [], null, false), ChannelId: origin);

    private static ChannelReports Reports(ChannelSelection scope, Func<ulong, bool>? allowed = null, ReportChannel[]? channels = null) =>
        new(() => channels ?? _channels, allowed ?? (id => id != 5), (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), "найди", selection: scope);

    private static ChannelHistory History(ChannelReports? reports, Func<SearchGuildMessages, MessageMatches> search,
        Func<ulong, ulong, int, IReadOnlyList<ChannelMessage>>? around = null) =>
        new(1, 2, 900, 1000, 160, (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException())
        {
            Reports = reports,
            Directory = reports,
            RequesterId = 7,
            SearchPage = filters => Task.FromResult(search(filters)),
            AroundPage = (origin, anchor, count) => Task.FromResult(around!(origin, anchor, count)),
            FetchSource = (origin, id) => Task.FromResult<ChannelMessage?>(Item(id, origin, "источник"))
        };
}
