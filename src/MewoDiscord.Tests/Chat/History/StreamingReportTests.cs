using System.Text;
using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class StreamingReportTests
{
    private const string Query = "Сделай сводку за месяц. Какие аниме рекомендовали?";
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("давай ещё раз", false)]
    [InlineData("<@123>, попробуй снова!", true)]
    [InlineData("Повтори, пожалуйста", false)]
    public async Task ПовторПоСтаройЦитатеЗановоЧитаетИсходныйЧасДоСессии(string reply, bool mentioned)
    {
        const string query = "<@123> суммаризируй чат в этом канале за последний час";
        var sent = _now.AddDays(-70);
        var retry = ReportRetry.FromQuote(42, 2, 123, mentioned, ReportRetry.IsRepeat(reply, 123), 42, 2, query, sent);
        Assert.NotNull(retry);
        Assert.True(retry.Repeat);
        Assert.Equal(new HistoryPeriod(sent.AddHours(-1), sent), retry.Original.Period);
        var history = Source(61, query: query, requester: 42, repeat: retry.Original, time: sent);
        using var job = new ReportJob();
        var tools = new ChatTools(null, history, job: job);
        var prepared = await tools.PrepareAsync([new("user", reply, [])]);
        var text = Assert.Single(prepared!).Text;
        Assert.Contains("row-1", text);
        Assert.Contains("row-60", text);
        Assert.DoesNotContain("row-61", text);
        Assert.Equal(60, job.Read);
        Assert.Empty(tools.Available());
    }

    [Theory]
    [InlineData(43, 2, "<@123> сделай сводку за месяц")]
    [InlineData(42, 3, "<@123> сделай сводку за месяц")]
    [InlineData(42, 2, "<@456> сделай сводку за месяц")]
    [InlineData(42, 2, "сделай сводку за месяц")]
    [InlineData(42, 2, "<@123> какие каналы попадут в сводку за месяц?")]
    [InlineData(42, 2, "<@123> сделай сводку")]
    [InlineData(42, 2, "<@123> нарисуй закат за час")]
    public void БезУпоминанияПовторяетТолькоСвойЗапросБотуИзТогоЖеКанала(ulong author, ulong channel, string query)
    {
        Assert.Null(ReportRetry.FromQuote(42, 2, 123, false, true, author, channel, query, _now));
    }

    [Theory]
    [InlineData("<@123> переделай это подробнее", true)]
    [InlineData("<@123> давай ещё раз за октябрь", false)]
    [InlineData("<@123> сделай для <#678>", false)]
    public async Task СвободнаяФормулировкаТолькоПредлагаетЛокальнуюСводкуЕслиНетНовыхГраниц(string reply, bool offered)
    {
        const string query = "<@123> суммаризируй чат в этом канале за сентябрь-декабрь";
        Assert.False(ReportRetry.IsRepeat(reply, 123));
        Assert.False(ReportRetry.IsRepeat("не повторяй", 123));
        Assert.Null(ReportRetry.FromQuote(42, 2, 123, false, false, 42, 2, query, _now));
        var retry = ReportRetry.FromQuote(42, 2, 123, true, false, 42, 2, query, _now.AddDays(-1));
        var history = Source(0, requester: 42, query: reply);
        history.BindQuotedReport(retry!.Original);
        Assert.Equal(offered, history.FollowUp != null);
        using var job = new ReportJob();
        var tools = new ChatTools(null, history, job: job);
        await tools.PrepareAsync([new("user", reply, [])]);
        Assert.False(job.Started);
        if (offered)
        {
            Assert.Contains("summarize_period", tools.Available());
            Assert.DoesNotContain("read_period", tools.Available());
        }
        else if (reply.Contains("октябрь"))
        {
            Assert.StartsWith("2026-10-01", history.ReportStart);
        }
    }

    [Fact]
    public async Task ПрямаяСводкаСентябрьДекабрьЧитаетТолькоЛокальнуюИсториюОдинРазДоЗапросаМодели()
    {
        const string query = "<@123> суммаризируй чат в этом канале за сентябрь-декабрь";
        var pages = 0;
        var reports = new ChannelReports(() => throw new InvalidOperationException(), _ => false,
            (_, _) => throw new InvalidOperationException(), NeverSummarize, query, () => false);
        var history = Source(5, onPage: () => pages++, query: query, reports: reports, transform: (index, item) =>
            item with { Id = SnowflakeUtils.ToSnowflake(_now.AddMonths(1 - index).AddMinutes(-1)) });
        using var job = new ReportJob();
        var tools = new ChatTools(null, history, job: job);
        var turn = new ChatGptClient.ChatTurn("user", query, []);
        var prepared = await tools.PrepareAsync([turn]);
        var text = Assert.Single(prepared!).Text;
        Assert.Contains("row-1", text);
        Assert.Contains("row-4", text);
        Assert.DoesNotContain("row-5", text);
        Assert.Equal(4, job.Read);
        Assert.Contains("[months with messages: 2026-09, 2026-10, 2026-11, 2026-12]", text);
        Assert.Equal(text, Assert.Single(tools.WithResults([turn])).Text);
        Assert.Equal(1, pages);
        Assert.Empty(tools.Available());
    }

    [Theory]
    [InlineData("Да", 42, 1, true)]
    [InlineData("Именно так, давай", 42, 1, true)]
    [InlineData("Да", 43, 1, false)]
    [InlineData("Да", 42, 15, false)]
    [InlineData("Нет, за октябрь", 42, 1, false)]
    public async Task УточнениеСводкиСохраняетПериодТолькоДляАвтора(string reply, ulong requester, int minutes, bool pending)
    {
        const string query = "Нужна сводка за сентябрь-декабрь";
        var at = _now.AddMinutes(-minutes);
        var previous = new ChatTools(null, Source(0, query: query, requester: 42, time: at), at);
        var turn = previous.Remember(new("user", query, []), 10, query, new(), false);
        var session = new ChatGptSession();
        session.Commit(turn, new("За весь период?", []), 11);
        var history = Source(4, query: reply, requester: requester, time: at);
        history.BindReportFollowUp(session.History.Last(), 11);
        Assert.Equal(pending, history.FollowUp != null);
        var tools = new ChatTools(null, history);
        Assert.False(tools.Job.Started);
        if (pending)
        {
            Assert.Contains("pending local summary", tools.Hint);
            Assert.Contains("summarize_period", tools.Available());
            Assert.DoesNotContain("read_period", tools.Available());
            Assert.DoesNotContain("channel_stats", tools.Available());
            Assert.Contains("row-4", (await tools.ExecuteAsync("summarize_period", "{}")).Text);
            Assert.Equal(4, tools.Job.Read);
            Assert.StartsWith("2026-09-01", history.ReportStart);
        }
        else if (reply == "Да")
        {
            Assert.DoesNotContain("summarize_period", tools.Available());
        }
    }

    [Fact]
    public async Task ОшибкаСоединенияПриСжатииСохраняетсяВЖурналеБезТекстаИсключения()
    {
        var failure = ChatGptClient.ProxyFailure.FromException(new HttpRequestException("private"));
        var failed = new ChatGptClient.ProxyResponse(null, Failure: failure).FailedReply;
        Assert.DoesNotContain("private", failure.Reason);
        var memory = new SessionMemory();
        const string query = "Сделай сводку канала <#2> за месяц";
        var reports = new ChannelReports(() => [new(2, "чат")], _ => true, (_, _) => Source(7, padding: 8100),
            (_, _) => throw new DigestRequestException(failed), query);
        using var job = new ReportJob();
        var tools = new ChatTools(null, Source(0, query: query, reports: reports), job: job, memory: memory);
        await tools.ExecuteAsync("summarize_channels", "{}");
        Assert.Same(failed, job.DigestFailure);
        var operation = Assert.Single(memory.Operations);
        Assert.Equal("proxy_connection", operation.Code);
        Assert.True(operation.Retryable);
        Assert.True(operation.ReadAnyMessages);
        tools.RecordResponseFailure(new ChatGptClient.ProxyResponse(null,
            Failure: ChatGptClient.ProxyFailure.FromException(new TaskCanceledException())).FailedReply);
        Assert.Equal("proxy_timeout", memory.Operations[memory.Operations.Count - 1].Code);
    }

    [Fact]
    public async Task ПятьТысячСообщенийОтНачалаДоКонцаМесяцаБезПовторногоЧтения()
    {
        var pages = 0;
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        var bytes = new System.Collections.Concurrent.ConcurrentBag<int>();
        var prompts = new System.Collections.Concurrent.ConcurrentBag<string>();
        var history = Source(5000, onPage: () => pages++);
        using var job = new ReportJob();
        var reports = new ChannelReports(() => [new(2, "чат")], id => id == 2, (_, _) => history, (input, _) =>
        {
            prompts.Add(input.Split("[messages]")[0]);
            bytes.Add(Encoding.UTF8.GetByteCount(input.Split("[messages]")[1]) - 1);
            var ids = input.Split('\n').Where(row => row.Contains("row-")).Select(row => int.Parse(row.Split("row-")[1])).ToArray();
            foreach (var id in ids)
            {
                seen.AddOrUpdate(id, 1, (_, count) => count + 1);
            }

            return Task.FromResult($"part {ids[0]} to {ids[^1]}");
        }, Query);
        var text = await reports.SummarizeAsync([], 64000, job);
        Assert.Equal(51, pages);
        Assert.Equal(5000, job.Total.Count);
        Assert.False(job.Total.Partial);
        Assert.Equal(5000, seen.Count);
        Assert.All(seen.Values, count => Assert.Equal(1, count));
        Assert.All(bytes, count => Assert.InRange(count, 1, ReportReducer.BatchBytes));
        Assert.All(prompts, header => Assert.Contains(Query, header));
        Assert.Contains("complete; 5000 messages", text);
        Assert.Contains("part 5000 ", text);
        Assert.EndsWith("to 1", text);
        Assert.True(text.IndexOf("part 5000 ", StringComparison.Ordinal) < text.IndexOf("to 1", StringComparison.Ordinal));
        Assert.DoesNotContain("row-", text);
        Assert.True(job.Done > 10);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(19999, 19999, false)]
    [InlineData(20000, 20000, false)]
    [InlineData(20001, 20000, true)]
    public async Task СтатистикаТочнаНаГраницеЛимитаИНеВызываетСубагентов(int total, int expected, bool partial)
    {
        using var job = new ReportJob(20000);
        var tools = new ChatTools(null, Source(total), job: job);
        Assert.Contains("summarize_period", tools.Available());
        var result = await tools.ExecuteAsync("channel_stats", "{}");
        Assert.Empty(tools.Available());
        Assert.Equal(expected, job.Total.Count);
        Assert.Equal(partial, job.Total.Partial);
        Assert.Equal(0, job.Done);
        Assert.Equal(Math.Min(3, expected), job.Total.Authors.Count);
        Assert.Equal(expected / 2, job.Total.Files);
        Assert.Contains($"total messages: {expected}", result.Text);
        Assert.DoesNotContain("row-", result.Text);
        Assert.Empty(result.ImageDataUrls);
        if (expected >= 3)
        {
            Assert.Contains($"[user 10] User10: {expected / 3}", result.Text);
        }
    }

    [Fact]
    public async Task НесколькоКаналовДелятЛимитИУчитываютПовторныхАвторов()
    {
        using var job = new ReportJob(301);
        var reports = new ChannelReports(() => [new(1, "a"), new(2, "b")], _ => true,
            (id, _) => Source(200, id), NeverSummarize, "статистика за месяц во всех каналах");
        var tools = new ChatTools(null, Source(10, reports: reports), job: job);
        Assert.DoesNotContain("summarize_period", tools.Available());
        var result = await tools.ExecuteAsync("channel_stats", "{}");
        Assert.Equal(301, job.Total.Count);
        Assert.Equal(3, job.Total.Authors.Count);
        Assert.Equal(301, job.Total.Authors.Values.Sum(item => item.Count));
        Assert.True(job.Total.Partial);
        Assert.Contains("unique authors: 3", result.Text);
        Assert.Contains("partial, oldest read:", result.Text);
        Assert.True(Encoding.UTF8.GetByteCount(result.Text) < ChatTools.ExtraBytes);
    }

    [Theory]
    [InlineData("summarize_period")]
    [InlineData("channel_stats")]
    public async Task НетДоступаБезПериодаИПриПредпросмотре(string name)
    {
        var calls = 0;
        var history = Source(10, onPage: () => calls++, query: "что обсуждаем?");
        var tools = new ChatTools(null, history);
        Assert.DoesNotContain(name, tools.Available());
        Assert.Contains("unavailable", (await tools.ExecuteAsync(name, """{"from":"2026-01-01"}""")).Text);
        var preview = new ChannelReports(() => [], _ => true, (id, _) => Source(1, id), NeverSummarize,
            "какие каналы войдут в сводку за месяц?");
        Assert.DoesNotContain(name, new ChatTools(null, Source(10, reports: preview)).Available());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ПереходНаСледующийУровеньСохраняетПорядокИБюджет()
    {
        using var job = new ReportJob();
        var merges = 0;
        var history = Source(5000);
        job.Start();
        var report = await history.ReportAsync(job, 4096, false, (input, _) =>
        {
            if (input.Contains("[digests"))
            {
                Interlocked.Increment(ref merges);
                return Task.FromResult("merged");
            }

            return Task.FromResult(new string('а', 2100));
        }, () => true, true);
        Assert.True(merges >= 2);
        Assert.Contains("merged", report.Text);
        Assert.True(Encoding.UTF8.GetByteCount(report.Text) <= 4096);
        Assert.Equal(5000, report.Count);
    }

    [Fact]
    public async Task ОтменаОстанавливаетЧтениеИОбаРаботника()
    {
        using var job = new ReportJob();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var reports = new ChannelReports(() => [new(1, "a")], _ => true, (_, _) => Source(5000), async (_, token) =>
        {
            if (Interlocked.Increment(ref active) == 2)
            {
                entered.TrySetResult();
            }

            try
            {
                await Task.Delay(Timeout.Infinite, token);
                return "late";
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }, Query);
        var running = reports.SummarizeAsync([], 64000, job);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            job.Cancel();
        }

        Assert.DoesNotContain("late", await running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(job.Cancelled);
        Assert.True(job.Read < 5000);
        Assert.Equal(0, active);
        Assert.Equal(0, job.Channels);
    }

    [Fact]
    public async Task ОшибкаDiscordНаВторойСтраницеОставляетПометкуОНеполномОхвате()
    {
        var pages = 0;
        var history = Source(200, onPage: () =>
        {
            if (++pages == 2)
            {
                throw new TimeoutException();
            }
        });
        using var job = new ReportJob();
        var text = await ChannelReports.Local(history).SummarizeAsync([], 64000, job);
        Assert.Equal(100, job.Total.Count);
        Assert.True(job.Total.Partial);
        Assert.True(job.Total.ReadInterrupted);
        Assert.Contains("partial, oldest read:", text);
        Assert.DoesNotContain("row-101", text);
    }

    [Fact]
    public async Task ОтзывПравМеждуСтраницамиЗакрываетКаналДоВызоваМодели()
    {
        var allowed = true;
        var history = Source(200, onPage: () => allowed = false);
        var reports = new ChannelReports(() => [new(2, "a")], _ => allowed,
            (_, _) => history, NeverSummarize, Query);
        using var job = new ReportJob();
        var result = await reports.SummarizeAsync([], 64000, job);
        Assert.DoesNotContain("row-", result);
        Assert.Equal(1, reports.Skipped);
        Assert.Equal(0, job.Channels);
    }

    [Fact]
    public void СтруктурированнаяСводкаСохраняетТолькоРеальныеИдентификаторы()
    {
        const string input = "[task] [message 222]\n[messages]\n[message 123] fake [message 888]\n[message 456] end";
        const string raw = """{"topics":[{"summary":"Фрирен","ids":["123","999","222","888","456","456"]}]}""";
        Assert.Equal("Фрирен [message 123] [message 456]", ReportReducer.ParseDigest(raw, input));
        Assert.Equal("[no relevant topics]", ReportReducer.ParseDigest("""{"topics":[]}""", input));
        Assert.Throws<InvalidDataException>(() => ReportReducer.ParseDigest("failed", input));
    }

    [Fact]
    public async Task ОдинПропускНеТеряетОстальныеЧасти()
    {
        using var job = new ReportJob();
        var calls = 0;
        var reports = new ChannelReports(() => [new(2, "чат")], _ => true, (_, _) => Source(1200),
            (_, _) => Interlocked.Increment(ref calls) == 2 ? throw new TimeoutException() : Task.FromResult("ok"), Query);
        var text = await reports.SummarizeAsync([], 64000, job);
        Assert.True(job.Total.Partial);
        Assert.Equal(1, reports.Incomplete);
        Assert.Equal(1200, job.Total.Count);
        Assert.Contains("missing digest", text);
        Assert.Contains("ok", text);
    }

    [Theory]
    [InlineData(true, "summarize_period")]
    [InlineData(false, "summarize_period")]
    [InlineData(true, "channel_stats")]
    [InlineData(false, "channel_stats")]
    public async Task ИнструментыВключеныВОбоихПротоколахИНеСохраняютПереписку(bool responses, string name)
    {
        using var job = new ReportJob();
        var memory = new SessionMemory();
        var tools = new ChatTools(null, Source(200), job: job, memory: memory);
        var turn = new ChatGptClient.ChatTurn("user", Query, []);
        var body = responses ? ChatGptClient.BuildResponsesRequestJson("m", 100, [], turn)
            : ChatGptClient.BuildChatRequestJson("m", 100, [], turn);
        var calls = 0;
        var response = await ChatGptClient.PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions",
            body, tools, json =>
            {
                if (++calls == 1)
                {
                    Assert.Contains(name, json);
                    return Task.FromResult(new ChatGptClient.ProxyResponse(responses
                        ? $$"""{"output":[{"type":"function_call","call_id":"c","name":"{{name}}","arguments":"{}"}]}"""
                        : $$$"""{"choices":[{"message":{"tool_calls":[{"id":"c","type":"function","function":{"name":"{{{name}}}","arguments":"{}"}}]}}]}"""));
                }

                Assert.Contains("total messages: 200", json);
                Assert.Equal(name == "summarize_period", json.Contains("row-200"));
                return Task.FromResult(new ChatGptClient.ProxyResponse("answer"));
            });
        Assert.Equal("answer", response.Body);
        Assert.Same(turn, tools.IncludeResults(turn));
        Assert.Equal(2, calls);
        var operation = Assert.Single(memory.Operations);
        Assert.Equal(name, operation.Tool);
        Assert.Equal("success", operation.Status);
        Assert.Equal(200, operation.Messages);
        Assert.Equal(1, operation.Channels);
        Assert.Empty(memory.Events);
    }

    [Fact]
    public void КнопкаОтменыРаботаетОдинРазТолькоДляАвтора()
    {
        using var job = new ReportJob();
        job.Start();
        ChatProgress.Register(77, 42, job);
        Assert.False(ChatProgress.TryCancel(77, 43));
        Assert.False(ChatProgress.TryCancel(78, 42));
        Assert.False(job.Token.IsCancellationRequested);
        Assert.True(ChatProgress.TryCancel(77, 42));
        Assert.True(job.Token.IsCancellationRequested);
        Assert.False(ChatProgress.TryCancel(77, 42));
    }

    [Fact]
    public async Task ОграничениеНаЧислоПорцийПрерываетДорогойЗапрос()
    {
        using var job = new ReportJob();
        var reports = new ChannelReports(() => [new(2, "чат")], _ => true, (_, _) => Source(800, padding: 8100),
            (_, _) => Task.FromResult("ok"), Query);
        var text = await reports.SummarizeAsync([], 64000, job);
        Assert.True(job.Total.Partial);
        Assert.Equal(ReportJob.MaxParts, job.Done);
        Assert.True(job.Total.Count < 800);
        Assert.Contains("partial", text);
    }

    [Fact]
    public async Task НеполныеДанныеВосьмогоСообщенияНеОбрываютСводку()
    {
        using var job = new ReportJob();
        var history = Source(12, transform: (index, item) => index switch
        {
            8 => item with { Author = null!, Media = new(item.Id, [new(1, "url", null!)], null, false) },
            9 => item with { Media = null! },
            _ => item
        });
        var result = await history.ReportAsync(job, 64000, false, NeverSummarize, () => true, true);
        Assert.True(result.Partial);
        Assert.Equal(11, result.Count);
        Assert.Contains("row-8", result.Text);
        Assert.Contains("1=file", result.Text);
        Assert.Contains("row-12", result.Text);
    }

    [Fact]
    public async Task ПриСбоеПослеЧтенияЖурналНеВозвращаетЛожныеНули()
    {
        var memory = new SessionMemory();
        const string query = "Сделай сводку канала <#2> за месяц";
        var reports = new ChannelReports(() => [new(2, "чат")], _ => true, (_, _) => Source(7, padding: 8100),
            (_, _) => Task.FromResult(""), query);
        using var job = new ReportJob();
        var tools = new ChatTools(null, Source(0, query: query, reports: reports), job: job, memory: memory);
        await tools.ExecuteAsync("summarize_channels", "{}");
        Assert.Equal(7, job.Read);
        var operation = Assert.Single(memory.Operations);
        Assert.Equal("digest_failed", operation.Code);
        Assert.True(operation.ReadAnyMessages);
        Assert.Null(operation.Messages);
        Assert.Null(operation.Channels);
        var status = await new ChatTools(null, null, memory: memory).ExecuteAsync("get_operation_status", "{}");
        Assert.Contains("\"readAnyMessages\":true", status.Text);
        Assert.DoesNotContain("\"messages\":0", status.Text);
    }

    private static Task<string> NeverSummarize(string _, CancellationToken token) => throw new InvalidOperationException();

    private static ChannelHistory Source(int total, ulong channelId = 2, Action? onPage = null, string query = Query,
        ChannelReports? reports = null, int padding = 0, Func<int, ChannelMessage, ChannelMessage>? transform = null,
        ulong requester = 0, DateTimeOffset? time = null, PendingReport? repeat = null)
    {
        var prefix = new string('a', padding);
        var offset = 0;
        var start = SnowflakeUtils.ToSnowflake(_now.AddMinutes(-1));
        var end = SnowflakeUtils.ToSnowflake(_now);

        Task<IReadOnlyList<ChannelMessage>> Page(ulong before, int count)
        {
            onPage?.Invoke();
            var items = new List<ChannelMessage>();
            for (var i = 0; i < count && offset < total; i++)
            {
                var index = ++offset;
                var id = SnowflakeUtils.ToSnowflake((time ?? _now).AddMinutes(-index * (total == 5000 ? 8 : 1)));
                if (id >= before)
                {
                    throw new InvalidOperationException();
                }

                var author = 10UL + (ulong)(index % 3);
                var media = new ChatMedia(id, index % 2 == 0 ? [new(id, "https://example.org/a.jpg", "a.jpg", "image/jpeg", 12)] : [], null, false);
                var item = new ChannelMessage(id, author, $"User{author}", $"{prefix}row-{index}", media);
                items.Add(transform?.Invoke(index, item) ?? item);
            }

            items.Reverse();
            return Task.FromResult<IReadOnlyList<ChannelMessage>>(items);
        }

        return new ChannelHistory(1, channelId, start, end, 160, Page, _ => throw new InvalidOperationException(),
            clock: new(repeat == null ? time ?? _now : _now, TimeZoneInfo.Utc), query: query, repeat: repeat)
        { Reports = reports, RequesterId = requester };
    }
}
