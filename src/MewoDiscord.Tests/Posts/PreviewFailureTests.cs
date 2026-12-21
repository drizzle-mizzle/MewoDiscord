using System.Net;
using MewoDiscord.DiscordUi;
using MewoDiscord.Posts;
using MewoDiscord.Posts.X;

namespace MewoDiscord.Tests.Posts;

[Trait("Category", "Offline")]
public class PreviewFailureTests
{
    private const string Url = "https://x.com/artist/status/123";
    private const string Photo = """
        {"tweet":{"possibly_sensitive":true,"media":{"all":[{"url":"https://pbs.twimg.com/test.jpg","type":"photo"}]}}}
        """;

    [Fact]
    public async Task ОтказОбоихИсточниковОбъясняетсяТолькоВЖурнале()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.Forbidden), _ => new(HttpStatusCode.NotFound)));
        var result = await PreviewAsync(http);

        Assert.Equal(0, result.Sent);
        Assert.Contains(Url, result.Notice);
        Assert.DoesNotContain("HTTP", result.Notice);
        Assert.DoesNotContain("18+", result.Notice);
        Assert.Contains("Syndication — HTTP 403", result.Diagnostic);
        Assert.Contains("FxTwitter — HTTP 404", result.Diagnostic);
        Assert.DoesNotContain(Url, result.Diagnostic);
        Assert.False(PostMediaHandler.ShouldSuppressEmbeds(Url, 1, result.Sent));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.OK)]
    public async Task УспехЗапасногоИсточникаНеВызываетПредупреждения(HttpStatusCode status)
    {
        using var http = new HttpClient(new Handler(_ => new(status) { Content = new StringContent("{}") },
            _ => new(HttpStatusCode.OK) { Content = new StringContent(Photo) }));
        var result = await PreviewAsync(http);

        Assert.Equal(1, result.Sent);
        Assert.Empty(result.Notice);
        Assert.Empty(result.Diagnostic);
        Assert.True(PostMediaHandler.ShouldSuppressEmbeds(Url, 1, result.Sent));
    }

    [Fact]
    public async Task ТекстБезВложенийНеСчитаетсяОшибкой()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            calls++;
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"id_str":"123","text":"обычный текст"}""") };
        }, _ =>
        {
            calls++;
            return new(HttpStatusCode.NotFound);
        }));
        var result = await PreviewAsync(http);

        Assert.Equal(1, calls);
        Assert.Equal(0, result.Sent);
        Assert.Empty(result.Notice);
        Assert.Empty(result.Diagnostic);
    }

    [Fact]
    public async Task ТаймаутИПовреждённыйОтветНеРаскрываютДанные()
    {
        using var http = new HttpClient(new Handler(_ => throw new TaskCanceledException("private"),
            _ => new(HttpStatusCode.OK) { Content = new StringContent("private") }));
        var result = await PreviewAsync(http);
        Assert.Contains("время ожидания", result.Diagnostic);
        Assert.Contains("нет данных", result.Diagnostic);
        Assert.DoesNotContain("private", result.Diagnostic + result.Notice);
    }

    [Fact]
    public async Task ОшибкиНесколькихСсылокСобираютсяВОдноПредупреждение()
    {
        var post = new SocialPost(null, null, null, [new("file", false, null)], null);
        var requests = Enumerable.Range(1, 3).Select(i =>
            new PostMediaHandler.PostRequest($"https://t.me/artist/{i}", _ =>
                Task.FromResult(new PostMediaHandler.FetchResult(post)))).ToList();
        var style = XMediaHandler.Style with { Slug = "telegram", PreviewFailed = BotMessages.TelegramPreviewFailed };
        var result = await PostMediaHandler.ProcessAsync(requests, style, 100, (request, _) =>
            request == requests[0] ? throw new IOException("private") : Task.FromResult(request == requests[1]));

        Assert.Equal(1, result.Sent);
        Assert.Contains(requests[0].Url, result.Notice);
        Assert.DoesNotContain(requests[1].Url, result.Notice);
        Assert.Contains(requests[2].Url, result.Notice);
        Assert.Contains("№1 — IOException", result.Diagnostic);
        Assert.Contains("№3 — не удалось скачать вложения", result.Diagnostic);
        Assert.DoesNotContain("private", result.Diagnostic + result.Notice);
        Assert.DoesNotContain("https", result.Diagnostic);
    }

    private static Task<PostMediaHandler.BatchResult> PreviewAsync(HttpClient client) =>
        PostMediaHandler.ProcessAsync([new(Url, limit => XPostClient.FetchPreviewAsync("123", limit, client))],
            XMediaHandler.Style, 100, (_, _) => Task.FromResult(true));

    private sealed class Handler(
        Func<HttpRequestMessage, HttpResponseMessage> primary,
        Func<HttpRequestMessage, HttpResponseMessage> secondary) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.Host == "cdn.syndication.twimg.com" ? primary(request) : secondary(request));
    }
}
