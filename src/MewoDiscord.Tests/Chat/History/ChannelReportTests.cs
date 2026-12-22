using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class ChannelReportTests
{
    private const string Query = "сделай сводку чата за июль во всех каналах";
    private const string Preview = "я хочу тебя попросить сделать сводку чата из всех публичных каналов, какие каналы ты в неё включишь?";
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ОбщаяСводкаЗаменяетЛокальныйПросмотрИДоступнаВОбоихAPI(bool responses)
    {
        var reports = new ChannelReports(() => Channels(2), _ => true, (id, _) => History(id, 1),
            (_, _) => Task.FromResult("digest"), Query);
        var tools = Tools(reports);
        Assert.DoesNotContain("read_period", tools.Available());
        Assert.Contains("2026-07-01", tools.Hint);
        var turn = new ChatTurn("user", Query, []);
        var request = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var calls = 0;
        var answer = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", request, tools, json =>
        {
            if (++calls == 1)
            {
                Assert.Contains("summarize_channels", json);
                Assert.Contains("read_channel", json);
                Assert.Contains("list_channels", json);
                return Task.FromResult(new ProxyResponse(responses
                    ? """{"output":[{"type":"function_call","call_id":"c","name":"summarize_channels","arguments":"{}"}]}"""
                    : """{"choices":[{"message":{"tool_calls":[{"id":"c","type":"function","function":{"name":"summarize_channels","arguments":"{}"}}]}}]}"""));
            }

            Assert.Contains("digest", json);
            Assert.Contains("channel reports: 2", json);
            Assert.DoesNotContain("data-", json);
            return Task.FromResult(new ProxyResponse("answer"));
        });
        Assert.Equal("answer", answer.Body);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ПредпросмотрНеЧитаетКаналыИНеЗапускаетМодели()
    {
        var reports = new ChannelReports(() => Channels(3), id => id != 2, NeverOpen, NeverSummarize, Preview);
        Assert.True(ChannelReports.PublicOnly(Preview));
        Assert.False(ChannelReports.PublicOnly(Query));
        Assert.True(reports.PreviewOnly);
        var tools = Tools(reports);
        Assert.Equal(["list_channels"], tools.Available());
        var result = await tools.ExecuteAsync("list_channels", "{}");
        Assert.Contains("channel-1", result.Text);
        Assert.DoesNotContain("channel-2", result.Text);
        Assert.Contains("channel-3", result.Text);
        Assert.Contains("unavailable", (await tools.ExecuteAsync("summarize_channels", "{}")).Text);
        var reply = ChatGptSessionHandler.PreviewChannels(reports);
        Assert.Contains("<#1>", reply);
        Assert.DoesNotContain("<#2>", reply);
        Assert.Contains("<#3>", reply);
        Assert.False(reports.Ran);
    }

    [Fact]
    public async Task СписокУчастниковОбязателенДажеДляПредпросмотра()
    {
        var reports = new ChannelReports(() => throw new InvalidOperationException(), _ => true, NeverOpen,
            NeverSummarize, Query, () => false);
        Assert.True(reports.Explicit);
        Assert.Empty(reports.Preview());
        Assert.DoesNotContain("list_channels", Tools(reports).Available());
        Assert.Contains("unavailable", await reports.SummarizeAsync([], 64000));
        Assert.Contains("unavailable", await reports.ReadAsync("1", 4096));
    }

    [Fact]
    public async Task ЗапрещённыйКаналНельзяПодставитьВручную()
    {
        var reports = new ChannelReports(() => Channels(3), id => id != 2, NeverOpen, NeverSummarize, Query);
        Assert.Contains("unavailable", await reports.ReadAsync("2", 64000));
        Assert.Contains("unavailable", await reports.ReadAsync("999", 64000));
        Assert.Contains("unavailable", await reports.SummarizeAsync(["1", "99"], 64000));
        Assert.False(reports.Ran);
        var result = await reports.SummarizeAsync(["2"], 64000);
        Assert.DoesNotContain("<#2>", result);
        Assert.Equal(1, reports.Skipped);
    }

    [Fact]
    public async Task ПрямоеЧтениеУказанногоКаналаНеЗапускаетСводки()
    {
        var reports = new ChannelReports(() => Channels(3), _ => true, (id, _) => History(id, 3), NeverSummarize, "что писали за июль в <#2>?");
        Assert.Equal(2UL, Assert.Single(reports.Preview()).Id);
        var tools = Tools(reports);
        var result = await tools.ExecuteAsync("read_channel", """{"channel":"2"}""");
        Assert.Contains("data-2", result.Text);
        Assert.DoesNotContain("data-1", result.Text);
        Assert.Contains("unavailable", (await tools.ExecuteAsync("read_channel", """{"channel":"3"}""")).Text);
        Assert.DoesNotContain("data-2", tools.IncludeResults(new("user", "question", [])).Text);
    }

    [Theory]
    [InlineData("read_channel", "1234567890123456789")]
    [InlineData("read_channel", "<#1234567890123456789>")]
    [InlineData("summarize_channels", "1234567890123456789")]
    [InlineData("summarize_channels", "<#1234567890123456789>")]
    public async Task МесячнаяСводкаИзКонсолиПоУпоминаниюКанала(string tool, string argument)
    {
        const ulong source = 1234567890123456789;
        const string query = "<@2> ну-ка сделай сводку канала <#1234567890123456789> за месяц";
        var audience = ChannelAudience.Create(4, 1, 2, false, [(1, false), (2, true), (3, true), (4, true)],
            _ => new ChannelPermissions(viewChannel: true, readMessageHistory: true));
        Assert.NotNull(audience);
        var reports = new ChannelReports(() => [new(7, "консоль"), new(source, "😺чятик")],
            id => id == source && audience.CanRead(reader => new ChannelPermissions(viewChannel: true, readMessageHistory: reader != 4)),
            (id, _) => History(id, 1, query: query, posted: _now.AddDays(-5)),
            NeverSummarize, query);

        Assert.True(reports.Explicit);
        Assert.False(reports.SummaryBlocked);
        var tools = Tools(reports, query);
        Assert.Contains("2026-11-21 12:00:00", tools.Hint);
        Assert.DoesNotContain("read_period", tools.Available());
        var args = tool == "read_channel" ? $$"""{"channel":"{{argument}}"}""" : $$"""{"ids":["{{argument}}"]}""";
        var result = await tools.ExecuteAsync(tool, args);
        Assert.Contains($"data-{source}", result.Text);
        Assert.Equal(0, tools.Job.Done);
    }

    [Fact]
    public async Task УпоминаниеНеПозволяетОбойтиЗапретИлиПодменитьКанал()
    {
        var reports = new ChannelReports(() => Channels(3), id => id != 2, NeverOpen, NeverSummarize,
            "сделай сводку канала <#2> за месяц");
        Assert.True(reports.SummaryBlocked);
        Assert.Contains("unavailable", await reports.ReadAsync("<#2>", 4096));
        Assert.Contains("unavailable", await reports.ReadAsync("<#1>", 4096));
        Assert.Contains("unavailable", await reports.SummarizeAsync(["<#1>"], 4096));
        Assert.Contains("unavailable", await reports.SummarizeAsync(["<#1> <#2>"], 4096));
        Assert.False(reports.Ran);
    }

    [Fact]
    public async Task СводкиИзолированыДваРаботникаПустыеКаналыПропускаются()
    {
        var current = 0;
        var peak = 0;
        var calls = 0;
        var transcripts = new System.Collections.Concurrent.ConcurrentBag<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new ChannelReports(() => Channels(5), _ => true, (id, _) => History(id, id == 5 ? 0 : 1),
            async (text, token) =>
            {
                transcripts.Add(text);
                Interlocked.Increment(ref calls);
                var count = Interlocked.Increment(ref current);
                if (count >= 2)
                {
                    Interlocked.Exchange(ref peak, count);
                    ready.TrySetResult();
                }

                await ready.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                Interlocked.Decrement(ref current);
                return "short digest";
            }, Query);
        var tools = Tools(reports);
        Assert.Contains("summarize_channels", tools.Available());
        var result = await tools.ExecuteAsync("summarize_channels", "{}");
        Assert.Equal(2, peak);
        Assert.Equal(4, calls);
        Assert.All(transcripts, text => Assert.Equal(2, text.Split("data-").Length));
        Assert.Contains("short digest", result.Text);
        Assert.Contains("[no messages]", result.Text);
        Assert.DoesNotContain("data-", result.Text);
        Assert.Empty(tools.Available());
        Assert.Equal(0, reports.Skipped);
        Assert.Equal(0, reports.Incomplete);
        var original = new ChatTurn("user", Query, []);
        Assert.Same(original, tools.IncludeResults(original));
        Assert.DoesNotContain("short digest", original.Text);
    }

    [Fact]
    public async Task ВременнаяОшибкаОдногоКаналаНеОтменяетОстальные()
    {
        var reports = new ChannelReports(() => Channels(3), _ => true, (id, _) =>
            id == 3 ? throw new TimeoutException() : History(id, id == 1 ? 10 : 1, limit: 3),
            (_, _) => Task.FromResult("ok"), Query);
        var result = await reports.SummarizeAsync([], 64000);
        Assert.Contains("<#1>, complete; 10 messages", result);
        Assert.Contains("<#2>, complete; 1 messages", result);
        Assert.DoesNotContain("<#3>", result);
        Assert.Equal(1, reports.Skipped);
        Assert.Equal(0, reports.Incomplete);
    }

    [Fact]
    public async Task ИзменениеДоступаБлокируетПередачуИДоставку()
    {
        var denied = 0UL;
        var reports = new ChannelReports(() => Channels(2), id => denied != id, (id, _) => History(id, 1),
            (_, _) => Task.FromResult("ok"), Query);
        await reports.SummarizeAsync([], 64000);
        Assert.True(reports.CanDeliver);
        denied = 1;
        Assert.False(reports.CanDeliver);

        var changed = new ChannelReports(() => Channels(1), _ => denied == 1, (id, _) =>
        {
            denied = 0;
            return History(id, 1);
        }, NeverSummarize, Query);
        Assert.DoesNotContain("data-", await changed.SummarizeAsync([], 64000));
        Assert.Equal(1, changed.Skipped);
    }

    [Fact]
    public async Task ЛимитНаКаналыИЗапретПовторнойРассылки()
    {
        var opened = 0;
        var reports = new ChannelReports(() => Channels(30), _ => true, (id, _) =>
        {
            Interlocked.Increment(ref opened);
            return History(id, 0);
        }, NeverSummarize, Query);
        await reports.SummarizeAsync([], 64000);
        Assert.Contains("unavailable", await reports.SummarizeAsync([], 64000));
        Assert.Equal(ChannelReports.MaxChannels, opened);
        Assert.Equal(30 - ChannelReports.MaxChannels, reports.Skipped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ПрямаяСводкаПослеНовойСессииЧитаетУпоминаниеДоПервогоЗапросаМодели(bool responses)
    {
        const ulong source = 1234567890123456789;
        const string query = "<@123456789012345678> ну-ка сделай сводку канала <#1234567890123456789> за месяц";
        var opened = new List<ulong>();
        var reports = new ChannelReports(() => [new(2, "консоль"), new(source, "😺чятик")], _ => true,
            (id, _) =>
            {
                opened.Add(id);
                return History(id, 2, query: query, posted: _now.AddDays(-12));
            }, NeverSummarize, query);
        using var job = new ReportJob();
        var local = new ChannelHistory(1, 2, SnowflakeUtils.ToSnowflake(_now.AddSeconds(-5)),
            SnowflakeUtils.ToSnowflake(_now), 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), clock: new(_now, TimeZoneInfo.Utc), query: query)
        { Reports = reports };
        var tools = new ChatTools(null, local, job: job);
        var turn = new ChatTurn("user", query, []);
        var prepared = await tools.PrepareAsync([turn]);
        Assert.NotNull(prepared);
        Assert.Equal(source, Assert.Single(opened));
        Assert.Equal(2, job.Total.Count);
        Assert.Empty(tools.Available());
        var input = Assert.Single(prepared);
        var body = responses ? BuildResponsesRequestJson("m", 100, [], input) : BuildChatRequestJson("m", 100, [], input);
        var sent = 0;
        var result = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", body,
            tools, json =>
            {
                sent++;
                Assert.Contains($"data-{source}", json);
                Assert.Contains("channel reports: 1", json);
                Assert.DoesNotContain("summarize_channels", json);
                return Task.FromResult(new ProxyResponse("answer"));
            });
        Assert.Equal("answer", result.Body);
        Assert.Equal(1, sent);
        Assert.Equal(input.Text, Assert.Single(tools.WithResults([turn])).Text);
        Assert.Single(opened);
        Assert.DoesNotContain("data-", tools.IncludeResults(turn).Text);
    }

    [Theory]
    [InlineData("Почему не получилось?")]
    [InlineData("Почему не получилась сводка канала <#2> за месяц?")]
    [InlineData("Какие каналы войдут в сводку за месяц, включая <#2>?")]
    [InlineData("Не делай сводку <#2> за месяц")]
    [InlineData("Сделай сводку канала <#2>")]
    [InlineData("Сделай сводку за месяц в этом канале")]
    public async Task УточненияИНеоднозначныеЗапросыНеНачинаютЧтениеСами(string query)
    {
        var reports = new ChannelReports(() => Channels(2), _ => true, NeverOpen, NeverSummarize, query);
        var turn = new ChatTurn("user", query, []);
        var tools = Tools(reports, query);
        Assert.Same(turn, Assert.Single((await tools.PrepareAsync([turn]))!));
        Assert.False(tools.Job.Started);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("denied")]
    [InlineData("network")]
    public async Task ПриПроблемахИлиПустойИсторииМодельНеПридумываетПричину(string scenario)
    {
        const string query = "Сделай сводку канала <#2> за месяц";
        var reports = new ChannelReports(() => Channels(2), _ => scenario != "denied",
            (id, _) => scenario == "empty" ? History(id, 0, query: query) : throw new TimeoutException(), NeverSummarize, query);
        var tools = Tools(reports, query);
        Assert.Null(await tools.PrepareAsync([new ChatTurn("user", query, [])]));
        Assert.Equal(scenario == "empty", tools.EmptyReport);
        Assert.Equal(scenario == "denied", tools.Job.AccessDenied);
        Assert.Equal(scenario == "network", tools.Job.Started && !tools.Job.AccessDenied && tools.Job.Channels == 0);
    }

    [Fact]
    public async Task СмешаннаяСводкаСохраняетВсеИсточникиДажеПриПопыткеСузитьЗапрос()
    {
        const string query = "сводка из <#1> и <#2> за июль";
        var reports = new ChannelReports(() => Channels(3), _ => true, (id, _) => History(id, 1),
            (_, _) => Task.FromResult("digest"), query, selection: ChannelSelection.Parse(query, []));
        Assert.Contains("unavailable", await reports.SummarizeAsync(["1"], 64000));
        Assert.False(reports.Ran);
        var tools = Tools(reports, query);
        var input = await tools.PrepareAsync([new ChatTurn("user", query, [])]);
        Assert.Contains("channel reports: 2", Assert.Single(input!).Text);
        Assert.Equal([1UL, 2UL], reports.Exposed.Order());
        Assert.Equal(0, reports.Skipped);
    }

    private static ChatTools Tools(ChannelReports reports, string query = Query) => new(null,
        new ChannelHistory(1, 2, 1, SnowflakeUtils.ToSnowflake(_now), 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), clock: new(_now, TimeZoneInfo.Utc), query: query)
        { Reports = reports });

    private static ReportChannel[] Channels(int count) =>
        [.. Enumerable.Range(1, count).Select(i => new ReportChannel((ulong)i, $"channel-{i}"))];

    private static ChannelHistory History(ulong channel, int count, int limit = 160, string query = Query, DateTimeOffset? posted = null)
    {
        var id = SnowflakeUtils.ToSnowflake(posted ?? new DateTimeOffset(2026, 7, 5, 12, 0, 0, TimeSpan.Zero));
        var entries = Enumerable.Range(1, count).Select(i => new ChannelMessage(id + (ulong)i, 5, "Alex",
            $"data-{channel}", new ChatMedia(id + (ulong)i, [], null, false))).ToArray();
        return new ChannelHistory(1, channel, 1, SnowflakeUtils.ToSnowflake(_now), limit,
            (before, size) => Task.FromResult<IReadOnlyList<ChannelMessage>>([.. entries.Where(m => m.Id < before).Reverse().Take(size)]),
            _ => throw new InvalidOperationException(), clock: new(_now, TimeZoneInfo.Utc), query: query);
    }

    private static ChannelHistory NeverOpen(ulong id, CancellationToken token) => throw new InvalidOperationException();

    private static Task<string> NeverSummarize(string transcript, CancellationToken token) => throw new InvalidOperationException();
}
