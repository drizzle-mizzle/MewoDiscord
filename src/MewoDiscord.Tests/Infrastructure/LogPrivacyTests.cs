using System.Text;
using Serilog;
using Serilog.Core;
using Serilog.Events;

using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;

namespace MewoDiscord.Tests.Infrastructure;

[CollectionDefinition("log-privacy", DisableParallelization = true)]
public class LogPrivacyCollection;

[Collection("log-privacy")]
[Trait("Category", "Offline")]
public class LogPrivacyTests
{
    private const string Marker = "private-marker-1729";

    [Fact]
    public void Gpt_LogOmitsPromptsAttachmentsAndReplies()
    {
        var turn = ChatGptClient.PrepareUserTurn(Marker, [new("note.txt", Encoding.UTF8.GetBytes("attachment-" + Marker))]);
        Assert.Contains("attachment-" + Marker, turn.Text);

        var events = Capture(() =>
        {
            ChatGptClient.LogRequest(turn);
            ChatGptClient.LogRequest(turn, ChatGptClient.RequestMode.Search);
            ChatGptClient.LogRequest(turn, ChatGptClient.RequestMode.Instant);
            ChatGptClient.LogReply(new ChatGptClient.ChatReply(Marker, [new([1], "image/png", Marker)]));
        });

        Assert.Equal(4, events.Count);
        Assert.All(events, entry =>
        {
            Assert.True(entry.Properties.ContainsKey("Length"));
            Assert.True(entry.Properties.ContainsKey("Images"));
            AssertNoMarker(entry);
        });
    }

    [Fact]
    public void Gpt_LogOmitsOAuthUrlAndState()
    {
        var body = System.Text.Json.JsonSerializer.Serialize(new { url = $"https://example.org/{Marker}", state = Marker });
        var events = Capture(() =>
        {
            var start = ChatGptAuthClient.HandleLoginStart(body);
            Assert.Equal(Marker, start?.State);
        });

        AssertNoMarker(Assert.Single(events));
    }

    [Fact]
    public void Media_LogClassifiesFailureWithoutProcessOutput()
    {
        var result = new ProcessRunner.ProcessResult(1, Marker, $"Private video https://example.org/?token={Marker}", false);
        var events = Capture(() =>
        {
            var failure = YtDlpRunner.ReportFailure("анализ", "abcdefghijk", result);
            Assert.Equal(YtDlpRunner.YtDlpFailure.Private, failure);
        });

        var entry = Assert.Single(events);
        Assert.True(entry.Properties.ContainsKey("Failure"));
        AssertNoMarker(entry);
    }

    private static void AssertNoMarker(LogEvent entry)
    {
        Assert.DoesNotContain(Marker, entry.RenderMessage());
        Assert.All(entry.Properties.Values, value => Assert.DoesNotContain(Marker, value.ToString()));
        Assert.Null(entry.Exception);
    }

    private static List<LogEvent> Capture(Action action)
    {
        var original = Log.Logger;
        var sink = new TestSink();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        try
        {
            Log.Logger = logger;
            action();
            return sink.Events;
        }
        finally
        {
            Log.Logger = original;
        }
    }

    private sealed class TestSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
