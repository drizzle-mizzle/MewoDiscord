using System.Text;
using System.Text.Json;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class ChannelHistoryTests
{
    [Theory]
    [InlineData("<@123>", false, false, true)]
    [InlineData("  <@!123>\n", false, false, true)]
    [InlineData("<@123> <@123>", false, false, true)]
    [InlineData("<@123> что скажешь?", false, false, false)]
    [InlineData("<@123> <@456>", false, false, false)]
    [InlineData("<@123>", true, false, false)]
    [InlineData("<@123>", false, true, false)]
    [InlineData("<@456>", false, false, false)]
    [InlineData(" ", false, false, false)]
    public void АвточтениеТолькоДляОтдельногоУпоминания(string content, bool reply, bool media, bool expected) =>
        Assert.Equal(expected, ChatGptSessionHandler.IsBareMention(content, 123, reply, media));

    [Fact]
    public async Task УпоминаниеЧитаетСтраницуДоПервогоЗапросаИПродолжаетСЕёГраницы()
    {
        var calls = new List<(ulong, int)>();
        var history = new ChannelHistory(1, 2, 1, 100, 25, (before, count) =>
        {
            calls.Add((before, count));
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([.. Enumerable.Range((int)before - count, count)
                .Select(i => Item((ulong)i) with { AuthorId = i == 98 ? 8UL : 7UL, ReplyTo = i == 99 ? 98UL : null })]);
        }, _ => throw new InvalidOperationException())
        { RequesterId = 7 };
        var memory = new SessionMemory();
        var tools = new ChatTools(null, history, memory: memory) { BareMention = true };
        var turn = new ChatTurn("user", "[Alex]\n@Mewo", []);
        var selected = turn with { Text = tools.Hint + "\n" + turn.Text };
        Assert.Contains("[bare mention by user 7]", selected.Text);
        Assert.Contains("0 unread messages", selected.Text);
        var prepared = Assert.Single((await tools.PrepareAsync([selected]))!);
        Assert.Equal([(100UL, 20)], calls);
        Assert.Equal("read_history", Assert.Single(memory.Operations).Tool);
        Assert.Contains("[automatic tool: read_history]", prepared.Text);
        Assert.Contains("[user 7] [replies to 98] [files: 1=image]", prepared.Text);
        Assert.True(prepared.Text.IndexOf("item-80", StringComparison.Ordinal) < prepared.Text.IndexOf("item-99", StringComparison.Ordinal));
        Assert.DoesNotContain("item-79", prepared.Text);
        Assert.DoesNotContain("secret", prepared.Text);
        Assert.Empty(prepared.ImageDataUrls);
        Assert.Equal(5, history.Remaining);
        var prompt = BuildSystemPrompt("Mewo", true);
        Assert.Contains("одним упоминанием", prompt);
        Assert.DoesNotContain("одним упоминанием", BuildSystemPrompt("Mewo"));
        Assert.Contains("item-99", BuildResponsesRequestJson("m", 100, [], prepared, prompt));
        var fallback = Assert.Single(tools.WithResults([selected]));
        Assert.Equal(prepared.Text, fallback.Text);
        Assert.Contains("item-99", BuildChatRequestJson("m", 100, [], fallback, prompt));
        Assert.Contains("item-99", (await tools.ExecuteAsync("read_messages", """{"ids":["99"]}""")).Text);
        var older = await tools.ExecuteAsync("read_history", "{}");
        Assert.Contains("item-79", older.Text);
        Assert.DoesNotContain("item-80", older.Text);
        Assert.Equal([(100UL, 20), (80UL, 5)], calls);
        Assert.DoesNotContain("read_history", tools.Available());
        Assert.Same(turn, tools.IncludeResults(turn));
    }

    [Theory]
    [InlineData(false, "empty")]
    [InlineData(true, "tool_failed")]
    public async Task ПустаяСтраницаИОшибкаЧтенияРазличимыПриУпоминании(bool failure, string code)
    {
        var history = new ChannelHistory(1, 2, 90, 100, 20, (_, _) =>
            failure ? throw new IOException("private") : Task.FromResult<IReadOnlyList<ChannelMessage>>([Item(90), Item(100)]),
            _ => throw new InvalidOperationException());
        var memory = new SessionMemory();
        var tools = new ChatTools(null, history, memory: memory) { BareMention = true };
        var prepared = Assert.Single((await tools.PrepareAsync([new("user", "@Mewo", [])]))!);
        Assert.Contains(failure ? "tool failed" : "0 messages", prepared.Text);
        Assert.DoesNotContain("private", prepared.Text);
        Assert.DoesNotContain("item-", prepared.Text);
        var operation = Assert.Single(memory.Operations);
        Assert.Equal(code, operation.Code);
        Assert.Equal(failure ? "error" : "success", operation.Status);
    }

    [Fact]
    public async Task АвточтениеСоблюдаетОтключениеИсторииИОтзывДоступа()
    {
        var turn = new ChatTurn("user", "@Mewo", []);
        var off = new ChatTools(null, null) { BareMention = true };
        Assert.Same(turn, Assert.Single((await off.PrepareAsync([turn]))!));
        Assert.Contains("channel history unavailable", off.Hint);
        Assert.False(off.Used);
        var allowed = false;
        var reads = 0;
        var history = new ChannelHistory(1, 2, 1, 50, 20, (_, _) =>
        {
            reads++;
            allowed = false;
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([Item(49)]);
        }, _ => throw new InvalidOperationException())
        { CheckLocalAccess = () => allowed };
        Assert.Null(await new ChatTools(null, history) { BareMention = true }.PrepareAsync([turn]));
        Assert.Equal(0, reads);
        allowed = true;
        var ordinary = new ChatTools(null, history);
        Assert.Same(turn, Assert.Single((await ordinary.PrepareAsync([turn]))!));
        Assert.Equal(0, reads);
        var tools = new ChatTools(null, history) { BareMention = true };
        Assert.Null(await tools.PrepareAsync([turn]));
        Assert.False(tools.CanSend);
        Assert.False(tools.CanDeliver);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ПодсказкаО150СообщенияхОбновляетсяБезВыгрузкиТекстов()
    {
        var activity = new ChannelActivityLog();
        for (ulong id = 1; id <= 252; id++)
        {
            activity.Record(new(id, id % 5, id is > 100 and <= 120 ? 1 : 0));
        }

        Assert.Equal(200, activity.Since(0).Length);
        var history = new ChannelHistory(1, 2, 10, 251, 160, (_, _) =>
            Task.FromResult<IReadOnlyList<ChannelMessage>>([.. Enumerable.Range(231, 20).Select(i => Item((ulong)i))]),
            _ => throw new InvalidOperationException(), activity.Since(100));
        Assert.Contains("150 unread messages, 20 files, 5 authors", history.Hint);
        Assert.DoesNotContain("item-", history.Hint);
        Assert.Contains("130 unread messages, 20 files, 5 authors", await history.ReadPageAsync());
    }

    [Fact]
    public void НовыйЗапросИмеетПриоритетНадИнструментамиАИнструментыНадСтаройИсторией()
    {
        var tools = new ChatTools(null, new ChannelHistory(1, 2, 1, 50, 20,
            (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
        var old = new ChatTurn("user", new string('a', ChatInputBudget.TextLimit),
            [.. Enumerable.Range(1, 8).Select(i => $"data:image/png;base64,IA{i}=")]);
        var current = new ChatTurn("user", "он прав?", []);
        var turns = ChatInputBudget.SelectTurns([old], current, null, tools.Reserve);
        Assert.Equal(6, turns[0].ImageDataUrls.Count);
        Assert.Equal(ChatInputBudget.TextLimit - ChatTools.ExtraBytes, turns.Sum(turn => Encoding.UTF8.GetByteCount(turn.Text)));
        var full = ChatInputBudget.SelectTurns([old], old, null, tools.Reserve);
        Assert.Equal(old.Text, Assert.Single(full).Text);
        tools.Start(full);
        Assert.Empty(tools.Available());
    }

    [Fact]
    public async Task СтраницыИдутНазадВнутриСессииБезПовторов()
    {
        var requests = new List<(ulong, int)>();
        var history = new ChannelHistory(1, 2, 100, 150, 45, (before, count) =>
        {
            requests.Add((before, count));
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([.. Enumerable.Range(90, 62).Select(id => Item((ulong)id))]);
        }, _ => throw new InvalidOperationException());
        var first = await history.ReadPageAsync();
        Assert.Contains("20 messages", first);
        Assert.True(first.IndexOf("[message 130]", StringComparison.Ordinal) < first.IndexOf("[message 149]", StringComparison.Ordinal));
        Assert.DoesNotContain("[message 150]", first);
        Assert.DoesNotContain("[message 129]", first);
        var second = await history.ReadPageAsync();
        Assert.Contains("[message 110]", second);
        Assert.DoesNotContain("[message 130]", second);
        Assert.Contains("[message 105]", await history.ReadPageAsync());
        Assert.False(history.More);
        Assert.Contains("exhausted", await history.ReadPageAsync());
        Assert.Equal([(150UL, 20), (130UL, 20), (110UL, 5)], requests);
        Assert.Contains("https://discord.com/channels/1/2/149", await history.ReadMessagesAsync(["149"]));
    }

    [Fact]
    public async Task УдалённыеЧужиеИНедоступныеСообщенияНеЧитаютсяПовторно()
    {
        var lookups = 0;
        var history = new ChannelHistory(1, 2, 50, 100, 20,
            (_, _) => Task.FromResult<IReadOnlyList<ChannelMessage>>([Item(40), Item(50), Item(60), Item(100)]),
            id =>
            {
                lookups++;
                return Task.FromResult<ChannelMessage?>(id == 72 ? Item(73) : null);
            });
        var page = await history.ReadPageAsync();
        Assert.Contains("[message 60]", page);
        Assert.DoesNotContain("[message 50]", page);
        Assert.False(history.More);
        foreach (var id in new[] { "40", "50", "100", "123", "1.2", "https://discord.com/channels/4/2/61", "72", "73", "73" })
        {
            Assert.Contains("unavailable", await history.ReadMessagesAsync([id]));
        }

        Assert.Equal(2, lookups);
        Assert.Null(await history.FileAsync("60:0"));
        Assert.Null(await history.FileAsync("60:2"));
        Assert.Null(await history.FileAsync("60:1:2"));
        Assert.NotNull(await history.FileAsync("60:1"));
    }

    [Fact]
    public async Task КарточкаСодержитНомераФайловОтветИАвтораБезПодписанногоАдреса()
    {
        var item = Item(66) with { ReplyTo = 65, Self = true, Author = "Mewo", Text = new string('я', 500) };
        var history = new ChannelHistory(1, 2, 50, 100, 20,
            (_, _) => Task.FromResult<IReadOnlyList<ChannelMessage>>([item]), _ => throw new InvalidOperationException());
        var page = await history.ReadPageAsync();
        Assert.Contains("[Mewo] [user 7] [self] [replies to 65]", page);
        Assert.Contains("1=image", page);
        Assert.DoesNotContain(item.Text, page);
        var detail = await history.ReadMessagesAsync(["66"]);
        Assert.Contains("1=image a.png", detail);
        Assert.Contains(item.Text, detail);
        Assert.Contains("https://discord.com/channels/1/2/66", detail);
        Assert.DoesNotContain("secret", detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task МодельСамаЧитаетДвеСтраницыИСообщениеЗатемОтвечает(bool responses)
    {
        var pages = 0;
        var history = new ChannelHistory(1, 2, 1, 50, 60, (before, count) =>
        {
            pages++;
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([.. Enumerable.Range((int)before - count, count).Select(i => Item((ulong)i))]);
        }, _ => throw new InvalidOperationException());
        var tools = new ChatTools(null, history);
        var turn = new ChatTurn("user", "он прав?", []);
        var request = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var step = 0;
        var response = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", request, tools, json =>
        {
            Assert.Equal(step, pages + (step == 3 ? 1 : 0));
            Assert.DoesNotContain("secret", json);
            if (step == 0)
            {
                Assert.DoesNotContain("item-49", json);
                Assert.Contains("inspect_images", json);
                Assert.Contains("read_history", json);
            }
            else
            {
                Assert.Contains("item-49", json);
                Assert.Contains("call-0", json);
            }

            if (step >= 2)
            {
                Assert.Contains("item-12", json);
            }

            if (step == 3)
            {
                Assert.Contains("https://discord.com/channels/1/2/12", json);
                return Task.FromResult(new ProxyResponse("answer"));
            }

            var name = step == 2 ? "read_messages" : "read_history";
            var arguments = step == 2 ? """{"ids":["12"]}""" : "{}";
            var id = $"call-{step++}";
            var body = responses
                ? JsonSerializer.Serialize(new { output = new[] { new { type = "function_call", call_id = id, name, arguments } } })
                : JsonSerializer.Serialize(new { choices = new[] { new { message = new { tool_calls = new[] { new { id, type = "function", function = new { name, arguments } } } } } } });
            return Task.FromResult(new ProxyResponse(body));
        });
        Assert.Equal("answer", response.Body);
        Assert.Equal(2, pages);
        Assert.Same(turn, tools.IncludeResults(turn));
        var retry = tools.WithResults([turn]);
        Assert.Contains("item-12", Assert.Single(retry).Text);
    }

    [Fact]
    public async Task ПриСменеAPIСохраняютсяВыбранныеСообщенияИРезервДляИнструментов()
    {
        var tools = new ChatTools(null, new ChannelHistory(1, 2, 1, 50, 20,
            (_, _) => Task.FromResult<IReadOnlyList<ChannelMessage>>([Item(31)]), _ => throw new InvalidOperationException()));
        var old = new ChatTurn("user", new string('x', ChatInputBudget.TextLimit), []);
        var turn = new ChatTurn("user", "он прав?", []);
        var selected = ChatInputBudget.SelectTurns([old], turn, "data:image/jpeg;base64,AQ==", tools.Reserve);
        tools.Start(selected);
        await tools.ExecuteAsync("read_history", "{}");
        var retry = tools.WithResults(selected);
        Assert.Same(selected[0], retry[0]);
        Assert.Equal(selected[1].ImageDataUrls, retry[1].ImageDataUrls);
        Assert.Contains("item-31", retry[1].Text);
        Assert.DoesNotContain("item-31", selected[1].Text);
        var extra = await tools.ExecuteAsync("read_messages", """{"ids":["31"]}""");
        Assert.True(retry.Sum(t => Encoding.UTF8.GetByteCount(t.Text)) + Encoding.UTF8.GetByteCount(extra.Text)
            <= ChatInputBudget.TextLimit);
    }

    [Fact]
    public async Task БезВызоваМоделиИсторияНеЗагружается()
    {
        var calls = 0;
        var history = new ChannelHistory(1, 2, 1, 50, 20, (_, _) =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([]);
        }, _ => throw new InvalidOperationException());
        var tools = new ChatTools(null, history);
        var requests = 0;
        var answer = await PostWithInspectionAsync("/v1/responses", """{"input":[],"tools":[]}""", tools, json =>
        {
            requests++;
            return Task.FromResult(json.Contains("read_history", StringComparison.Ordinal)
                ? new ProxyResponse(null, Unsupported: true) : new ProxyResponse("""{"output":[]}"""));
        });
        Assert.NotNull(answer.Body);
        Assert.Equal(2, requests);
        Assert.Equal(0, calls);
        Assert.False(tools.Used);
    }

    [Fact]
    public async Task ЛимитВызововЗавершаетЦиклПоследнимЗапросомБезКоманд()
    {
        var history = new ChannelHistory(1, 2, 1, 50, 20, (_, _) => throw new InvalidOperationException(),
            key => Task.FromResult<ChannelMessage?>(Item(key)));
        var tools = new ChatTools(null, history);
        var calls = 0;
        var response = await PostWithInspectionAsync("/v1/responses", """{"input":[],"tools":[]}""", tools, json =>
        {
            calls++;
            var answer = json.Contains("parallel_tool_calls", StringComparison.Ordinal)
                ? """{"output":[{"type":"function_call","call_id":"c","name":"read_messages","arguments":"{}"}]}""" : "final";
            return Task.FromResult(new ProxyResponse(answer));
        });
        Assert.Equal("final", response.Body);
        Assert.Equal(ChatTools.MaxCalls + 1, calls);
        Assert.Empty(tools.Available());
    }

    [Fact]
    public async Task ОграничениеПоБайтамУчитываетКириллицуИВсеРезультаты()
    {
        var tools = new ChatTools(null, new ChannelHistory(1, 2, 1, 50, 20, (_, _) => throw new InvalidOperationException(),
            key => Task.FromResult<ChannelMessage?>(Item(key) with { Text = new string('я', 6000) })));
        const string args = """{"ids":["12","13","14","15","16"]}""";
        var first = await tools.ExecuteAsync("read_messages", args);
        var second = await tools.ExecuteAsync("read_messages", args);
        Assert.Contains("context limit", second.Text);
        Assert.Empty(tools.Available());
        Assert.True(Encoding.UTF8.GetByteCount(first.Text + second.Text) <= ChatTools.ExtraBytes);
    }

    private static ChannelMessage Item(ulong id) => new(id, 7, "Alex", $"item-{id}",
        new(id, [new(1, "https://cdn.discordapp.com/a.png?secret", "a.png", "image/png", 12)], null, false));
}
