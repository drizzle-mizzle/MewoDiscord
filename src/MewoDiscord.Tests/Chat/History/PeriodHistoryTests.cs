using System.Text;
using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class PeriodHistoryTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 34, 56, TimeSpan.Zero);
    private static readonly ChannelClock _clock = new(_now, TimeZoneInfo.Utc);

    [Fact]
    public async Task ПоследнийЧасВключаетНачалоБезСамогоЗапросаИБолееРаннихСообщений()
    {
        var before = Item(_now.AddHours(-1).AddMilliseconds(-1), "before");
        var first = Item(_now.AddHours(-1), "first");
        var last = Item(_now.AddMilliseconds(-1), "last");
        var self = Item(_now, "self");
        var history = History("сводка за последний час", [before, first, last, self]);
        var tools = new ChatTools(null, history);
        Assert.Contains("read_period", tools.Available());
        Assert.Contains("2026-12-21 11:34:56", tools.Hint);
        var result = await tools.ExecuteAsync("read_period", "{}");
        Assert.Contains("complete; 2 messages", result.Text);
        Assert.DoesNotContain("before", result.Text);
        Assert.DoesNotContain("self", result.Text);
        Assert.True(result.Text.IndexOf(" first", StringComparison.Ordinal) < result.Text.IndexOf(" last", StringComparison.Ordinal));
        Assert.DoesNotContain("read_period", tools.Available());
        Assert.Empty(result.ImageDataUrls);
        Assert.Null(history.PartialCoverage);
        Assert.Equal("сводка", tools.IncludeResults(new("user", "сводка", [])).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ДвеСтраницыDiscordТребуютОдинВызовИнструмента(bool responses)
    {
        const string query = "что обсуждали за последний час?";
        var calls = new List<(ulong, int)>();
        var messages = Enumerable.Range(1, 150).Select(i => Item(_now.AddSeconds(-i), $"row-{i}")).ToArray();
        var tools = new ChatTools(null, History(query, messages, calls));
        Assert.Contains("12:34:56 +00:00", tools.TimeHint);
        var turn = new ChatGptClient.ChatTurn("user", query, []);
        var body = responses ? ChatGptClient.BuildResponsesRequestJson("m", 100, [], turn)
            : ChatGptClient.BuildChatRequestJson("m", 100, [], turn);
        var requests = 0;
        var response = await ChatGptClient.PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions",
            body, tools, json =>
            {
                if (++requests == 1)
                {
                    Assert.Empty(calls);
                    Assert.Contains("read_period", json);
                    return Task.FromResult(new ChatGptClient.ProxyResponse(responses
                        ? """{"output":[{"type":"function_call","call_id":"c","name":"read_period","arguments":"{}"}]}"""
                        : """{"choices":[{"message":{"tool_calls":[{"id":"c","type":"function","function":{"name":"read_period","arguments":"{}"}}]}}]}"""));
                }

                Assert.Contains("complete; 150 messages", json);
                Assert.Contains("row-150", json);
                Assert.Contains("row-1", json);
                Assert.Equal(2, calls.Count);
                return Task.FromResult(new ChatGptClient.ProxyResponse("answer"));
            });
        Assert.Equal("answer", response.Body);
        Assert.Equal(2, requests);
        Assert.Same(turn, tools.IncludeResults(turn));
    }

    [Fact]
    public async Task ТихийКаналЗаТриНеделиЧитаетсяОднойСтраницейДажеПослеСбросаСессии()
    {
        var calls = new List<(ulong, int)>();
        var messages = Enumerable.Range(0, 84).Select(i => Item(_now.AddHours(-1 - (i * 5)), $"topic-{i}")).ToArray();
        var history = History("с начала декабря", messages, calls);
        Assert.Contains("unavailable", await history.ReadMessagesAsync([$"{messages[^1].Id}"]));
        Assert.Empty(calls);
        var result = await history.ReadPeriodAsync(60000);
        Assert.Contains("complete; 84 messages", result);
        Assert.Contains("topic-83", result);
        Assert.Equal((SnowflakeUtils.ToSnowflake(_now), 100), Assert.Single(calls));
        var details = await history.ReadMessagesAsync([$"{messages[^1].Id}", $"{messages[^1].Id - 1}"]);
        Assert.Contains("topic-83", details);
        Assert.Contains("unavailable", details);
        Assert.Contains($"https://discord.com/channels/1/2/{messages[^1].Id}", details);
        Assert.DoesNotContain("topic-83", await history.ReadPageAsync());
    }

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(99, 1, false)]
    [InlineData(100, 2, false)]
    [InlineData(160, 2, false)]
    [InlineData(161, 2, true)]
    [InlineData(400, 2, true)]
    public async Task ПлотныйКаналНеТребуетПредварительногоПодсчёта(int count, int pages, bool partial)
    {
        var calls = new List<(ulong, int)>();
        var messages = Enumerable.Range(0, count).Select(i => Item(_now.AddSeconds(-1 - i), $"topic-{i}")).ToArray();
        var history = History("за последний час", messages, calls);
        var result = await history.ReadPeriodAsync(60000);
        Assert.Equal(pages, calls.Count);
        Assert.Contains(partial ? "partial: message limit" : "complete", result);
        Assert.Equal(partial, history.PartialCoverage != null);
        Assert.Contains($"{Math.Min(160, count)} messages", result);
        if (pages == 2)
        {
            Assert.Equal((messages[99].Id, 61), calls[1]);
        }

        Assert.DoesNotContain("topic-160", result);
        Assert.Equal(Math.Min(count, 160), result.Split("[message ").Length - 1);
    }

    [Fact]
    public async Task ДляСтарогоИнтервалаСразуИспользуетсяВерхняяГраница()
    {
        var calls = new List<(ulong, int)>();
        var end = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var messages = new[] { Item(end.AddDays(-1), "old"), Item(end, "later"), Item(_now.AddMinutes(-2), "recent") };
        var history = History("за 3 декабря", messages, calls);
        var result = await history.ReadPeriodAsync(30000);
        Assert.Equal(SnowflakeUtils.ToSnowflake(end), Assert.Single(calls).Item1);
        Assert.Contains(" old", result);
        Assert.DoesNotContain(" later", result);
        Assert.DoesNotContain(" recent", result);
    }

    [Fact]
    public async Task ЛимитТекстаСохраняетЦелыеЗаписиИПредупреждаетОНеполномПериоде()
    {
        var messages = Enumerable.Range(1, 150).Select(i => Item(_now.AddMinutes(-i), new string('я', 4000))).ToArray();
        var result = await History("сегодня", messages).ReadPeriodAsync(4096);
        Assert.True(Encoding.UTF8.GetByteCount(result) <= 4096);
        Assert.Contains("partial: text limit", result);
        Assert.Contains($"[message {messages[0].Id}]", result);
        Assert.DoesNotContain($"[message {messages[^1].Id}]", result);
        var enough = await History("сегодня", messages).ReadPeriodAsync(ChatTools.ExtraBytes);
        Assert.Contains("complete; 150 messages", enough);
        Assert.Contains("shortened texts: 150", enough);
        Assert.True(Encoding.UTF8.GetByteCount(enough) <= ChatTools.ExtraBytes);
    }

    [Fact]
    public async Task СетеваяОшибкаНаВторойСтраницеНеВыдаётПервуюЗаПолнуюСводку()
    {
        var batch = Enumerable.Range(1, 100).Select(i => Item(_now.AddSeconds(-i), "ok")).ToArray();
        var history = new ChannelHistory(1, 2, 1, SnowflakeUtils.ToSnowflake(_now), 160,
            (before, _) => before == SnowflakeUtils.ToSnowflake(_now)
                ? Task.FromResult<IReadOnlyList<ChannelMessage>>(batch)
                : throw new TimeoutException(), _ => throw new InvalidOperationException(), clock: _clock, query: "за час");
        Assert.Contains("partial: Discord unavailable; 100 messages", await history.ReadPeriodAsync(60000));
        Assert.NotNull(history.PartialCoverage);
    }

    [Fact]
    public async Task ИнструментЧтенияНеМожетСамНазначитьПериодДоСессии()
    {
        var calls = new List<(ulong, int)>();
        var tools = new ChatTools(null, History("он прав?", [Item(_now.AddDays(-1), "запрещено")], calls));
        Assert.DoesNotContain("read_period", tools.Available());
        var result = await tools.ExecuteAsync("read_period", """{"from":"2026-12-01"}""");
        Assert.Contains("unavailable", result.Text);
        Assert.Empty(calls);
        Assert.DoesNotContain("запрещено", (await tools.ExecuteAsync("read_history", "{}")).Text);
    }

    private static ChannelMessage Item(DateTimeOffset time, string text)
    {
        var id = SnowflakeUtils.ToSnowflake(time);
        return new ChannelMessage(id, 3, "Alex", text, new ChatMedia(id, [], null, false));
    }

    private static ChannelHistory History(string query, ChannelMessage[] messages, List<(ulong, int)>? calls = null) =>
        new(1, 2, SnowflakeUtils.ToSnowflake(_now.AddMinutes(-15)), SnowflakeUtils.ToSnowflake(_now) + 1, 160,
            (before, count) =>
            {
                calls?.Add((before, count));
                return Task.FromResult<IReadOnlyList<ChannelMessage>>([.. messages.Where(item => item.Id < before)
                    .OrderByDescending(item => item.Id).Take(count).Reverse()]);
            }, _ => throw new InvalidOperationException(), clock: _clock, query: query);
}
