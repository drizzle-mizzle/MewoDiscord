using System.Net;
using System.Text;
using Discord;
using Discord.Net.Rest;
using Discord.Rest;
using MewoDiscord.Chat.History;
using Headers = System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, System.Collections.Generic.IEnumerable<string>>>;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class DiscordSearchTests
{
    [Fact]
    public async Task ПоискИЧтениеОкрестностиИспользуютФильтрыDiscord()
    {
        var transport = new Transport();
        using var client = new DiscordRestClient(new DiscordRestConfig { RestClientProvider = _ => transport });
        await client.LoginAsync(TokenType.Bot, "offline", false);
        var guild = await client.GetGuildAsync(1);
        var history = new ChannelHistory(1, 2, 10, 15, 160, (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException())
        {
            RequesterId = 4,
            SearchPage = async filters =>
            {
                var result = await ChannelHistory.SearchDiscordAsync(guild, filters, default);
                var item = Assert.Single(result.Messages);
                Assert.Equal(2UL, item.Channel.Id);
                return new([new(item.Id, item.Author.Id, item.Author.Username, item.Content, new(item.Id, [], null, false))], result.TotalResults);
            }
        };
        var text = await history.SearchMessagesAsync("аниме & сериал", null, null, "self", 0);
        Assert.Contains("аниме & сериал", text);
        var channel = Assert.IsType<IMessageChannel>(await client.GetChannelAsync(2), exactMatch: false);
        var around = await channel.GetMessagesAsync(8, Direction.Around, 11).FlattenAsync();
        Assert.Equal(8UL, Assert.Single(around).Id);
        var search = Assert.Single(transport.Paths, path => path.Contains("/messages/search"));
        Assert.Contains("channel_id=2", search);
        Assert.Contains("author_id=4", search);
        Assert.Contains("max_id=15", search);
        Assert.Contains("limit=10", search);
        Assert.Contains("content=" + Uri.EscapeDataString("аниме & сериал"), search);
        Assert.DoesNotContain(transport.Paths, path => path.Contains("/members/"));
        Assert.Contains(transport.Paths, path => path.Contains("channels/2/messages?") && path.Contains("around=8"));
    }

    [Fact]
    public async Task ПоискОтправляетВсеВыбранныеКаналыОднимЗапросом()
    {
        var transport = new Transport();
        using var client = new DiscordRestClient(new DiscordRestConfig { RestClientProvider = _ => transport });
        await client.LoginAsync(TokenType.Bot, "offline", false);
        var guild = await client.GetGuildAsync(1);
        await ChannelHistory.SearchDiscordAsync(guild, new SearchGuildMessages { Content = "cat", ChannelIds = new ulong[] { 2, 5 } }, default);
        var path = Assert.Single(transport.Paths, path => path.Contains("/messages/search"));
        Assert.Contains("channel_id=2", path);
        Assert.Contains("channel_id=5", path);
    }

    [Fact]
    public async Task ИндексНеГотовНеРавнозначноПустомуОтвету()
    {
        var transport = new Transport { Indexing = true };
        using var client = new DiscordRestClient(new DiscordRestConfig { RestClientProvider = _ => transport });
        await client.LoginAsync(TokenType.Bot, "offline", false);
        var guild = await client.GetGuildAsync(1);
        var result = await ChannelHistory.SearchDiscordAsync(guild, new SearchGuildMessages { Content = "test" }, default);
        Assert.True(result.IndexNotYetAvailable);
        Assert.Equal(60, result.RetryAfter);
    }

    [Fact]
    public async Task ПоискПоАвторуБезТекстаОтправляетНаправление()
    {
        var transport = new Transport();
        using var client = new DiscordRestClient(new DiscordRestConfig { RestClientProvider = _ => transport });
        await client.LoginAsync(TokenType.Bot, "offline", false);
        var guild = await client.GetGuildAsync(1);
        await ChannelHistory.SearchDiscordAsync(guild, MewoDiscord.Chat.Records.GuildMemory.ByAuthor(4, [2]), default);
        var path = Assert.Single(transport.Paths, p => p.Contains("/messages/search"));
        Assert.Contains("sort_order=asc", path);
        Assert.Contains("author_id=4", path);
        Assert.DoesNotContain("content=", path);
    }

    private sealed class Transport : IRestClient
    {
        internal List<string> Paths { get; } = [];
        internal bool Indexing { get; init; }

        public Task<RestResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken,
            bool headerOnly, string reason, Headers requestHeaders)
        {
            Paths.Add(endpoint);
            if (Indexing && endpoint.Contains("messages/search"))
            {
                const string pending = """{"message":"Index not yet available. Try again later","code":110000,"documents_indexed":0,"retry_after":60}""";
                return Task.FromResult(new RestResponse(HttpStatusCode.Accepted, [], new MemoryStream(Encoding.UTF8.GetBytes(pending))));
            }

            const string item = """{"id":"8","channel_id":"2","guild_id":"1","author":{"id":"4","username":"Alex","discriminator":"0001"},"timestamp":"2026-07-12T02:02:02Z","content":"аниме & сериал","type":0,"mentions":[],"mention_roles":[],"embeds":[],"attachments":[]}""";
            var body = endpoint switch
            {
                _ when endpoint.Contains("messages/search") => """{"total_results":1,"messages":[[""" + item + "]]}",
                _ when endpoint.Contains("/messages") => "[" + item + "]",
                _ when endpoint.Contains("channels/") => """{"id":"2","guild_id":"1","name":"test","type":0,"position":1,"permission_overwrites":[],"nsfw":false}""",
                _ when endpoint.Contains("guilds/") => """{"id":"1","name":"test","preferred_locale":"en-US","roles":[],"features":[],"emojis":[],"stickers":[]}""",
                _ => """{"id":"3","username":"Mewo","discriminator":"0001","bot":true}"""
            };

            return Task.FromResult(new RestResponse(HttpStatusCode.OK, [], new MemoryStream(Encoding.UTF8.GetBytes(body))));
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
