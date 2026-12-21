using System.Net;
using System.Text.Json;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media.Analysis;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.History;

[Collection("media-workspace")]
[Trait("Category", "Offline")]
public class HistoryMediaTests
{
    [Fact]
    public async Task ДесятьКартинокИзЧетырёхСообщенийУходятОднимКоллажем()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var png = await SampleAsync("png");
        var handler = new Handler(_ => png);
        using var http = new HttpClient(handler);
        var tools = new ChatTools(null, History(http));
        var page = await tools.ExecuteAsync("read_history", "{}");
        Assert.Contains("3=image", page.Text);
        Assert.Equal(0, handler.Downloads);
        var files = new[] { "11:1", "11:2", "11:3", "12:1", "12:2", "13:1", "13:2", "14:1", "14:2", "14:3" };
        var sheet = await tools.ExecuteAsync("inspect_images", JsonSerializer.Serialize(new { files }));
        Assert.StartsWith("data:image/jpeg;base64,", Assert.Single(sheet.ImageDataUrls));
        Assert.Contains("4 columns", sheet.Text);
        Assert.Contains("[tile 5: 12:2]", sheet.Text);
        Assert.Contains("[tile 10: 14:3]", sheet.Text);
        Assert.Equal(10, handler.Downloads);
        var single = await tools.ExecuteAsync("inspect_images", """{"files":["12:2"]}""");
        Assert.Single(single.ImageDataUrls);
        Assert.Contains("[tile 1: 12:2]", single.Text);
        Assert.DoesNotContain("inspect_images", tools.Available());

        var session = new ChatGptSession();
        var turn = tools.IncludeResults(new("user", "что за аниме?", []));
        const string answer = "Hellsing[[file:12:2]] и Ergo Proxy[[file:14:3]]";
        session.Commit(turn, new(answer, []));
        Assert.Equal("Hellsing и Ergo Proxy", ChatGptSessionHandler.VisibleText(answer));
        Assert.DoesNotContain("secret", turn.Text);
        Assert.DoesNotContain("channel history", turn.Text);
        for (var i = 0; i < MaxImageTurns; i++)
        {
            session.Append(new("user", "другой вопрос", []));
        }

        Assert.Empty(session.History[0].ImageDataUrls);
        Assert.Contains("Hellsing[[file:12:2]]", session.History[1].Text);
        var followUp = new ChatTools(null, History(http));
        var link = await followUp.ExecuteAsync("read_messages", """{"ids":["12"]}""");
        Assert.Contains("https://discord.com/channels/1/2/12", link.Text);
        Assert.Equal(11, handler.Downloads);
    }

    [Fact]
    public async Task ПропущенныеФайлыНеСдвигаютНомерВСообщении()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var jpg = await SampleAsync("jpg");
        using var http = new HttpClient(new Handler(url => url.Contains("2.png", StringComparison.Ordinal) ? [1, 2, 3] : jpg));
        var result = await History(http).InspectAsync(["11:1", "11:2", "11:3", "99:1"], new());
        Assert.Single(result.ImageDataUrls);
        Assert.Contains("[tile 2: 11:3]", result.Text);
        Assert.DoesNotContain("11:2", result.Text);
    }

    [Fact]
    public async Task БюджетИзображенийПроверяетсяДоЗагрузки()
    {
        var handler = new Handler(_ => []);
        using var http = new HttpClient(handler);
        var tools = new ChatTools(null, History(http));
        tools.Start([new("user", "вопрос", [.. Enumerable.Repeat("data:image/png;base64,IA==", MaxImagesPerRequest)])]);
        Assert.DoesNotContain("inspect_images", tools.Available());
        Assert.Empty((await tools.ExecuteAsync("inspect_images", """{"files":["12:1"]}""")).ImageDataUrls);
        Assert.Equal(0, handler.Downloads);
    }

    [Fact]
    public async Task СтароеВидеоОткрываетсяПоНомеруФайлаСПоследующимУточнением()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var clip = await SampleAsync("mp4");
        var handler = new Handler(_ => clip);
        using var http = new HttpClient(handler);
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var videos = new VideoTurn(new(_ => throw new InvalidOperationException()), null, http, new VideoCache(temp.FullName, 1024 * 1024));
            var tools = new ChatTools(videos, History(http));
            var first = await tools.ExecuteAsync("open_video", """{"file":"13:4"}""");
            Assert.Contains("storyboard", first.Text);
            Assert.Single(first.ImageDataUrls);
            Assert.Equal(13UL, videos.Current!.Sources[0].MessageId);
            Assert.Contains("inspect_video", tools.Available());
            var detail = await tools.ExecuteAsync("inspect_video", """{"video":1,"mode":"frame","time":1}""");
            Assert.Contains("frame at", detail.Text);
            Assert.Single(detail.ImageDataUrls);
            Assert.DoesNotContain("inspect_video", tools.Available());
            Assert.Equal(1, handler.Downloads);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task УточнениеМузыкиНеПовторяетОтправкуИНеСтираетПредыдущиеКадры()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var clip = await SampleAsync("mp4");
        var handler = new Handler(_ => clip);
        using var http = new HttpClient(handler);
        var source = new VideoSource(13, 4, "clip.mp4", true, 4, AudioRange: new(0, 4), Audio: new("silent", []));
        var media = new ChatMedia(13, [new(4, "https://cdn.discordapp.com/test.mp4", "clip.mp4", "video/mp4")], null, false);
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var videos = new VideoTurn(new(_ => Task.FromResult<ChatMedia?>(media)), new([source]), http,
                new VideoCache(temp.FullName, 0), new MusicRecognizer(_ => throw new InvalidOperationException()));
            var tools = new ChatTools(videos, null);
            Assert.Contains("identify_music", tools.Available());
            await tools.ExecuteAsync("identify_music", """{"video":1,"start":2}""");
            Assert.Equal(0, handler.Downloads);
            var result = await tools.ExecuteAsync("identify_music", """{"video":1,"start":0}""");
            Assert.Contains("music match unavailable", result.Text);
            Assert.Empty(result.ImageDataUrls);
            Assert.Equal(1, handler.Downloads);
            Assert.Equal(source, videos.Current!.Sources[0]);
            Assert.DoesNotContain("identify_music", tools.Available());
            Assert.DoesNotContain("inspect_video", tools.Available());
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData(10, 1)]
    [InlineData(12, 2)]
    [InlineData(13, 2)]
    public async Task ПоискКартинокЗаПределамиНовойСессииСразуДобавляетКоллажиИСсылки(int images, int sheets)
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        const string query = "<@123> найди в этом канале картинку с пивом мотор";
        var png = await SampleAsync("png");
        var handler = new Handler(_ => png);
        using var http = new HttpClient(handler);
        var pages = 0;
        var history = new ChannelHistory(1, 2, 220, 221, 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), client: http, query: query)
        {
            ImagePage = (before, count) =>
            {
                pages++;
                Assert.Equal(100, count);
                var items = Enumerable.Range(1, 220).Select(i => (ulong)i).Where(i => i < before)
                    .OrderDescending().Take(count).Select(i => new ChatMedia(i, i <= (ulong)images
                        ? [new(1, "https://cdn.discordapp.com/a.mp4", "a.mp4", "video/mp4"),
                           new(2, $"https://cdn.discordapp.com/{i}.png?secret", "a.png", "image/png", 100)]
                        : [], null, false));
                return Task.FromResult<IReadOnlyList<ChatMedia>>([.. items]);
            }
        };
        var tools = new ChatTools(null, history);
        var turn = new ChatTurn("user", query, []);
        var prepared = Assert.Single((await tools.PrepareAsync([turn]))!);
        Assert.Equal(3, pages);
        var loaded = Math.Min(12, images);
        var last = images - loaded + 1;
        Assert.Equal(loaded, handler.Downloads);
        Assert.Equal(sheets, prepared.ImageDataUrls.Count);
        Assert.Contains("messages scanned: 220", prepared.Text);
        Assert.Contains($"images loaded: {loaded}", prepared.Text);
        Assert.Contains(images > loaded ? "partial; scan: image limit" : "complete; scan: complete", prepared.Text);
        Assert.Contains($"[tile {(sheets == 1 ? 10 : 2)}: {last}:2]", prepared.Text);
        Assert.Contains($"[link: https://discord.com/channels/1/2/{last}]", prepared.Text);
        Assert.DoesNotContain("secret", prepared.Text);
        Assert.DoesNotContain("search_images", tools.Available());
        Assert.Equal(160, history.Remaining);
        Assert.Equal(10, history.Lookups);
        Assert.Equal(12 - loaded, history.ImageSlots);
        Assert.Equal(2 - sheets, history.Sheets);
        Assert.Equal(loaded, history.Sources.Count);
        Assert.Contains("message unavailable", await history.ReadMessagesAsync(["1"]));
        Assert.Equal(prepared.Text, Assert.Single(tools.WithResults([turn])).Text);
        if (sheets == 1)
        {
            var zoom = await tools.ExecuteAsync("inspect_images", """{"files":["1:2"]}""");
            Assert.Single(zoom.ImageDataUrls);
            Assert.Contains("[tile 1: 1:2]", zoom.Text);
        }
    }

    private static ChannelHistory History(HttpClient client)
    {
        var messages = Enumerable.Range(11, 4).Select(n => (ulong)n).Select(id =>
        {
            var files = Enumerable.Range(1, 3).Select(i =>
                new ChatMediaFile((ulong)i, $"https://cdn.discordapp.com/{id}/{i}.png?secret", $"{i}.png", "image/png")).ToList();
            files.Add(new(4, "https://cdn.discordapp.com/test.mp4", "test.mp4", "video/mp4"));
            return new ChannelMessage(id, 8, "Alex", "вот", new(id, files, null, false));
        }).ToArray();
        return new ChannelHistory(1, 2, 10, 15, 20, (_, _) => Task.FromResult<IReadOnlyList<ChannelMessage>>(messages),
            id => Task.FromResult(messages.FirstOrDefault(item => item.Id == id)), client: client);
    }

    private static async Task<byte[]> SampleAsync(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.{extension}");
        try
        {
            var result = await ProcessRunner.RunAsync("ffmpeg",
                ["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=160x90:r=5:d=4", "-frames:v", extension == "mp4" ? "20" : "1", path],
                TimeSpan.FromSeconds(10));
            Assert.True(result.Ok, result.StandardError);
            return await File.ReadAllBytesAsync(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class Handler(Func<string, byte[]> source) : HttpMessageHandler
    {
        internal int Downloads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Downloads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(source(request.RequestUri!.AbsoluteUri))
            });
        }
    }
}
