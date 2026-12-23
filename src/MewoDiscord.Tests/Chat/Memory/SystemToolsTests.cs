using System.Text.Json;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.Memory;

[Trait("Category", "Offline")]
public class SystemToolsTests
{
    private static ChannelHistory History(ChannelReports? reports = null, Func<ulong, Task<ChannelMessage?>>? load = null,
        Func<bool>? local = null) =>
        new(1, 2, 10, 100, 160, (_, _) => throw new InvalidOperationException(), load ?? (_ => throw new InvalidOperationException()),
            clock: new(DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc), query: "почему не получилось?")
        {
            Directory = reports,
            RequesterId = 55,
            CheckLocalAccess = local
        };

    private static ChannelReports Reports(Func<ulong, bool> allowed) =>
        new(() => [new(43, "general"), new(44, "private")], allowed,
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(), "почему не получилось?");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task МодельУточняетВозможностиИВключаетКаналыБезЧтенияСообщений(bool responses)
    {
        var tools = new ChatTools(null, History(Reports(id => id == 43)));
        var turn = new ChatTurn("user", "а ты умеешь?", []);
        var request = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var step = 0;
        var response = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", request, tools, json =>
        {
            using var doc = JsonDocument.Parse(json);
            var active = doc.RootElement.GetProperty("tools").EnumerateArray()
                .Where(e => e.GetProperty("type").GetString() == "function")
                .Select(e => (responses ? e : e.GetProperty("function")).GetProperty("name").GetString()).ToArray();
            Assert.Contains("get_operation_status", active);
            Assert.Contains("get_capabilities", active);
            Assert.Equal(step > 0, active.Contains("list_channels"));
            Assert.DoesNotContain("private", json);
            if (step == 2)
            {
                Assert.Contains("general", json);
                return Task.FromResult(new ProxyResponse("answer"));
            }

            var name = step == 0 ? "get_capabilities" : "list_channels";
            var arguments = step == 0 ? """{"group":"channels"}""" : "{}";
            var id = $"call-{step++}";
            var body = responses
                ? JsonSerializer.Serialize(new { output = new[] { new { type = "function_call", call_id = id, name, arguments } } })
                : JsonSerializer.Serialize(new { choices = new[] { new { message = new { tool_calls = new[] { new { id, type = "function", function = new { name, arguments } } } } } } });
            return Task.FromResult(new ProxyResponse(body));
        });
        Assert.Equal("answer", response.Body);
        Assert.Equal(2, step);
        Assert.DoesNotContain("list_channels", new ChatTools(null, History(Reports(_ => true))).Available());
    }

    [Fact]
    public async Task СправкаПоказываетСхемуТекущиеЛимитыИРазрешённыеКаналы()
    {
        var tools = new ChatTools(null, History(Reports(id => id == 43)));
        var help = await tools.ExecuteAsync("get_help", """{"tool":"read_channel"}""");
        Assert.Contains("parameters", help.Text);
        Assert.Contains("required", help.Text);
        Assert.Contains("select_group", help.Text);
        Assert.DoesNotContain("read_channel", tools.Available());
        Assert.Contains("unknown_tool", (await tools.ExecuteAsync("get_help", """{"tool":"fake"}""")).Text);
        var env = await tools.ExecuteAsync("get_environment", "{}");
        Assert.Contains("1970-01-01", env.Text);
        Assert.Contains("\"requester\":\"55\"", env.Text);
        var limits = await tools.ExecuteAsync("get_limits", "{}");
        Assert.Contains($"\"callsLeft\":{ChatTools.MaxCalls - 4}", limits.Text);
        Assert.Contains("\"historyMessagesLeft\":160", limits.Text);
        Assert.Contains("general", (await tools.ExecuteAsync("get_channel_info", """{"channel":"<#43>"}""")).Text);
        var denied = await tools.ExecuteAsync("get_channel_info", """{"channel":"44"}""");
        Assert.Contains("channel_unavailable", denied.Text);
        Assert.DoesNotContain("private", denied.Text);
        Assert.Equal(denied.Text, (await tools.ExecuteAsync("get_channel_info", """{"channel":"777"}""")).Text);
    }

    [Fact]
    public async Task ПослеСбояСправкаИЧтениеЖурналаНеЗатираютПричину()
    {
        var memory = new SessionMemory();
        var tools = new ChatTools(null, History(Reports(_ => false)), memory: memory);
        await tools.ExecuteAsync("get_capabilities", """{"group":"channels"}""");
        await tools.ExecuteAsync("read_channel", """{"channel":"44"}""");
        var followUp = new ChatTools(null, History(), memory: memory);
        Assert.Contains("read_channel: error/channel_unavailable", followUp.Hint);
        await followUp.ExecuteAsync("get_help", """{"tool":"read_channel"}""");
        var last = await followUp.ExecuteAsync("get_operation_status", "{}");
        Assert.Contains("channel_unavailable", last.Text);
        Assert.DoesNotContain("private", last.Text);
        var recent = await followUp.ExecuteAsync("get_recent_operations", "{}");
        Assert.Contains("read_channel", recent.Text);
        Assert.Single(memory.Operations);
        followUp.RecordResponseFailure(new ChatReply("", []));
        Assert.Contains("model_unavailable", (await followUp.ExecuteAsync("get_operation_status", "{}")).Text);
        Assert.Equal(last.Text, (await followUp.ExecuteAsync("get_operation_status", """{"id":1}""")).Text);
        Assert.Contains("operation_not_found", (await followUp.ExecuteAsync("get_operation_status", """{"id":100}""")).Text);
    }

    [Fact]
    public async Task ПовторноеЧтениеТолькоИзПодтверждённыхИсточниковЭтойСессии()
    {
        var loads = 0;
        var history = History(load: id =>
        {
            loads++;
            return Task.FromResult<ChannelMessage?>(new(id, 7, "Eva", $"version-{loads}",
                new(id, [new(1, "https://cdn.discordapp.com/a.png?secret", "a.png", "image/png", 12)], null, false)));
        });
        var session = new ChatGptSession();
        var tools = new ChatTools(null, history, memory: session.Memory);
        var detail = await tools.ExecuteAsync("read_messages", """{"ids":["31"]}""");
        Assert.Contains("version-1", detail.Text);
        var turn = tools.Remember(new("user", "[source: 66:1] Кот", []), 41, "Кот", new(), false);
        session.Commit(turn, new("Кот на фото", []), 42);
        var item = Assert.Single(session.Memory.Events);
        Assert.Equal([42UL, 41UL, 31UL], item.Sources);
        var lookup = await tools.ExecuteAsync("search_memory", """{"query":"кот"}""");
        Assert.Contains("Кот на фото", lookup.Text);
        Assert.DoesNotContain("version-1", lookup.Text);
        var recall = await tools.ExecuteAsync("recall_event", """{"id":2}""");
        Assert.Contains("\"31\"", recall.Text);
        var denied = await tools.ExecuteAsync("reopen_source", """{"id":2,"message":"66"}""");
        Assert.Contains("source_unavailable", denied.Text);
        Assert.Equal(1, loads);
        var fresh = await tools.ExecuteAsync("reopen_source", """{"id":2,"message":"31"}""");
        Assert.Contains("version-2", fresh.Text);
        Assert.Contains("https://discord.com/channels/1/2/31", fresh.Text);
        Assert.DoesNotContain("secret", fresh.Text);
        Assert.NotNull(await history.FileAsync("31:1"));
        Assert.Null(await history.ReopenAsync(10));
        Assert.Null(await history.ReopenAsync(100));
        Assert.Equal(2, loads);
        Assert.Equal(8, history.Lookups);
    }

    [Fact]
    public async Task ЗакрытиеКаналаБлокируетИсториюПовторныйЗапросКМоделиИПубликацию()
    {
        var allowed = true;
        var history = History(Reports(id => id == 43 && allowed));
        var session = new ChatGptSession();
        var tools = new ChatTools(null, history, memory: session.Memory);
        await tools.ExecuteAsync("get_channel_info", """{"channel":"43"}""");
        var turn = tools.Remember(new("user", "сводка", []), 40, "сводка", new(), true);
        session.Commit(turn, new("закрытый ответ", [new([1], "image/png", null)]), 41);
        var next = new ChatTools(null, history, memory: session.Memory);
        Assert.Contains("закрытый", (await next.ExecuteAsync("search_memory", """{"query":"ответ"}""")).Text);
        var inherited = next.Remember(new("user", "уточни", []), 44, "уточни", new(), false);
        Assert.Equal([43UL], inherited.Trace!.Channels);
        Assert.True(next.CanDeliver);
        allowed = false;
        Assert.False(next.CanDeliver);
        var response = await PostWithInspectionAsync("/v1/responses", """{"input":[]}""", next,
            _ => throw new InvalidOperationException());
        Assert.Null(response.Body);
        var blocked = new ChatTools(null, history, memory: session.Memory);
        Assert.Empty(blocked.VisibleHistory(session.History));
        Assert.False(blocked.CanCarry(session.ImageChannels));
        Assert.DoesNotContain("закрытый", blocked.Hint);
        Assert.DoesNotContain("закрытый", (await blocked.ExecuteAsync("get_session_summary", "{}")).Text);
        Assert.Contains("event_unavailable", (await blocked.ExecuteAsync("recall_event", """{"id":1}""")).Text);
        Assert.Contains("history_unavailable", (await new ChatTools(null, null, memory: session.Memory)
            .ExecuteAsync("recall_event", """{"id":1}""")).Text);
    }

    [Fact]
    public async Task АрхивВидитСтарыеЭпизодыИУчитываетИзмененияПрав()
    {
        var memory = new SessionMemory();
        var now = DateTimeOffset.UtcNow;
        memory.Restore(new(2,
            [new(1, now, "episode", "локальная тема", [22], []), new(2, now, "episode", "тайна", [33], [43])], []));
        for (var i = 1; i <= 8; i++)
        {
            memory.Observe(new(now.AddMinutes(i), "conversation", [], []), "новая тема", "ответ", 40);
        }

        var local = true;
        var tools = new ChatTools(null, History(Reports(_ => false), local: () => local), memory: memory);
        Assert.Contains("локальная тема", tools.Hint);
        Assert.DoesNotContain("тайна", tools.Hint);
        var summary = await tools.ExecuteAsync("get_session_summary", "{}");
        Assert.Contains("локальная тема", summary.Text);
        Assert.DoesNotContain("тайна", summary.Text);
        local = false;
        Assert.False(tools.CanSend);
        Assert.DoesNotContain("локальная тема", tools.Hint);
        Assert.Contains("history_unavailable", (await tools.ExecuteAsync("search_memory", """{"query":"тема"}""")).Text);
    }
}
