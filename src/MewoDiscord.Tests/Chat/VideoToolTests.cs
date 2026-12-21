using System.Text.Json;
using System.Text.Json.Nodes;
using MewoDiscord.Chat;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Media.Analysis;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat;

[Trait("Category", "Offline")]
public class VideoToolTests
{
    private static readonly VideoContext _state = new([new(1, 2, "one.mp4", true, 50)]);

    [Theory]
    [InlineData("""{"video":1,"mode":"interval","start":22,"end":33}""", 22, 33)]
    [InlineData("""{"video":1,"mode":"frame","time":27.4,"region":"tl"}""", 27.4, 27.4)]
    public void ПросмотрРазрешёнВПределахВидео(string json, double from, double to)
    {
        Assert.True(VideoTurn.TryParse(json, _state, out var index, out var window));
        Assert.Equal(0, index);
        Assert.Equal(from, window?.Start);
        Assert.Equal(to, window?.End);
    }

    [Theory]
    [InlineData("""{"video":2,"mode":"frame","time":1}""")]
    [InlineData("""{"video":1,"mode":"frame","time":1,"region":"file"}""")]
    [InlineData("""{"video":1,"mode":"frame","time":50}""")]
    [InlineData("""{"video":1,"mode":"frame","time":"bad"}""")]
    [InlineData("""{"video":1,"mode":"interval","start":2,"end":1}""")]
    [InlineData("""{"video":1,"mode":"interval","start":-2,"end":5}""")]
    [InlineData("""{"video":1,"mode":"interval","start":0,"end":1e309}""")]
    [InlineData("null")]
    [InlineData("{")]
    public void НекорректныйЗапросНеЗапускаетFFmpeg(string json) =>
        Assert.False(VideoTurn.TryParse(json, _state, out _, out _));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ВызовИнструментаСопоставляетсяПоIDИНеПовторяется(bool responses)
    {
        var input = new ChatTurn("user", "Что там?", []);
        var json = responses ? BuildResponsesRequestJson("m", 100, [], input) : BuildChatRequestJson("m", 100, [], input);
        var request = JsonNode.Parse(json)!.AsObject();
        AddTools(request, responses, 1, ["inspect_video"]);
        Assert.Contains("inspect_video", request.ToJsonString());
        var reply = responses
            ? """{"output":[{"type":"function_call","call_id":"c1","name":"inspect_video","arguments":"{}"}]}"""
            : """{"choices":[{"message":{"tool_calls":[{"id":"c1","type":"function","function":{"name":"inspect_video","arguments":"{}"}}]}}]}""";
        var call = ReadCall(reply, responses);
        Assert.NotNull(call);
        Assert.Equal("{}", call.Value.Arguments);
        var next = JsonNode.Parse(json)!.AsObject();
        ContinueInspection(next, responses, call.Value.Item, new("user", "frame", ["data:image/jpeg;base64,AQ=="]));
        using var parsed = JsonDocument.Parse(next.ToJsonString());
        var root = parsed.RootElement;
        var messages = root.GetProperty(responses ? "input" : "messages");
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Equal("c1", messages[2].GetProperty(responses ? "call_id" : "tool_call_id").GetString());
        Assert.Contains("data:image/jpeg", messages[3].GetRawText());
        Assert.False(root.TryGetProperty("tools", out var tools) && tools.GetRawText().Contains("inspect_video"));
        Assert.Null(ReadCall(reply.Replace("inspect_video", "unknown"), responses));
    }

    [Fact]
    public void ПродолжениеResponsesСохраняетПорядокСлужебныхБлоков()
    {
        const string output = """
            {"output":[
                {"type":"reasoning","encrypted_content":"opaque","summary":[]},
                {"type":"function_call","id":"fc_test","call_id":"c1","name":"inspect_video","arguments":"{}"}
            ]}
            """;
        var turn = new ChatTurn("user", "question", []);
        var request = BuildResponsesRequestJson("m", 100, [], turn);
        var call = ReadCall(output, true);
        Assert.NotNull(call);
        var extra = new ChatTurn("user", "result", []);
        var node = JsonNode.Parse(request)!.AsObject();
        ContinueInspection(node, true, call.Value.Item, extra);
        using var next = JsonDocument.Parse(node.ToJsonString());
        var input = next.RootElement.GetProperty("input");
        Assert.Equal("opaque", input[1].GetProperty("encrypted_content").GetString());
        Assert.Equal("fc_test", input[2].GetProperty("id").GetString());
        Assert.Equal("c1", input[3].GetProperty("call_id").GetString());
        Assert.DoesNotContain("opaque", WithInspection(turn, extra).Text);
    }

    [Fact]
    public void АнимацияРаспознаётсяПоЗаголовкуДоДанныхИзображения()
    {
        Assert.True(VideoTurn.IsAnimation("RIFF0000WEBPVP8X0000\u0002"u8));
        Assert.False(VideoTurn.IsAnimation("RIFF0000WEBPVP8X0000\u0000"u8));
        Assert.True(VideoTurn.IsAnimation("\0PNG0000\0\0\0\0acTL0000"u8));
        Assert.False(VideoTurn.IsAnimation("\0PNG0000\0\0\0\0IDAT0000\0\0\0\0acTL0000"u8));
        Assert.False(VideoTurn.IsAnimation("\0PNG0000xxxxacTL0000"u8));
    }

    [Fact]
    public void НедоставленныйОтветНеМеняетАктивныйРолик()
    {
        var session = new ChatGptSession();
        var turn = new ChatTurn("user", "ролик", [], VideoUpdate: _state);
        session.Commit(turn, new("", []));
        Assert.Null(session.Videos);
        session.Commit(turn, new("готово", []));
        Assert.Equal(_state, session.Videos);
        Assert.All(session.History, item => Assert.Null(item.VideoUpdate));
        session.Reset();
        Assert.Null(session.Videos);
    }
}
