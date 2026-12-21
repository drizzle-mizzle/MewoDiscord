using System.Net;
using System.Text;
using System.Text.Json;
using Discord;
using Discord.Net.Rest;
using Discord.Rest;
using MewoDiscord.Chat.History;
using Headers = System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, System.Collections.Generic.IEnumerable<string>>>;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class HistoryRateLimitTests
{
    [Fact]
    public async Task ПослеОграниченияDiscordПовторяетсяТаЖеСтраница()
    {
        var now = new DateTimeOffset(2026, 12, 21, 20, 40, 57, TimeSpan.FromHours(3));
        var transport = new HistoryTransport(now);
        using var client = new DiscordRestClient(new DiscordRestConfig { RestClientProvider = _ => transport });
        await client.LoginAsync(TokenType.Bot, "offline", false);
        using var job = new ReportJob();
        job.Start();
        var channel = Assert.IsType<IMessageChannel>(await client.GetChannelAsync(2), exactMatch: false);
        async Task<IReadOnlyList<ChannelMessage>> Page(ulong before, int count)
        {
            var messages = await channel.GetMessagesAsync(before, Direction.Before, count,
                options: ChannelHistory.HistoryOptions(job.Token)).FlattenAsync();
            return [.. messages.Select(m => new ChannelMessage(m.Id, m.Author.Id, "Alex", m.Content, new(m.Id, [], null, false)))];
        }

        var current = SnowflakeUtils.ToSnowflake(now);
        var history = new ChannelHistory(1, 2, current - 1, current, 160, Page, _ => throw new InvalidOperationException(),
            clock: new(now, TimeZoneInfo.Utc), query: "суммаризируй чат в этом канале за сентябрь-декабрь");
        var result = await history.ReportAsync(job, 64000, false, (text, _) => Task.FromResult(
            text.Contains("september") ? "september" : "later"), () => true, true).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(8, transport.Pages.Count);
        Assert.Equal(transport.Pages[6], transport.Pages[7]);
        Assert.Equal(601, result.Count);
        Assert.False(result.Partial);
        Assert.StartsWith("september", result.Text);
        Assert.Equal(["2026-09", "2026-10", "2026-11", "2026-12"], result.Months);
    }

    private sealed class HistoryTransport(DateTimeOffset now) : IRestClient
    {
        internal List<string> Pages { get; } = [];

        public Task<RestResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken,
            bool headerOnly, string reason, Headers requestHeaders)
        {
            static Task<RestResponse> Response(string json, HttpStatusCode code = HttpStatusCode.OK) =>
                Task.FromResult(new RestResponse(code, [], new MemoryStream(Encoding.UTF8.GetBytes(json))));

            if (endpoint.Contains("/messages"))
            {
                Pages.Add(endpoint);
                if (Pages.Count == 7)
                {
                    return Response("""{"message":"slow down","retry_after":0.05,"global":false}""", HttpStatusCode.TooManyRequests);
                }

                var start = (Pages.Count - 1) * 100;
                var items = Enumerable.Range(start, start < 600 ? 100 : 1).Select(i =>
                {
                    var time = i < 600 ? now.AddHours(-2.4 * (i + 1)) : now.AddMonths(-3);
                    return new
                    {
                        id = SnowflakeUtils.ToSnowflake(time).ToString(),
                        channel_id = "2",
                        author = new { id = "4", username = "Alex", discriminator = "0001" },
                        timestamp = time,
                        content = i < 600 ? "later" : "september",
                        type = 0,
                        mentions = Array.Empty<string>(),
                        mention_roles = Array.Empty<string>(),
                        embeds = Array.Empty<string>(),
                        attachments = Array.Empty<string>()
                    };
                });
                return Response(JsonSerializer.Serialize(items));
            }

            return endpoint.Contains("channels/")
                ? Response("""{"id":"2","guild_id":"1","name":"test","type":0,"position":1,"permission_overwrites":[],"nsfw":false}""")
                : Response("""{"id":"3","username":"Mewo","discriminator":"0001","bot":true}""");
        }

        public Task<RestResponse> SendAsync(string method, string endpoint, string json, CancellationToken cancelToken,
            bool headerOnly, string reason, Headers requestHeaders) => throw new NotSupportedException();

        public Task<RestResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> args,
            CancellationToken cancelToken, bool headerOnly, string reason, Headers requestHeaders) => throw new NotSupportedException();

        public void SetHeader(string key, string value) { }
        public void SetCancelToken(CancellationToken token) { }
        public void Dispose() { }
    }
}
