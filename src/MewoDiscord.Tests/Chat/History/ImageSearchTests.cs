using Discord;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Tests.Chat.History;

[Trait("Category", "Offline")]
public class ImageSearchTests
{
    private const string Query = "найди в этом канале картинку с пивом мотор";
    private static readonly DateTimeOffset _time = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("найди в этом канале картинку с пивом мотор", true)]
    [InlineData("<@!123> поищи тут скрин", true)]
    [InlineData("Покажи фото за октябрь", true)]
    [InlineData("найди в канале <#123> картинку", false)]
    [InlineData("найди в интернете картинку", false)]
    [InlineData("сделай картинку с котом", false)]
    [InlineData("что он сказал в этом канале?", false)]
    [InlineData("не ищи тут картинки", false)]
    public void АвтопоискТолькоДляПрямогоЗапроса(string query, bool expected)
    {
        Assert.Equal(expected, History(query).DirectImageSearch);
    }

    [Fact]
    public async Task НетДоступаИлиОтключенаИсторияНеЧитаемСтраницы()
    {
        Assert.DoesNotContain("search_images", new ChatTools(null, History(Query, limit: 0)).Available());
        var tools = new ChatTools(null, History(Query, allowed: () => false));
        var result = await tools.ExecuteAsync("search_images", "{}");
        Assert.Contains("unavailable", result.Text);
        Assert.False(tools.CanSend);
        Assert.False(tools.CanDeliver);
    }

    [Fact]
    public async Task ОтозванныйДоступПослеЗагрузкиСтраницыБлокируетОтвет()
    {
        var access = true;
        var history = History(Query, (_, _) =>
        {
            access = false;
            return [new(10, [new(1, "https://cdn.discordapp.com/image.png", "a.png", "image/png")], null, false)];
        }, allowed: () => access);
        var tools = new ChatTools(null, history);
        var result = await tools.ExecuteAsync("search_images", "{}");
        Assert.Empty(result.ImageDataUrls);
        Assert.Empty(history.Sources);
        Assert.False(tools.CanSend);
        Assert.False(tools.CanDeliver);
    }

    [Fact]
    public async Task ПустойКаналИОграничениеСканированияРазличаются()
    {
        var requests = 0;
        var memory = new SessionMemory();
        var history = History(Query, (before, count) =>
        {
            requests++;
            return [.. Enumerable.Range(1, count).Select(i => new ChatMedia(before - (ulong)i, [], null, false))];
        });
        var tools = new ChatTools(null, history, memory: memory);
        var result = await tools.ExecuteAsync("search_images", "{}");
        Assert.Equal(10, requests);
        Assert.Contains("partial", result.Text);
        Assert.Contains("message limit", result.Text);
        Assert.Contains("messages scanned: 1000", result.Text);
        Assert.Empty(result.ImageDataUrls);
        Assert.Equal("partial_coverage", Assert.Single(memory.Operations).Code);
        await tools.ExecuteAsync("search_images", "{}");
        Assert.Equal(10, requests);
        var empty = await History(Query, (_, _) => []).SearchImagesAsync(new());
        Assert.Contains("complete", empty.Text);
        Assert.Contains("messages scanned: 0", empty.Text);
    }

    [Fact]
    public async Task ЯвныйПериодОграничиваетВыборкуДажеДоНачалаСессии()
    {
        var from = SnowflakeUtils.ToSnowflake(_time.AddHours(-36));
        var to = SnowflakeUtils.ToSnowflake(_time.AddHours(-12));
        var history = History("найди вчера в этом канале картинку", (before, _) =>
        {
            Assert.Equal(to, before);
            return [new(to, [], null, false), new(from, [], null, false), new(from, [], null, false),
                new(from - 1, [], null, false)];
        });
        var result = await history.SearchImagesAsync(new());
        Assert.Contains("messages scanned: 1", result.Text);
        Assert.Contains("complete", result.Text);
    }

    [Fact]
    public async Task НедоступноеИзображениеНеСчитаетсяПросмотренным()
    {
        var history = History(Query, (_, _) =>
            [new(10, [new(1, "https://example.org/a.png?secret", "a.png", "image/png")], null, false)]);
        var result = await history.SearchImagesAsync(new());
        Assert.Contains("images loaded: 0; skipped: 1", result.Text);
        Assert.Contains("partial", result.Text);
        Assert.DoesNotContain("secret", result.Text);
        Assert.Empty(history.Sources);
    }

    private static ChannelHistory History(string query, Func<ulong, int, IReadOnlyList<ChatMedia>>? page = null,
        int limit = 160, Func<bool>? allowed = null) =>
        new(1, 2, SnowflakeUtils.ToSnowflake(_time.AddMinutes(-1)), SnowflakeUtils.ToSnowflake(_time), limit,
            (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            clock: new(_time, TimeZoneInfo.Utc), query: query)
        {
            ImagePage = (before, count) => Task.FromResult(page?.Invoke(before, count) ?? throw new InvalidOperationException()),
            CheckLocalAccess = allowed
        };
}
