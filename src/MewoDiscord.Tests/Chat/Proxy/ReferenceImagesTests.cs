using System.Net;
using System.Text;
using System.Text.Json;
using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Tests.Chat.Proxy;

[Trait("Category", "Offline")]
public partial class ReferenceImagesTests
{
    private static readonly byte[] _photo = [0xff, 0xd8, 0xff, 7];
    private static readonly byte[] _avatar = [137, 80, 78, 71, 13, 10, 26, 10];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ПоказываетАватаркуУчастникаПредыдущегоВопроса(bool responses)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Discord.SnowflakeUtils.ToSnowflake(now);
        var input = new TurnContext(1, 2, "session", 7, id, null, TurnRoute.Direct, new(id, "Покажи его аватарку", 1, 5))
        {
            Member = new(7, 3, "notes", 5, now.AddMinutes(-1), [], [])
        };
        var current = true;
        var history = new ChannelHistory(1, 2, 1, id, 40, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), context: input)
        { CheckSession = () => current };
        using var http = new HttpClient(new Handler(_ => new ByteArrayContent(_avatar)));
        var refs = new ReferenceImages(user => user == "3" && history.CanUseMember(3)
            ? "https://cdn.discordapp.com/avatar.png" : null, null, http);
        var tools = new ChatTools(null, history, references: refs);
        var turn = new ChatTurn("user", tools.Hint + "\n" + input.Query, []);
        var body = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var count = 0;
        var result = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", body, tools, json =>
        {
            if (count++ == 0)
            {
                var key = MyRegex().Match(json).Value;
                Assert.NotEmpty(key);
                return Task.FromResult(ToolContractTests.Call(responses, "get_avatar", JsonSerializer.Serialize(new { user = key, attach = true })));
            }

            Assert.Contains("queued for the Discord reply", json);
            return Task.FromResult(new ProxyResponse("ok"));
        });

        Assert.Equal("ok", result.Body);
        Assert.Equal(2, count);
        Assert.Equal(_avatar, Assert.Single(tools.WithAttachments(new("вот", [])).Images).Content);
        current = false;
        Assert.Empty(tools.Available());
        Assert.False(tools.CanSend);
        Assert.Empty(tools.WithAttachments(new("вот", [])).Images);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ПоказАватаркиБезПоискаИГенерацииПрикладываетСкачанныйФайл(bool responses)
    {
        var downloads = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            downloads++;
            return new ByteArrayContent(_avatar);
        }));
        var references = new ReferenceImages(user => user == "self" ? "https://cdn.discordapp.com/avatar.png" : null, null, http);
        var tools = new ChatTools(null, null, references: references);
        var turn = new ChatTurn("user", "[Lycoris] Покажи мою аватарку", []);
        var request = responses ? BuildResponsesRequestJson("m", 100, [], turn) : BuildChatRequestJson("m", 100, [], turn);
        var step = 0;
        var result = await PostWithInspectionAsync(responses ? "/v1/responses" : "/v1/chat/completions", request, tools, json =>
        {
            if (step++ == 0)
            {
                Assert.Contains("get_avatar", json);
                Assert.Contains("\"attach\"", json);
                Assert.DoesNotContain("attach_images", tools.Available());
                const string name = "get_avatar";
                const string arguments = """{"user":"self","attach":true}""";
                var body = responses
                    ? JsonSerializer.Serialize(new { output = new[] { new { type = "function_call", call_id = "1", name, arguments } } })
                    : JsonSerializer.Serialize(new { choices = new[] { new { message = new { tool_calls = new[] { new { id = "1", type = "function", function = new { name, arguments } } } } } } });
                return Task.FromResult(new ProxyResponse(body));
            }

            Assert.Contains("queued for the Discord reply", json);
            Assert.DoesNotContain("attach_images", tools.Available());
            return Task.FromResult(new ProxyResponse(responses ? """{"output_text":"Вот!"}""" : """{"choices":[{"message":{"content":""}}]}"""));
        });

        var parsed = responses ? ParseResponsesResponse(result.Body!).Reply : ParseChatResponse(result.Body!);
        var reply = AddAttachments(parsed, tools);
        var avatar = Assert.Single(reply.Images);
        Assert.Equal("avatar.png", ChatGptSessionHandler.BuildImageFileName(avatar, 0));
        Assert.Equal(_avatar, avatar.Content);
        Assert.Equal(1, downloads);
        Assert.Equal(2, step);
        Assert.Empty(tools.IncludeResults(turn).ImageDataUrls);
        var session = new ChatGptSession();
        session.Commit(turn, reply);
        Assert.Null(session.LastImage);
        Assert.EndsWith("[attached references: avatar]", session.History[^1].Text);
        Assert.DoesNotContain("generated images", session.History[^1].Text);
    }

    [Fact]
    public async Task ПослеОсмотраПрикладываетТолькоВыбранныеИсходникиБезДублейИПовторногоСкачивания()
    {
        var downloads = 0;
        using var http = new HttpClient(new Handler(url =>
        {
            downloads++;
            return new ByteArrayContent(url.Host == "cdn.discordapp.com" ? _avatar : _photo);
        }));
        var references = new ReferenceImages(user => user == "Alex" ? "https://cdn.discordapp.com/avatar.png" : null,
            (_, _) => Task.FromResult<IReadOnlyList<WebPhoto>>([new("https://site.example/1", null), new("https://site.example/2", null)]), http);
        var tools = new ChatTools(null, null, references: references);
        await tools.ExecuteAsync("get_avatar", """{"user":"Alex"}""");
        var photos = await tools.ExecuteAsync("search_web_images", """{"query":"band"}""");
        Assert.Contains("web2", photos.Text);
        Assert.Contains("attach_images", tools.Available());
        var text = new ChatReply("Описание", []);
        Assert.Empty(AddAttachments(text, tools).Images);
        var invalid = await tools.ExecuteAsync("attach_images", """{"ids":["web1","https://site.example/3"]}""");
        Assert.Contains("invalid image selection", invalid.Text);
        Assert.Empty(AddAttachments(text, tools).Images);
        await tools.ExecuteAsync("attach_images", """{"ids":["web2","avatar","web2"]}""");
        var generated = new GeneratedImage([1, 2, 3], "image/png", null);
        var reply = AddAttachments(new("Монтаж", [generated]), tools);
        Assert.Equal(3, downloads);
        Assert.Equal(3, reply.Images.Count);
        Assert.Equal("web2.jpg", ChatGptSessionHandler.BuildImageFileName(reply.Images[1], 1));
        Assert.Equal(_photo, reply.Images[1].Content);
        Assert.Equal(_avatar, reply.Images[2].Content);
        var session = new ChatGptSession();
        session.Commit(new("user", "Покажи монтаж и исходники", []), reply);
        Assert.Same(generated, session.LastImage);
        Assert.EndsWith("[generated images: 1]\n[attached references: web2, avatar]", session.History[^1].Text);
        Assert.Empty(AddAttachments(ParseChatResponse("bad json"), tools).Images);
        Assert.Empty(AddAttachments(new("", [], Unauthorized: true), tools).Images);
        tools.Job.Cancel();
        Assert.Empty(AddAttachments(text, tools).Images);
    }

    [Fact]
    public async Task УпоминаниеКаналаНеСкрываетАватаркуИПовторноПроверяетсяДоступ()
    {
        var allowed = true;
        var reports = new ChannelReports(() => [new(43, "чат")], _ => allowed,
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(), "В <#43> покажи мою аватарку");
        var history = new ChannelHistory(1, 2, 10, 100, 160, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException())
        { Reports = reports };
        using var http = new HttpClient(new Handler(_ => new ByteArrayContent(_avatar)));
        var tools = new ChatTools(null, history,
            references: new ReferenceImages(_ => "https://cdn.discordapp.com/avatar.png", null, http));
        Assert.Contains("get_avatar", tools.Available());
        Assert.DoesNotContain("read_history", tools.Available());
        await tools.ExecuteAsync("list_channels", "{}");
        await tools.ExecuteAsync("get_avatar", "{}");
        await tools.ExecuteAsync("attach_images", """{"ids":["avatar"]}""");
        Assert.Single(AddAttachments(new("", []), tools).Images);
        allowed = false;
        Assert.False(tools.CanDeliver);
        Assert.Empty(AddAttachments(new("", []), tools).Images);
    }

    [Fact]
    public async Task ИсходникМожноПриложитьДажеПослеИсчерпанияЛимитаВходныхКартинок()
    {
        using var http = new HttpClient(new Handler(_ => new ByteArrayContent(_avatar)));
        var references = new ReferenceImages(_ => "https://cdn.discordapp.com/avatar.png", null, http);
        var tools = new ChatTools(null, null, references: references);
        tools.Start([new("user", "Покажи", [.. Enumerable.Repeat(BuildDataUrl("image/png", _avatar), MaxImagesPerRequest - 1)])]);
        await tools.ExecuteAsync("get_avatar", "{}");
        Assert.Contains("attach_images", tools.Available());
        await tools.ExecuteAsync("attach_images", """{"ids":["avatar"]}""");
        Assert.Single(AddAttachments(new("", []), tools).Images);
        Assert.DoesNotContain("attach_images", tools.Available());
        var next = new ChatTools(null, null, references: new ReferenceImages(_ => null, null, http));
        Assert.DoesNotContain("attach_images", next.Available());
        Assert.Empty(AddAttachments(new("", []), next).Images);
    }

    [Fact]
    public async Task МодельНаходитФотоБерётАватаркуИПолучаетОбаОбразцаДляПравки()
    {
        using var http = new HttpClient(new Handler(uri => new ByteArrayContent(uri.Host == "cdn.discordapp.com" ? _avatar : _photo)));
        var references = new ReferenceImages(user => user == "self" ? "https://cdn.discordapp.com/avatar.png" : null,
            (query, token) => FindWebPhotosAsync(query, token, (body, _) =>
            {
                Assert.Contains("web_search_call.results", body);
                Assert.DoesNotContain("Yaniko", body);
                return Task.FromResult(new ProxyResponse("""
                    {"output":[{"type":"web_search_call","results":[{"type":"image_result",
                    "image_url":"https://images.example/photo.jpg","source_website_url":"https://source.example/band"}]}]}
                    """));
            }), http);
        var tools = new ChatTools(null, null, references: references);
        var turn = new ChatTurn("user", "[Yaniko] Найди фото музыканта и замени его персонажем с моей аватарки", []);
        var request = BuildResponsesRequestJson("m", 100, [], turn);
        var step = 0;
        var response = await PostWithInspectionAsync("/v1/responses", request, tools, json =>
        {
            using var doc = JsonDocument.Parse(json);
            var input = doc.RootElement.GetProperty("input").GetRawText();
            var images = doc.RootElement.GetProperty("input").EnumerateArray()
                .Where(item => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                .SelectMany(item => item.GetProperty("content").EnumerateArray())
                .Where(item => item.GetProperty("type").GetString() == "input_image")
                .Select(item => item.GetProperty("image_url").GetString()).ToArray();
            Assert.Equal(step, images.Length);
            Assert.Contains("image_generation", json);
            if (step == 0)
            {
                Assert.Contains("search_web_images", json);
                Assert.Contains("get_avatar", json);
            }
            else
            {
                Assert.Contains("https://source.example/band", input);
                Assert.Equal(BuildDataUrl("image/jpeg", _photo), images[0]);
                Assert.DoesNotContain("search_web_images", tools.Available());
            }

            if (step == 2)
            {
                Assert.Equal(BuildDataUrl("image/png", _avatar), images[1]);
                Assert.DoesNotContain("get_avatar", tools.Available());
                return Task.FromResult(new ProxyResponse("""{"output":[{"type":"image_generation_call","result":"AQID"}]}"""));
            }

            var name = step == 0 ? "search_web_images" : "get_avatar";
            var arguments = step == 0 ? """{"query":"band photo"}""" : """{"user":"self"}""";
            var body = JsonSerializer.Serialize(new { output = new[] { new { type = "function_call", call_id = $"call-{step++}", name, arguments } } });
            return Task.FromResult(new ProxyResponse(body));
        });

        Assert.Equal(2, step);
        Assert.Single(ParseResponsesResponse(response.Body!).Reply.Images);
        Assert.Empty(tools.IncludeResults(turn).ImageDataUrls);
        Assert.Equal(2, Assert.Single(tools.WithResults([turn])).ImageDataUrls.Count);
    }

    [Fact]
    public async Task РезервныйПоискЧитаетКарточкуЦитатыИгнорируяСсылкуВТексте()
    {
        var calls = 0;
        var urls = new List<string>();
        var photos = await FindWebPhotosAsync("сцена", default, (_, _) =>
            Task.FromResult(calls++ == 0 ? new ProxyResponse(null, Unsupported: true) : new ProxyResponse("""
                {"output":[{"type":"message","content":[{"text":"https://untrusted.example/test.jpg",
                "annotations":[{"type":"url_citation","url":"https://site.example/music"}]}]}]}
                """)));
        var photo = Assert.Single(photos);
        Assert.True(photo.Page);
        using var http = new HttpClient(new Handler(uri =>
        {
            urls.Add(uri.AbsoluteUri);
            return uri.AbsolutePath == "/music"
                ? new StringContent("<meta property='og:image' content='/cover.jpg'>", Encoding.UTF8, "text/html")
                : new ByteArrayContent(_photo);
        }));
        var references = new ReferenceImages(_ => null, (_, _) => Task.FromResult(photos), http);
        var result = await references.SearchAsync("сцена", new(), default);
        Assert.Single(result.ImageDataUrls);
        Assert.Equal(["https://site.example/music", "https://site.example/cover.jpg"], urls);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.10.5")]
    [InlineData("10.0.0.2")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.10.5")]
    [InlineData("172.31.0.1")]
    [InlineData("::1")]
    public void ЛокальныеАдресаНеИспользуютсяДляИсточников(string address)
    {
        Assert.False(ReferenceImages.IsPublic(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task НеПринимаетПроизвольныеАдресаВместоАватараИПроверяетРазмерДоПередачи()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            calls++;
            return new ByteArrayContent(new byte[2 * 1024 * 1024 + 1]);
        }));
        var references = new ReferenceImages(_ => "https://example.org/a.png", null, http);
        var tools = new ChatTools(null, null, references: references);
        Assert.DoesNotContain("search_web_images", tools.Available());
        Assert.Empty((await tools.ExecuteAsync("get_avatar", "{}")).ImageDataUrls);
        Assert.Equal(0, calls);
        var search = new ReferenceImages(_ => null, (_, _) => Task.FromResult<IReadOnlyList<WebPhoto>>(
            [new("http://site.example/a", null), new("https://127.0.0.1/b", null), new("https://site.example/large", null)]), http);
        Assert.Empty((await search.SearchAsync("фото", new(), default)).ImageDataUrls);
        Assert.Equal(1, calls);
    }

    private sealed class Handler(Func<Uri, HttpContent> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = response(request.RequestUri!) });
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"member:\d+-[a-f0-9]{8}")]
    private static partial System.Text.RegularExpressions.Regex MyRegex();
}
