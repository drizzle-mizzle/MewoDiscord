using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.Proxy;

[Trait("Category", "Offline")]
public sealed class ToolContractTests
{
    private static readonly DateTimeOffset _now = DateTimeOffset.Parse("2026-12-23T04:07:00Z");
    private static ulong At(int seconds) => SnowflakeUtils.ToSnowflake(_now.AddSeconds(seconds));

    internal static ProxyResponse Call(bool responses, string name, string arguments) =>
        new(responses ? JsonSerializer.Serialize(new { output = new[] { new { type = "function_call", call_id = "1", name, arguments } } })
            : JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { tool_calls = new[]
            { new { id = "1", type = "function", function = new { name, arguments } } } } } }
            }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ПерваяСтраницаИКонтрактРеальныхВызовов(bool responses)
    {
        var pages = 0;
        var history = new ChannelHistory(1, 2, At(-600), At(0), 40, (_, _) =>
        {
            pages++;
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([new(At(-2), 7, "alex", "question", new(At(-2), [], null, false),
                ChannelId: 2) { RequestText = "question" }]);
        }, _ => throw new InvalidOperationException())
        { Caller = new(At(0), "<@1>", 1, At(-30)), RequesterId = 7 };
        var memory = new SessionMemory();
        var tools = new ChatTools(null, history, memory: memory) { BareMention = true };
        var turn = Assert.Single((await tools.PrepareAsync([new("user", "@Mewo", [])]))!);
        var body = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var calls = 0;
        var result = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", body, tools, json =>
        {
            using var doc = JsonDocument.Parse(json);
            var active = doc.RootElement.GetProperty("tools").EnumerateArray().Where(t => t.GetProperty("type").GetString() == "function")
                .Select(t => responses ? t : t.GetProperty("function")).ToArray();
            Assert.Equal(tools.Available().Order(), active.Select(t => t.GetProperty("name").GetString()).Order());
            Assert.Contains("question", json);
            Assert.Equal(1, pages);
            return Task.FromResult(calls++ == 0 ? Call(responses, "read_messages", $$"""{"ids":["{{At(-2)}}"]}""") : new("ok"));
        });
        Assert.Equal("ok", result.Body);
        Assert.Equal(2, calls);
        Assert.Equal(1, pages);
        Assert.Equal(["read_history", "read_messages"], memory.Operations.Select(o => o.Tool));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task КонвертацияСтавитОднуОперациюЧерезОбаПротокола(bool responses)
    {
        var prepared = 0;
        var executed = 0;
        var tools = new ChatTools(null, null)
        {
            PrepareConversion = source =>
            {
                Assert.Equal("reply", source);
                prepared++;
                return Task.FromResult<Func<Task<bool>>?>(() =>
                {
                    executed++;
                    return Task.FromResult(true);
                });
            }
        };
        var turn = new ChatTurn("user", "Можешь перекодировать в гифку и отправить сюда?", []);
        var body = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var result = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", body, tools, json =>
        {
            Assert.Contains("convert_media", json);
            return Task.FromResult(Call(responses, "convert_media", """{"source":"reply"}"""));
        });

        Assert.Null(result.Body);
        Assert.Equal(1, prepared);
        Assert.Equal(0, executed);
        Assert.Empty(tools.Available());
        Assert.True(await tools.PendingConversion!());
        Assert.Equal(1, executed);
    }

    [Fact]
    public void ИнструментЧитаетСтатусКонкретногоДосье()
    {
        var tool = ChatTools.Registry["get_member_info"];
        Assert.True(tool.Accepts(JsonSerializer.Deserialize<JsonElement>("""{"member":"KAWAIICH","topic":"dossier"}""")));
        Assert.False(tool.Accepts(JsonSerializer.Deserialize<JsonElement>("""{"topic":"dossier"}""")));
        Assert.False(tool.Accepts(JsonSerializer.Deserialize<JsonElement>("""{"member":"all","topic":"directory"}""")));
    }

    [Fact]
    public async Task УКаждогоИнструментаОдинКонтрактДляСправкиИДвухПротоколов()
    {
        var names = ChatTools.Registry.Keys.ToArray();
        Assert.Equal(38, names.Length);
        Assert.Equal(names.Length, names.Distinct().Count());
        var tools = new ChatTools(null, null);
        var expected = tools.Available().ToArray();
        var catalog = await tools.ExecuteAsync("get_capabilities", "{}");
        using var listed = JsonDocument.Parse(catalog.Text);
        Assert.Equal(expected, listed.RootElement.GetProperty("enabled").EnumerateArray().Select(i => i.GetString()));
        Assert.DoesNotContain("search_memory", expected);
        var responses = new JsonObject();
        var chat = new JsonObject();
        AddTools(responses, true, 1, names);
        AddTools(chat, false, 1, names);
        foreach (var (index, name) in names.Index())
        {
            var isolated = new ChatTools(null, null);
            var definition = ChatTools.Registry[name];
            var status = isolated.Status(definition);
            var help = await isolated.ExecuteAsync("get_help", JsonSerializer.Serialize(new { tool = name }));
            using var item = JsonDocument.Parse(help.Text);
            Assert.Equal(status.State, item.RootElement.GetProperty("state").GetString());
            Assert.Equal(status.Reason, item.RootElement.GetProperty("reason").GetString());
            Assert.Equal(expected.Contains(name), item.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal(expected, isolated.Available());
            Assert.False(string.IsNullOrEmpty(status.Reason));
            var a = responses["tools"]![index]!;
            var b = chat["tools"]![index]!["function"]!;
            Assert.Equal(name, a["name"]!.GetValue<string>());
            Assert.Equal(name, b["name"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(a["parameters"], b["parameters"]));
            Assert.True(JsonNode.DeepEquals(a["parameters"], JsonNode.Parse(item.RootElement.GetProperty("parameters").GetRawText())));
            Assert.False(definition.Accepts(JsonSerializer.Deserialize<JsonElement>("""{"approved":true}""")));
        }

        Assert.InRange(Encoding.UTF8.GetByteCount(responses.ToJsonString()), 1000, 24 * 1024);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task РезервныйТранспортОбъясняетОтсутствиеВызововИСохраняетРезультат(bool responses)
    {
        var calls = 0;
        var reads = 0;
        var history = new ChannelHistory(1, 2, 1, 50, 20, (_, _) =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<ChannelMessage>>([new(15, 7, "name", "one-page", new(15, [], null, false))]);
        }, _ => throw new InvalidOperationException());
        var tools = new ChatTools(null, history);
        var turn = new ChatTurn("user", "question", []);
        var body = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var result = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", body, tools, json =>
        {
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(Call(responses, "read_history", "{}"));
            }

            Assert.Contains("one-page", json);
            if (calls == 2)
            {
                return Task.FromResult(new ProxyResponse(null, Unsupported: true));
            }

            Assert.Contains("transport_unsupported", json);
            Assert.DoesNotContain("parallel_tool_calls", json);
            return Task.FromResult(new ProxyResponse("ok"));
        });
        Assert.Equal("ok", result.Body);
        Assert.Equal(3, calls);
        Assert.Equal("transport_unsupported", tools.Status(ChatTools.Registry["get_help"]).Reason);
        Assert.Equal(1, reads);
        var fallback = Assert.Single(tools.WithResults([turn]));
        await PostWithInspectionAsync("/v1/chat/completions", BuildChatRequestJson("m", 100, [], fallback), tools, json =>
        {
            Assert.Contains("one-page", json);
            Assert.Contains("get_help", json);
            Assert.DoesNotContain("transport_unsupported", json);
            return Task.FromResult(new ProxyResponse("final"));
        });
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task НеИсполняетПридуманныйМодельюВызовИОграничиваетПовтор(bool responses)
    {
        var tools = new ChatTools(null, null);
        var turn = new ChatTurn("user", "question", []);
        var body = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var calls = 0;
        await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", body, tools, json =>
        {
            Assert.DoesNotContain("add_member_note", json);
            if (++calls == 3)
            {
                Assert.Contains("No action was taken", json);
                Assert.DoesNotContain("parallel_tool_calls", json);
                return Task.FromResult(new ProxyResponse("ok"));
            }

            return Task.FromResult(Call(responses, "add_member_note", """{"member":"3","text":"котик"}"""));
        });
        Assert.Equal(3, calls);
        Assert.False(tools.Used);
        Assert.False(tools.NoteAttempted);
    }

    [Fact]
    public async Task ВключениеГруппыНеОткрываетИсториюДругихКаналов()
    {
        var reports = new ChannelReports(() => [new(4, "secret")], _ => true, (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), "вчера");
        var history = new ChannelHistory(1, 2, 1, At(0), 20, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), clock: new(_now, TimeZoneInfo.Utc), query: "вчера")
        { Directory = reports };
        var tools = new ChatTools(null, history);
        var before = tools.Available().ToArray();
        await tools.ExecuteAsync("get_help", """{"tool":"read_channel"}""");
        await tools.ExecuteAsync("get_capabilities", "{}");
        Assert.Equal(before, tools.Available());
        var catalog = await tools.ExecuteAsync("get_capabilities", """{"group":"channels"}""");
        Assert.DoesNotContain("secret", catalog.Text);
        Assert.Contains("list_channels", tools.Available());
        Assert.DoesNotContain("read_channel", tools.Available());
        Assert.DoesNotContain("summarize_channels", tools.Available());
        Assert.Contains("unavailable", (await tools.ExecuteAsync("channel_stats", """{"ids":["4"]}""")).Text);
        Assert.Empty(reports.Exposed);
        Assert.False(tools.Job.Started);
    }

    [Fact]
    public async Task ЗакрытыйСписокНеВыдаётСправкуИсториюИСсылки()
    {
        var reports = new ChannelReports(() => [new(4, "secret")], _ => false, (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), "какие каналы войдут в сводку за месяц?");
        var history = new ChannelHistory(1, 2, 1, At(0), 20, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException())
        { Reports = reports };
        var tools = new ChatTools(null, history);
        Assert.Equal(["list_channels"], tools.Available());
        foreach (var tool in ChatTools.Registry.Keys)
        {
            var result = await tools.ExecuteAsync(tool, "{}");
            Assert.DoesNotContain("secret", result.Text);
            Assert.DoesNotContain("get_member_info", result.Text);
        }
    }
}
