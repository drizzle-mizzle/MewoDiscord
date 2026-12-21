using System.Text;
using System.Text.Json;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.Proxy;

[Trait("Category", "Offline")]
public class ChatStreamTests
{
    [Fact]
    public async Task НачалоГенерацииОбъявляетсяОдинРазДажеПриНесколькихСобытиях()
    {
        using var stream = Events(
            """{"type":"response.output_item.added","item":{"type":"image_generation_call"}}""",
            """{"type":"response.image_generation_call.in_progress"}""",
            """{"type":"response.image_generation_call.generating"}""",
            """{"type":"response.output_item.done","item":{"type":"image_generation_call","result":"AQID"}}""",
            """{"type":"response.completed","response":{"output":[]}}""");
        var starts = 0;
        var body = await ReadStreamAsync(stream, () => starts++, default);
        Assert.Equal(1, starts);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(ParseResponsesResponse(body!).Reply.Images).Content);
    }

    [Fact]
    public async Task ОбычныйОтветНеВключаетРисованиеИНеДублируетТекст()
    {
        using var stream = Events(
            """{"type":"response.output_item.added","item":{"type":"message"}}""",
            """{"type":"response.output_item.done","item":{"type":"message","content":[{"type":"output_text","text":"ответ"}]}}""",
            """{"type":"response.completed","response":{"output":[{"type":"message","content":[{"type":"output_text","text":"ответ"}]}]}}""");
        var body = await ReadStreamAsync(stream, () => throw new InvalidOperationException(), default);
        Assert.Equal("ответ", ParseResponsesResponse(body!).Reply.Text);
    }

    [Fact]
    public async Task НезаконченныйПотокНеПубликуетПромежуточнуюКартинку()
    {
        using var stream = Events("""{"type":"response.output_item.done","item":{"type":"image_generation_call","result":"AQID"}}""");
        Assert.Null(await ReadStreamAsync(stream, () => { }, default));
    }

    [Fact]
    public async Task ОтменаЗакрываетПотокИЗапрещаетПовторнуюОтправкуДажеБезСводки()
    {
        using var job = new ReportJob();
        var tools = new ChatTools(null, null, job: job);
        ChatProgress.Register(921, 42, job);
        using var stream = Events("""{"type":"response.image_generation_call.in_progress"}""",
            """{"type":"response.completed","response":{"output":[]}}""");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadStreamAsync(stream, () =>
        {
            Assert.False(ChatProgress.TryCancel(921, 7));
            Assert.True(ChatProgress.TryCancel(921, 42));
        }, job.Token));

        Assert.False(job.Started);
        Assert.False(tools.CanSend);
        Assert.Empty(tools.Available());
        var result = await PostWithInspectionAsync("/v1/chat/completions", "{}", tools,
            _ => throw new InvalidOperationException());
        Assert.Null(result.Body);
    }

    [Fact]
    public async Task ПриОтказеОтПотокаОстаютсяВсеИнструменты()
    {
        var tools = new ChatTools(null, null) { ImageStarted = () => { } };
        var calls = 0;
        var result = await PostWithInspectionAsync("/v1/responses", """{"stream":true,"input":[]}""", tools, body =>
        {
            using var json = JsonDocument.Parse(body);
            Assert.Equal(calls == 0, json.RootElement.GetProperty("stream").GetBoolean());
            Assert.Contains("get_operation_status", body);
            return Task.FromResult(calls++ == 0 ? new ProxyResponse(null, Unsupported: true) : new ProxyResponse("{}"));
        });
        Assert.Equal(2, calls);
        Assert.Equal("{}", result.Body);
    }

    private static MemoryStream Events(params string[] data) =>
        new(Encoding.UTF8.GetBytes(string.Concat(data.Select(value => $"data: {value}\n\n"))));
}
