using System.Net;
using Discord;
using MewoDiscord.Actions;
using MewoDiscord.Chat;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;
using MewoDiscord.Media.Analysis;
using MewoDiscord.Posts;
using MediaDownload = MewoDiscord.Media.Analysis.MediaDownload;

namespace MewoDiscord.Tests.Chat;

[Collection("media-workspace")]
[Trait("Category", "Offline")]
public class ChatMediaTests
{
    private const string Post = "https://x.com/artist/status/123";
    private const string Clip = "https://cdn.discordapp.com/attachments/42/77/movie.mp4";
    private const string Original = "https://video.twimg.com/ext/movie.mp4";
    private static readonly PostMediaHandler.PostStyle _style = new(
        default, "x", () => "X", () => null, (size, url) => $"{size} {url}");

    [Fact]
    public async Task ГалереяБезAttachmentsДаётВидеоБезПовторногоЗапроса()
    {
        var media = Gallery(Clip + "?signature=old");
        var resolver = new ChatMediaResolver(_ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        var video = Assert.Single(await resolver.CollectAsync(media, true, true));
        Assert.True(video.Video);
        Assert.Equal(77UL, video.Id);
        Assert.Equal("movie.mp4", video.Name);
        Assert.Equal(PostLink.Parse(Post), media.Post);
        Assert.False(media.NeedsRefresh);
    }

    [Fact]
    public async Task КонвертацияЧитаетКарточкуГалереиБезОбычногоВложения()
    {
        var source = Gallery(Clip);
        Assert.True(ConversionSource.HasSource(source));
        var resolver = new ChatMediaResolver(_ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        Assert.Equal(Clip, Assert.Single(await ConversionSource.FilesAsync(source, resolver)).Url);
    }

    [Fact]
    public async Task КонвертацияВыбираетВсеДесятьРоликовКарточкиПоПорядку()
    {
        var urls = Enumerable.Range(77, 10).Select(id =>
            $"https://cdn.discordapp.com/attachments/42/{id}/clip.mp4").ToArray();
        var source = Gallery(urls);
        var resolver = new ChatMediaResolver(_ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        var files = await ConversionSource.FilesAsync(source, resolver);
        var (Plan, Error, Files) = MediaPlanParser.ParseAnswer("""{"format":"gif","files":"all"}""");

        Assert.Equal("gif", Plan?.Format);
        Assert.Equal(urls, ConvertMedia.SelectFiles(files, Files, files[0], new HashSet<ulong>()).Select(file => file.Url));
    }

    [Fact]
    public async Task ПродолжениеГалереиПропускаетОтправленныеФайлыПослеОбновленияПодписи()
    {
        const string second = "https://cdn.discordapp.com/attachments/42/78/second.mp4";
        const string third = "https://cdn.discordapp.com/attachments/42/79/third.mp4";
        var source = Gallery(Clip + "?new", second + "?new", third + "?new");
        var resolver = new ChatMediaResolver(_ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        var files = await ConversionSource.FilesAsync(source, resolver);
        var previous = new FfmpegRunner.MediaPlan("gif", Width: 480);
        var (Plan, Error, Files) = MediaPlanParser.ParseAnswer("""{"files":"remaining"}""", previous);

        Assert.Equal(previous, Plan);
        Assert.Equal(second + "?new", Assert.Single(
            ConvertMedia.SelectFiles(files, Files, files[2], new HashSet<ulong> { 77, 79 })).Url);
        Assert.Equal(third + "?new", Assert.Single(
            ConvertMedia.SelectFiles(files, MediaPlanParser.Selection.Single, files[2], new HashSet<ulong>())).Url);
    }

    [Fact]
    public async Task КонвертацияМожетПовторитьЗагрузкуСОбновлённойПодписью()
    {
        var source = Gallery(Clip + "?old");
        var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(Gallery(Clip + "?new")),
            _ => Task.FromResult<IReadOnlyList<SocialMedia>>([new(Original, true, null)]));
        var urls = new List<string>();
        var selected = Assert.Single(await ConversionSource.FilesAsync(source, resolver));
        await foreach (var file in resolver.CandidatesAsync(source.MessageId, selected, quoted: true))
        {
            urls.Add(file.Url);
        }

        Assert.Equal([Clip + "?old", Clip + "?new", Original], urls);
    }

    [Theory]
    [InlineData(Post, Original, "X")]
    [InlineData("https://t.me/artist/123", "https://cdn4.telesco.pe/file/clip.mp4", "Telegram")]
    public async Task КонвертацияИзСсылкиБерётВидеоИзПубликации(string link, string video, string service)
    {
        var source = ConversionSource.WithLinks(ChatMedia.Read(1, [], [], []), $"Сконвертируй в GIF <{link}>");
        Assert.True(ConversionSource.HasSource(source));
        var lookups = 0;
        var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(source), post =>
        {
            Assert.Equal(service, post.Source);
            lookups++;
            return Task.FromResult<IReadOnlyList<SocialMedia>>([new(video, true, null)]);
        });
        Assert.Equal(video, Assert.Single(await ConversionSource.FilesAsync(source, resolver)).Url);
        Assert.Equal(1, lookups);
    }

    [Fact]
    public async Task КонвертацияНеПодменяетВидеофайлМиниатюрой()
    {
        var media = ChatMedia.Read(1, [], [new EmbedBuilder().WithUrl(Post)
            .WithThumbnailUrl("https://pbs.twimg.com/thumb.jpg").Build()], []);
        var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(media), _ => Task.FromResult<IReadOnlyList<SocialMedia>>([]));
        Assert.Empty(await ConversionSource.FilesAsync(media, resolver));
    }

    [Theory]
    [InlineData("https://video.twimg.com/ext/movie.mp4", true)]
    [InlineData("https://cdn.discordapp.com/attachments/42/77/audio.m4a", true)]
    [InlineData("https://example.com/movie.mp4", false)]
    [InlineData("https://video.twimg.com:9000/movie.mp4", false)]
    [InlineData("https://video.twimg.com@host.invalid/movie.mp4", false)]
    public void КонвертацияПринимаетПрямыеСсылкиТолькоСПоддерживаемыхСерверов(string url, bool accepted)
    {
        var media = ConversionSource.WithLinks(ChatMedia.Read(1, [], [], []), url);
        Assert.Equal(accepted, ConversionSource.HasSource(media));
    }

    [Fact]
    public void ВложениеГалереяИEmbedНеДублируютФайл()
    {
        var card = PostMediaHandler.BuildContainer(new(null, "@artist", null, [], null), Post, ["movie.mp4"], [], _style);
        var file = new ChatMediaFile(77, Clip, "movie.mp4", "video/mp4", 10);
        var media = ChatMedia.Read(1, [file], [new EmbedBuilder().WithImageUrl(Clip).Build()], card.Components);
        Assert.Equal(file, Assert.Single(media.Files));
        Assert.False(media.NeedsRefresh);
        Assert.Equal(77UL, Assert.Single(Gallery("https://media.discordapp.net/attachments/42/77/movie.mp4?ex=3").Files).Id);
    }

    [Fact]
    public async Task НеразрешённоеВложениеВосстанавливаетсяИзRest()
    {
        var incomplete = Gallery("attachment://movie.mp4");
        var count = 0;
        var resolver = new ChatMediaResolver(id =>
        {
            count++;
            Assert.Equal(1UL, id);
            return Task.FromResult<ChatMedia?>(Gallery(Clip));
        }, _ => throw new InvalidOperationException());
        Assert.True(incomplete.NeedsRefresh);
        var file = Assert.Single(await resolver.CollectAsync(incomplete, true, true));
        Assert.Equal(Clip, file.Url);
        Assert.Equal(file, await resolver.FindAsync(1, 77));
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData(Post, Original, "X")]
    [InlineData("https://t.me/artist/123", "https://cdn4.telesco.pe/file/clip.mp4", "Telegram")]
    public async Task ПустаяКарточкаПослеСбросаНаходитОригиналЛишьОдинРаз(string link, string video, string service)
    {
        var empty = ChatMedia.Read(1, [], [new EmbedBuilder().WithUrl(link)
            .WithThumbnailUrl("https://pbs.twimg.com/thumb.jpg").Build()], []);
        var calls = new List<string>();
        var resolver = new ChatMediaResolver(_ =>
        {
            calls.Add("rest");
            return Task.FromResult<ChatMedia?>(empty);
        }, post =>
        {
            Assert.Equal("123", post.Id);
            calls.Add(post.Source);
            return Task.FromResult<IReadOnlyList<SocialMedia>>([new(video, true, null), new(video, true, null)]);
        });
        var item = Assert.Single(await resolver.CollectAsync(empty, true, true));
        Assert.True(item.Video);
        Assert.Equal(video, item.Url);
        Assert.Equal(item, await resolver.FindAsync(1, item.Id));
        Assert.Null(await resolver.FindAsync(1, 99));
        Assert.Equal(["rest", service], calls);
    }

    [Fact]
    public async Task ФайлВГалерееБезВложенийПопадаетВЦитату()
    {
        var resolver = new ChatMediaResolver(_ => throw new InvalidOperationException());
        using var http = Client(_ => Response([1, 2, 3]));
        var files = new List<ChatGptClient.InputFile>();
        var reader = new ChatMediaReader(resolver, new VideoTurn(resolver, null), files, new(), http);
        await reader.ReadAsync(Gallery("https://cdn.discordapp.com/attachments/42/88/photo.png"), true);
        var turn = ChatGptClient.PrepareUserTurn("что здесь?", files);
        Assert.Contains("[quoted images: photo.png]", turn.Text);
        Assert.Equal("data:image/png;base64,AQID", Assert.Single(turn.ImageDataUrls));
    }

    [Fact]
    public async Task ПросроченнаяПодписьОбновляетсяДоПопыткиСкачатьОригинал()
    {
        var calls = new List<string>();
        using var http = Client(url =>
        {
            calls.Add(url);
            return url == Original ? Response([1, 2, 3]) : new HttpResponseMessage(HttpStatusCode.Forbidden);
        });
        var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(Gallery(Clip + "?new")),
            _ => Task.FromResult<IReadOnlyList<SocialMedia>>([new(Original, true, null)]));
        var item = Assert.Single(await resolver.CollectAsync(Gallery(Clip + "?old"), true, true));
        var turn = new VideoTurn(resolver, null, http);
        var path = Path.GetTempFileName();
        try
        {
            Assert.Null(await turn.DownloadAsync(new(1, item.Id, item.Name, true), item, path, 4, null));
            Assert.Equal([Clip + "?old", Clip + "?new", Original], calls);
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ВтораяПопыткаНеПодменяетВидеоСоседним()
    {
        var media = Gallery(Clip);
        var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(media),
            _ => Task.FromResult<IReadOnlyList<SocialMedia>>([new(Original + ".a", true, null), new(Original + ".b", true, null)]));
        var file = Assert.Single(await resolver.CollectAsync(media, true, true));
        var candidates = await resolver.CandidatesAsync(1, file, true).ToListAsync();
        Assert.Equal(file, Assert.Single(candidates));
        Assert.Null(await resolver.FindAsync(1, 1000));
    }

    [Theory]
    [InlineData("http://video.twimg.com/test.mp4")]
    [InlineData("https://cdn.discordapp.com.example.org/test.mp4")]
    [InlineData("https://cdn.discordapp.com@127.0.0.1/test.mp4")]
    [InlineData("https://media.discordapp.net:8080/test.mp4")]
    [InlineData("file:///movie.mp4")]
    [InlineData("https://example.org/player")]
    public void ПроизвольныйАдресНеПринимаетсяЗаМедиа(string url) =>
        Assert.False(MediaDownload.Allowed(url));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ЛимитСоблюдаетсяДажеБезContentLength(bool knownSize)
    {
        using var http = Client(_ =>
        {
            var response = Response([1, 2, 3, 4]);
            if (!knownSize)
            {
                response.Content.Headers.ContentLength = null;
            }

            return response;
        });
        var path = Path.GetTempFileName();
        try
        {
            var budget = new VideoDownloadBudget(3);
            var error = await MediaDownload.SaveAsync(http, Clip, path, 3, TimeSpan.FromSeconds(1), budget);
            Assert.Equal("source size limit", error);
            Assert.Equal(0, new FileInfo(path).Length);
            Assert.Equal(knownSize ? 3 : 0, budget.Remaining);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ЛимитНеЗапускаетРезервныеЗапросы()
    {
        var resolver = new ChatMediaResolver(_ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        var turn = new VideoTurn(resolver, null);
        var item = new ChatMediaFile(77, Clip, "movie.mp4", Size: 100);
        Assert.Equal("source size limit", await turn.DownloadAsync(new(1, 77, item.Name, true), item, "", 99, null));
        Assert.True(turn.Register(1, item, false));
        Assert.True(turn.Register(2, item, true));
        Assert.False(turn.Register(3, item, true));
    }

    [Fact]
    public async Task ОтветНаСтаруюКарточкуДаётРаскадровкуИПовторныйКадрИзКэша()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "clip.mp4");
            var generated = await ProcessRunner.RunAsync("ffmpeg", ["-v", "error", "-f", "lavfi", "-i",
                "testsrc2=s=180x320:r=10:d=4", path], TimeSpan.FromSeconds(15));
            Assert.True(generated.Ok, generated.StandardError);
            var media = Gallery("attachment://movie.mp4");
            var cache = new VideoCache(temp.FullName, 1024 * 1024);
            var downloads = 0;
            using var http = Client(url =>
            {
                downloads++;
                Assert.Equal(Original, url);
                return Response(File.ReadAllBytes(path));
            });
            var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(media),
                _ => Task.FromResult<IReadOnlyList<SocialMedia>>([new(Original, true, null)]));
            var files = new List<ChatGptClient.InputFile>();
            var budget = new ChatInputBudget();
            var videos = new VideoTurn(resolver, null, http, cache);
            await new ChatMediaReader(resolver, videos, files, budget, http).ReadAsync(media, true);
            await videos.PrepareAsync("что на видео?", files, budget);
            var turn = ChatGptClient.PrepareUserTurn(videos.Summary, files);
            Assert.Contains("[quoted video: 1, movie.mp4]", turn.Text);
            Assert.Contains("storyboard 3x4", turn.Text);
            Assert.StartsWith("data:image/jpeg;base64,", Assert.Single(turn.ImageDataUrls));
            Assert.DoesNotContain(Original, turn.Text);

            var inspection = await videos.RefineAsync("""{"mode":"frame","video":1,"time":1}""", new());
            Assert.Contains("frame at 00:00:01", inspection.Text);
            Assert.Single(inspection.ImageDataUrls);

            var next = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(media),
                _ => Task.FromResult<IReadOnlyList<SocialMedia>>([new(Original + "?renewed", true, null)]));
            var followUp = new VideoTurn(next, videos.Current, http, cache);
            files.Clear();
            await followUp.PrepareAsync("на 2 секунде", files, new());
            Assert.Contains("frame at 00:00:02", followUp.Summary);
            Assert.Single(files);
            Assert.Equal(1, downloads);
            Assert.Single(temp.EnumerateFiles("*.media", SearchOption.AllDirectories));
            Assert.Empty(temp.EnumerateFiles("*.jpg", SearchOption.AllDirectories));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task УдалённаяКарточкаНеВосстанавливаетсяИзЧужогоПоста()
    {
        var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(null), _ => throw new InvalidOperationException());
        Assert.Null(await resolver.FindAsync(1, ChatMediaFile.FromUrl(Original, "video/mp4").Id));
    }

    [Fact]
    public async Task ОтключённыйАнализНеЗагружаетРоликИзСоцсети()
    {
        var media = Gallery("attachment://movie.mp4");
        var resolver = new ChatMediaResolver(_ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        var files = await resolver.CollectAsync(media, true, false, alreadyFresh: true);
        Assert.False(Assert.Single(files).Available);
    }

    [Fact]
    public async Task СледующаяЗагрузкаУчитываетОбщийБюджет()
    {
        using var http = Client(_ => Response([1, 2]));
        var path = Path.GetTempFileName();
        try
        {
            var budget = new VideoDownloadBudget(3);
            Assert.Null(await MediaDownload.SaveAsync(http, Clip, path, budget.Remaining, TimeSpan.FromSeconds(1), budget));
            Assert.Equal(1, budget.Remaining);
            Assert.Equal("source size limit",
                await MediaDownload.SaveAsync(http, Original, path, budget.Remaining, TimeSpan.FromSeconds(1), budget));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ПриОтключённомКэшеИсходникОстаётсяВРабочемКаталоге()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var cache = new VideoCache(temp.FullName, 0);
            var input = Path.Combine(temp.FullName, "clip.mp4");
            var source = new VideoSource(42, 77, "clip.mp4", false);
            File.WriteAllBytes(input, [1]);
            Assert.Equal(input, cache.Store(source, input, DateTime.UtcNow));
            Assert.Null(cache.Find(source, DateTime.UtcNow));
            Assert.True(File.Exists(input));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData("https://media.tenor.com/abc/animation.gif")]
    [InlineData("https://media1.tenor.com/abc/animation.mp4")]
    [InlineData("https://static.klipy.com/items/abc.gif")]
    [InlineData("https://static1.klipy.com/items/abc.webm")]
    [InlineData("https://static2.klipy.com/items/abc.gif")]
    [InlineData("https://media3.giphy.com/media/abc/giphy.gif")]
    public void АнимацияИзСсылкиИПревьюНеПревращаетсяВПервыйКадр(string url)
    {
        var embed = new EmbedBuilder().WithImageUrl(url).Build();
        var media = ChatMedia.Read(1, [], [embed], [], $"что это? {url}");
        var animation = Assert.Single(media.Files);
        Assert.True(animation.Available && animation.Video && !animation.Preview);
        Assert.Equal(url, animation.Url);
        Assert.Equal(animation.Id, Assert.Single(ChatMedia.Read(1, [], [], [], url).Files).Id);
    }

    [Theory]
    [InlineData("https://tenor.com/view/cat-gif-123", "https://media.tenor.com/abc/cat.mp4")]
    [InlineData("https://klipy.com/gifs/cat", "https://static2.klipy.com/abc/cat.mp4")]
    [InlineData("https://giphy.com/gifs/cat-123", "https://media.giphy.com/media/abc/giphy.mp4")]
    public async Task СтраницаСОднойОбложкойВосстанавливаетРолик(string page, string url)
    {
        var requests = 0;
        using var http = Client(address =>
        {
            requests++;
            Assert.Equal(page, address);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($"""
                    <meta property="og:image" content="https://media.tenor.com/abc/small.gif">
                    <meta property="og:video" content="https://example.org/other.mp4">
                    <meta property="og:video:secure_url" content="{url}">
                    """)
            };
        });
        var embed = new EmbedBuilder().WithUrl(page).WithThumbnailUrl("https://media.tenor.com/abc/cat.png").Build();
        var media = ChatMedia.Read(1, [], [embed], [], page);
        var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(media), pages: http);
        var files = await resolver.CollectAsync(media, true, true);
        var animation = Assert.Single(files, file => !file.Preview);
        Assert.True(animation.Video);
        Assert.Equal(url, animation.Url);
        Assert.Equal(1, requests);

        var afterRestart = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(ChatMedia.Read(1, [], [], [], page)), pages: http);
        var same = await afterRestart.FindAsync(1, animation.Id);
        Assert.NotNull(same);
        var refreshed = await afterRestart.CandidatesAsync(1, same, true).FirstAsync();
        Assert.Equal(url, refreshed.Url);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("https://tenor.com.example.org/view/test")]
    [InlineData("https://klipy.com@127.0.0.1/gifs/test")]
    [InlineData("https://klipy.com:1234/gifs/test")]
    [InlineData("https://static.klipy.com.example.org/clip.gif")]
    [InlineData("https://example.org/test.gif")]
    [InlineData("https://tenor.com/settings")]
    public void СсылкаНаПроизвольныйСайтНеСчитаетсяАнимацией(string url) =>
        Assert.Empty(AnimationLinks.InText(url));

    [Fact]
    public async Task БезАнализаСтраницыНеЗагружаются()
    {
        using var http = Client(_ => throw new InvalidOperationException());
        var media = ChatMedia.Read(1, [], [], [], "https://klipy.com/gifs/cat");
        var resolver = new ChatMediaResolver(_ => throw new InvalidOperationException(), pages: http);
        var file = Assert.Single(await resolver.CollectAsync(media, false, false));
        Assert.False(file.Available);
    }

    [Fact]
    public async Task ГифкаПоСсылкеДаётРаскадровкуИРазныеКадрыПриУточнении()
    {
        if (Environment.GetEnvironmentVariable("MEWO_TEST_FFMPEG") != "1")
        {
            return;
        }

        const string page = "https://klipy.com/gifs/example";
        const string gif = "https://static1.klipy.com/test/animation.gif";
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "animation.gif");
            var generated = await ProcessRunner.RunAsync("ffmpeg", ["-v", "error", "-f", "lavfi", "-i",
                "testsrc2=s=160x90:r=10:d=2.8", path], TimeSpan.FromSeconds(10));
            Assert.True(generated.Ok, generated.StandardError);
            var media = ChatMedia.Read(1, [], [new EmbedBuilder().WithUrl(page)
                .WithImageUrl("https://static1.klipy.com/test/first.jpg").Build()], [], page);
            var requests = new List<string>();
            using var http = Client(address =>
            {
                requests.Add(address);
                return address == page
                    ? new(HttpStatusCode.OK) { Content = new StringContent($"<meta property='og:image' content='{gif}'>") }
                    : Response(File.ReadAllBytes(path));
            });
            var resolver = new ChatMediaResolver(_ => Task.FromResult<ChatMedia?>(media), pages: http);
            var files = new List<ChatGptClient.InputFile>();
            var budget = new ChatInputBudget();
            var cache = new VideoCache(temp.FullName, 1024 * 1024);
            var turn = new VideoTurn(resolver, null, http, cache);
            await new ChatMediaReader(resolver, turn, files, budget, http).ReadAsync(media, true);
            await turn.PrepareAsync("что это?", files, budget);
            Assert.Contains("storyboard 3x2", turn.Summary);
            Assert.True(Assert.Single(files).IsQuoted);
            files.Clear();
            var first = new VideoTurn(resolver, turn.Current, http, cache);
            await first.PrepareAsync("на 1 секунде", files, new());
            var image = Assert.Single(files).Content;
            files.Clear();
            var second = new VideoTurn(resolver, first.Current, http, cache);
            await second.PrepareAsync("на 2 секунде", files, new());
            Assert.False(image.SequenceEqual(Assert.Single(files).Content));
            Assert.Equal([page, gif], requests);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static ChatMedia Gallery(params string[] urls)
    {
        var gallery = new MediaGalleryBuilder();
        foreach (var url in urls)
        {
            gallery.AddItem(new MediaGalleryItemProperties(new UnfurledMediaItemProperties(url)));
        }

        var container = new ContainerBuilder().AddComponent(new TextDisplayBuilder().WithContent($"### [@artist]({Post})"))
            .AddComponent(gallery);
        return ChatMedia.Read(1, [], [], new ComponentBuilderV2().AddComponent(container).Build().Components);
    }

    private static HttpResponseMessage Response(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpClient Client(Func<string, HttpResponseMessage> respond) => new(new TestHandler(respond));

    private sealed class TestHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!.AbsoluteUri));
    }
}
