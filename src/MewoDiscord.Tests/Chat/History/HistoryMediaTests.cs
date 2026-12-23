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
        Assert.Contains("[tile AA5]", sheet.Text);
        Assert.Contains("[tile AA10]", sheet.Text);
        Assert.Equal(10, handler.Downloads);
        var single = await tools.ExecuteAsync("inspect_images", """{"files":["12:2"]}""");
        Assert.Single(single.ImageDataUrls);
        Assert.Contains("[tile AB1]", single.Text);
        Assert.DoesNotContain("inspect_images", tools.Available());

        var session = new ChatGptSession();
        var turn = tools.IncludeResults(new("user", "что за аниме?", []));
        var answer = tools.ResolveImageLinks(new("Hellsing[[seen:AA5]] и Ergo Proxy[[seen:AA10]]", []));
        session.Commit(turn, answer);
        Assert.Equal("Hellsing и Ergo Proxy", ChatGptSessionHandler.VisibleText(answer.Text));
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
        var history = History(http);
        var result = await history.InspectAsync(["11:1", "11:2", "11:3", "99:1"], new());
        Assert.Single(result.ImageDataUrls);
        Assert.Contains("[tile AA2]", result.Text);
        Assert.Contains("[[file:11:3]]", history.ResolveImageLinks("[[photo:AA2]]"));
        Assert.DoesNotContain(history.Tiles, item => item.Number == 2);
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
            Assert.Contains("identify_music", tools.Available());
            Assert.Equal(1, handler.Downloads);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task СледующийВопросПроМузыкуОткрываетИсходныйРоликПоСсылкеЭтогоХода()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var clip = await SampleAsync("mp4");
        var handler = new Handler(_ => clip);
        using var http = new HttpClient(handler);
        var media = new ChatMedia(13, [new(4, "https://cdn.discordapp.com/test.mp4", "clip.mp4", "video/mp4")], null, false);
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var id = Discord.SnowflakeUtils.ToSnowflake(now);
            var input = new TurnContext(1, 2, "session", 7, id, null, TurnRoute.Direct, new(id, "А что там играло?", 1, 5));
            var history = new ChannelHistory(1, 2, 1, id, 40, (_, _) => throw new InvalidOperationException(),
                _ => throw new InvalidOperationException(), context: input);
            var previous = history.PreviousVideo(new([new(13, 4, "clip.mp4", false)], Requester: 7, At: now.AddMinutes(-1)));
            var videos = new VideoTurn(new(key => Task.FromResult<ChatMedia?>(key == 13 ? media : null)), previous, http,
                new VideoCache(temp.FullName, 1024 * 1024), new MusicRecognizer(_ => throw new InvalidOperationException()));
            var tools = new ChatTools(videos, history);
            _ = tools.Hint;
            var help = await tools.ExecuteAsync("get_help", """{"tool":"identify_music"}""");
            using var json = JsonDocument.Parse(help.Text);
            var key = json.RootElement.GetProperty("next").GetProperty("ref").GetString();
            Assert.NotNull(key);
            var view = await tools.ExecuteAsync("open_video", JsonSerializer.Serialize(new { file = key }));
            Assert.Single(view.ImageDataUrls);
            Assert.Contains("identify_music", tools.Available());
            var result = await tools.ExecuteAsync("identify_music", """{"video":1,"start":0}""");
            Assert.Contains("music match", result.Text);
            Assert.DoesNotContain("identify_music", tools.Available());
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
            Assert.Contains("inspect_video", tools.Available());
            var detail = await tools.ExecuteAsync("inspect_video", """{"video":1,"mode":"frame","time":1}""");
            Assert.Single(detail.ImageDataUrls);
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
        await tools.PrepareAsync([turn]);
        await tools.ExecuteAsync("search_images", "{}");
        var prepared = Assert.Single(tools.WithResults([turn]));
        Assert.Equal(3, pages);
        var loaded = Math.Min(12, images);
        var last = images - loaded + 1;
        Assert.Equal(loaded, handler.Downloads);
        Assert.Equal(sheets, prepared.ImageDataUrls.Count);
        Assert.Contains("messages scanned: 220", prepared.Text);
        Assert.Contains($"images loaded: {loaded}", prepared.Text);
        Assert.Contains(images > loaded ? "partial; scan: image limit" : "complete; scan: complete", prepared.Text);
        var label = sheets == 1 ? "AA10" : "AB2";
        Assert.Contains($"[tile {label}]", prepared.Text);
        Assert.DoesNotContain("discord.com/channels", prepared.Text);
        var match = tools.ResolveImageLinks(new($"[[photo:{label}]]", []));
        Assert.Equal($"файл 2 — https://discord.com/channels/1/2/{last}", ChatGptSessionHandler.VisibleText(match.Text));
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
            var zoom = await tools.ExecuteAsync("inspect_images", """{"files":["AA10"]}""");
            Assert.Single(zoom.ImageDataUrls);
            Assert.Contains("[tile AB1]", zoom.Text);
            Assert.Contains("[[file:1:2]]", history.ResolveImageLinks("[[photo:AB1]]"));
        }
    }

    [Fact]
    public async Task ИщиДальшеПоказываетШестнадцатуюКартинкуБезПовторнойЗагрузкиПервыхДвенадцати()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var png = await SampleAsync("png");
        var downloads = new List<string>();
        using var http = new HttpClient(new Handler(url =>
        {
            downloads.Add(url);
            return png;
        }));
        ulong[] ids = [22, 21];
        var messages = ids.Select(id => new ChatMedia(id,
            [.. Enumerable.Range(1, 8).Select(i => new ChatMediaFile((ulong)i,
                $"https://cdn.discordapp.com/{id}/{i}.png", "a.png", "image/png"))], null, false)).ToArray();
        var bounds = new List<ulong>();
        ChannelHistory Page(string query, ulong? quoted = null) =>
            new(1, 2, 100, quoted == null ? 120UL : 122UL, 160, (_, _) => throw new InvalidOperationException(),
                _ => throw new InvalidOperationException(), client: http, query: query)
            {
                RequesterId = 7,
                QuotedId = quoted,
                ImagePage = (before, _) =>
                {
                    bounds.Add(before);
                    return Task.FromResult<IReadOnlyList<ChatMedia>>([.. messages.Where(m => m.MessageId < before)]);
                }
            };

        var session = new ChatGptSession();
        var first = Page("найди тут картинку с пивом мотор");
        var tools = new ChatTools(null, first);
        var question = new ChatTurn("user", first.Query, []);
        await tools.PrepareAsync([question]);
        var result = await tools.ExecuteAsync("search_images", "{}");
        Assert.Contains("can continue: yes", result.Text);
        Assert.Contains("[tile AB2]", result.Text);
        Assert.Contains("[[file:21:4]]", first.ResolveImageLinks("[[photo:AB2]]"));
        Assert.Equal(12, downloads.Count);
        var turn = tools.Remember(tools.IncludeResults(question), 120, first.Query, new(), false);
        session.Commit(turn, new("Не нашёл, искать дальше?", []), 121);

        var next = Page("ищи дальше", 121);
        next.BindImageFollowUp(session.History, 121);
        var follow = new ChatTools(null, next);
        var history = follow.VisibleHistory(session.History);
        Assert.Empty(history[0].ImageDataUrls);
        Assert.Equal(2, session.History[0].ImageDataUrls.Count);
        var prepared = (await follow.PrepareAsync([.. history, new("user", next.Query, [])]))![^1];
        Assert.Equal(new ulong[] { 120, 22 }, bounds);
        Assert.Single(prepared.ImageDataUrls);
        Assert.Contains("[tile AC1]", prepared.Text);
        Assert.Contains("[tile AC4]", prepared.Text);
        var links = next.ResolveImageLinks("стакан [[photo:AC4]], бутылка [[photo:AA1]], робот [[photo:AC1]]");
        Assert.Equal("стакан файл 8 — https://discord.com/channels/1/2/21, бутылка файл 1 — https://discord.com/channels/1/2/22, " +
            "робот файл 5 — https://discord.com/channels/1/2/21", ChatGptSessionHandler.VisibleText(links));
        Assert.Contains("can continue: no", prepared.Text);
        Assert.Equal(16, downloads.Count);
        Assert.Equal(16, downloads.Distinct().Count());
    }

    [Fact]
    public async Task РазмерСледующегоВложенияПереноситЕгоНаНовуюСтраницу()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var png = await SampleAsync("png");
        var handler = new Handler(_ => png);
        using var http = new HttpClient(handler);
        var history = new ChannelHistory(1, 2, 100, 120, 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), client: http)
        {
            RequesterId = 7,
            ImagePage = (_, _) => Task.FromResult<IReadOnlyList<ChatMedia>>([new(20,
                [new(1, "https://cdn.discordapp.com/1.png", "a.png", "image/png", 12 * 1024 * 1024),
                 new(2, "https://cdn.discordapp.com/2.png", "b.png", "image/png", 12 * 1024 * 1024)], null, false)])
        };
        var result = await history.SearchImagesAsync(new());
        Assert.Contains("download limit", result.Text);
        Assert.Equal(1, handler.Downloads);
        Assert.Equal(21UL, history.SearchProgress!.Before);
        Assert.Equal(1, history.SearchProgress.Skip);
    }

    [Fact]
    public async Task ФильтрАвтораНеСкачиваетЧужиеКартинкиИНеТратитНаНихЛимит()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var png = await SampleAsync("png");
        var downloaded = new List<string>();
        using var http = new HttpClient(new Handler(url =>
        {
            downloaded.Add(url);
            return png;
        }));
        var history = new ChannelHistory(1, 2, 100, 120, 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), client: http, query: "найди в этом канале фото, которое я присылал")
        {
            RequesterId = 7,
            ImagePage = (_, _) => Task.FromResult<IReadOnlyList<ChatMedia>>([.. Enumerable.Range(1, 20).Select(i =>
                new ChatMedia((ulong)i, [new(1, $"https://cdn.discordapp.com/{i}.png", "a.png", "image/png")],
                    null, false) { AuthorId = i == 1 ? 7UL : 8UL })])
        };
        var tools = new ChatTools(null, history);
        await tools.PrepareAsync([new("user", history.Query, [])]);
        Assert.Empty(downloaded);
        var result = await tools.ExecuteAsync("search_images", """{"author":"self"}""");
        Assert.Equal("https://cdn.discordapp.com/1.png", Assert.Single(downloaded));
        Assert.Single(result.ImageDataUrls);
        Assert.Contains("messages scanned: 20; images loaded: 1; skipped: 0", result.Text);
        Assert.Contains("[user 7]", result.Text);
        Assert.True(history.HasVisibleAuthor(7));
        Assert.False(history.HasVisibleAuthor(8));
        Assert.Equal(11, history.ImageSlots);
    }

    [Fact]
    public async Task ПерепроверкаТрёхСтарыхФайловПоМеткамУчитываетПерестановкуВложений()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var png = await SampleAsync("png");
        var urls = new List<string>();
        using var http = new HttpClient(new Handler(url =>
        {
            urls.Add(url);
            return png;
        }));
        var first = new ChannelHistory(1, 2, 100, 120, 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), client: http)
        {
            RequesterId = 7,
            ImagePage = (_, _) => Task.FromResult<IReadOnlyList<ChatMedia>>(
                [new(33, [FileAt(10)], null, false), new(22, [FileAt(20)], null, false), new(11, [FileAt(30)], null, false)])
        };
        var tools = new ChatTools(null, first);
        var session = new ChatGptSession();
        await tools.ExecuteAsync("search_images", "{}");
        var answer = tools.ResolveImageLinks(new("робот [[photo:AA3]], бутылка [[photo:AA1]], стакан [[photo:AA2]]", []));
        var turn = tools.Remember(tools.IncludeResults(new("user", "поиск", [])), 120, "поиск", new(), false);
        session.Commit(turn, answer, 121);
        Assert.Contains("[[tile:AA3]]", session.History[^1].Text);
        Assert.DoesNotContain("[[", ChatGptSessionHandler.VisibleText(answer.Text));
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(session.History[^1].Trace));

        urls.Clear();
        var next = new ChannelHistory(1, 2, 100, 122, 160, (_, _) => throw new InvalidOperationException(),
            id => Task.FromResult<ChannelMessage?>(new(id, 7, "Alex", "старый текст",
                new(id, [FileAt(99), FileAt(id switch { 33 => 10, 22 => 20, _ => 30 })], null, false))), client: http);
        next.BindImageFollowUp(session.History, 121);
        var check = new ChatTools(null, next);
        var refreshed = await check.ExecuteAsync("inspect_images", """{"files":["AA3","33:1","AA2","22:2"]}""");
        Assert.Single(refreshed.ImageDataUrls);
        Assert.Contains("[tile AB1]", refreshed.Text);
        Assert.Equal(["30", "10", "20"], urls.Select(url => new Uri(url).Segments[^1].Split('.')[0]));
        Assert.Equal(7, next.Lookups);
        Assert.DoesNotContain("старый текст", refreshed.Text);
        Assert.Contains("message unavailable", await next.ReadMessagesAsync(["33"]));
        var verified = check.ResolveImageLinks(new("[[photo:AB1]] [[photo:AB2]] [[photo:AB3]]", []));
        Assert.Equal("файл 2 — https://discord.com/channels/1/2/11 файл 2 — https://discord.com/channels/1/2/33 " +
            "файл 2 — https://discord.com/channels/1/2/22", ChatGptSessionHandler.VisibleText(verified.Text));

        static ChatMediaFile FileAt(ulong id) =>
            new(id, $"https://cdn.discordapp.com/{id}.png?secret", "a.png", "image/png");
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
