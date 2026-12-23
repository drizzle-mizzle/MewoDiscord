using System.Reflection;

using Discord;

using MewoDiscord.Infrastructure;
using MewoDiscord.Posts;
using MewoDiscord.Posts.X.Translation;

namespace MewoDiscord.Tests.Posts.X.Translation;

[Collection("state-directory")]
[Trait("Category", "Offline")]
public sealed class XTranslationCacheTests : IDisposable
{
    private static readonly DateTimeOffset _now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory("mewo-x-tests-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("🔄", true)]
    [InlineData("🔄️", true)]
    [InlineData("🌐", false)]
    public void X_ПереключениеПринимаетОбаНаписанияЭмодзи(string name, bool expected)
    {
        Assert.Equal(expected, XTranslationHandler.IsToggleReaction(name));
    }

    [Fact]
    public void X_ОбращениеНеПродлеваетДесятиминутныйСрок()
    {
        var cache = new XTranslationMessageCache(_root);
        _ = cache.AddOrGet(Context(1), _now);

        Assert.True(cache.TryGet(1, _now.AddMinutes(9), out var known));
        Assert.Equal(_now.AddMinutes(10), known!.ExpiresAt);
        Assert.Equal(_now.AddMinutes(9), known.LastAccessAt);
        Assert.False(cache.TryGet(1, _now.AddMinutes(10), out _));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void X_ДвадцатьПерваяКарточкаВытесняетДавноНеИспользованную()
    {
        var cache = new XTranslationMessageCache(_root);

        for (ulong id = 1; id <= XTranslationMessageCache.MaxEntries; id++)
        {
            cache.AddOrGet(Context(id), _now.AddSeconds(id));
        }

        Assert.True(cache.TryGet(1, _now.AddMinutes(2), out _));
        cache.AddOrGet(Context(21), _now.AddMinutes(3));

        Assert.Equal(XTranslationMessageCache.MaxEntries, cache.Count);
        Assert.True(cache.TryGet(1, _now.AddMinutes(4), out _));
        Assert.False(cache.TryGet(2, _now.AddMinutes(4), out _));
        Assert.True(cache.TryGet(21, _now.AddMinutes(4), out _));
    }

    [Fact]
    public async Task X_ПросрочкаУдаляетЗаписьИФайлыСДиска()
    {
        var cache = new XTranslationMessageCache(_root);
        var entry = cache.AddOrGet(Context(1), _now);
        using var files = new XTranslationFiles(entry);
        var image = await files.SaveImageAsync("original", 1, [1, 2, 3], "image/png");
        files.Commit();

        Assert.True(File.Exists(image.FilePath));
        cache.CleanupExpired(_now.AddMinutes(10));

        Assert.Equal(0, cache.Count);
        Assert.False(Directory.Exists(entry.DirectoryPath));
    }

    [Fact]
    public void X_СтартоваяОчисткаУдаляетОсиротевшиеКаталоги()
    {
        var orphan = Directory.CreateDirectory(Path.Combine(_root, "old-message"));
        var orphanFile = Path.Combine(orphan.FullName, "orphan.png");
        File.WriteAllBytes(orphanFile, [1, 2, 3]);
        var cache = new XTranslationMessageCache(_root);

        cache.CleanupStorage();

        Assert.True(Directory.Exists(_root));
        Assert.False(File.Exists(orphanFile));
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public void X_ОткатИспользуетСохранённыеТекстИКартинкиИРазблокируетКнопки()
    {
        var cache = new XTranslationMessageCache(_root);
        var entry = cache.AddOrGet(Context(1, "Original", [Photo(1)]), _now);
        XTranslationImage[] originals = [new("original.png", "x-original-1.png", "image/png", 3)];
        XTranslationImage[] translations = [new("translated.png", "x-translated-1.png", "image/png", 3)];

        Assert.True(entry.TryStartText());
        Assert.True(entry.TryStartImages());
        entry.StoreTranslatedCaption("Перевод");
        entry.StoreImageVariants(originals, translations);
        entry.SetView(true);

        Assert.Equal("Перевод", entry.PostFor(entry.IsTranslated).Caption);
        Assert.Same(translations, entry.ImagesFor(entry.IsTranslated));
        Assert.False(entry.TryStartText());
        Assert.False(entry.TryStartImages());

        entry.SetView(false);

        Assert.Equal("Original", entry.PostFor(entry.IsTranslated).Caption);
        Assert.Same(originals, entry.ImagesFor(entry.IsTranslated));
        Assert.True(entry.HasTranslation);
        Assert.True(entry.TryStartText());
        Assert.True(entry.TryStartImages());
    }

    [Fact]
    public void X_ВосстановленныйПереводТребуетТолькоОригинальныеКартинки()
    {
        var cache = new XTranslationMessageCache(_root);
        var entry = cache.AddOrGet(Context(1, "Original", [Photo(1)]), _now);

        entry.SetRestoredView(translated: true, translatedImages: true);

        Assert.True(entry.IsTranslated);
        Assert.True(entry.NeedsOriginalImageDownload);
        Assert.False(entry.HasTranslation);
        Assert.Empty(entry.TranslatedImages);
        Assert.Equal("Original", entry.PostFor(false).Caption);

        entry.SetView(false);

        Assert.False(entry.NeedsOriginalImageDownload);
    }

    [Fact]
    public void X_ТекстовыйПереводСкачиваетТолькоОтсутствующиеОригиналы()
    {
        var cache = new XTranslationMessageCache(_root);
        var fresh = cache.AddOrGet(
            Context(1, "Original", [Photo(1)]) with { FileNames = ["x-image-1.jpg"] },
            _now);

        Assert.True(XTranslationRenderer.NeedsOriginalAttachmentDownload(fresh));

        fresh.StoreOriginalImages([new("original.png", "x-original-1.png", "image/png", 3)]);
        Assert.False(XTranslationRenderer.NeedsOriginalAttachmentDownload(fresh));

        var translated = cache.AddOrGet(
            Context(2, "Original", [Photo(1)]) with { FileNames = ["x-translated-1.png"] },
            _now);
        translated.StoreTranslatedImages([new("translated.png", "x-translated-1.png", "image/png", 3)]);
        Assert.False(XTranslationRenderer.NeedsOriginalAttachmentDownload(translated));

        var withoutFiles = cache.AddOrGet(Context(3), _now);
        Assert.False(XTranslationRenderer.NeedsOriginalAttachmentDownload(withoutFiles));
    }

    [Fact]
    public async Task X_ОригинальноеВидеоСохраняетсяСоСвоимРасширением()
    {
        var cache = new XTranslationMessageCache(_root);
        var entry = cache.AddOrGet(Context(1), _now);
        byte[] content = [1, 2, 3];

        using var files = new XTranslationFiles(entry);
        var video = await files.SaveMediaAsync("original", 1, content, "video/mp4", ".mp4");
        files.Commit();

        Assert.Equal("x-original-1.mp4", video.FileName);
        Assert.Equal("video/mp4", video.MimeType);
        Assert.Equal(content, await File.ReadAllBytesAsync(video.FilePath));
    }

    [Fact]
    public async Task X_ОткатВозвращаетДоступныеРаздельныеРеакции()
    {
        var cache = new XTranslationMessageCache(_root);
        var both = cache.AddOrGet(Context(1, "Original", [Photo(1)]), _now);
        var textOnly = cache.AddOrGet(Context(2, "Original"), _now);
        var imagesOnly = cache.AddOrGet(Context(3, "", [Photo(1)]), _now);

        await XTranslationHandler.RestoreTranslationReactionsAsync(both);
        await XTranslationHandler.RestoreTranslationReactionsAsync(textOnly);
        await XTranslationHandler.RestoreTranslationReactionsAsync(imagesOnly);

        Assert.Equal(["🌐", "🖼️"], AddedReactions(both));
        Assert.Equal(["🌐"], AddedReactions(textOnly));
        Assert.Equal(["🖼️"], AddedReactions(imagesOnly));
    }

    [Fact]
    public void X_ХранилищеПереводовВКаталогеСостояния()
    {
        var cache = XTranslationMessageCache.FromStateDirectory();

        Assert.Equal(Path.GetFullPath(Path.Combine(AppConfig.StateDirectory, "x-translations")), cache.RootDirectory);
    }

    [Fact]
    public async Task X_ПослеПерезапускаВосстанавливаетсяТолькоСообщениеБотаИзRest()
    {
        var cache = new XTranslationMessageCache(_root);
        var restorer = new XTranslationRestorer(cache);
        var context = Context(123);
        var proxy = (MessageProxy)(object)context.Message;
        proxy.Embeds = [new EmbedBuilder().WithUrl(context.PostUrl).WithDescription("Перевод").Build()];
        var requests = 0;

        Task<XTranslationMessage?> RestoreAsync(ulong botId) => restorer.RestoreAsync(
            null,
            () => Task.FromResult<IMessage>(context.Message),
            botId,
            XTranslationKind.Toggle,
            1024,
            (id, _) =>
            {
                requests++;
                return Task.FromResult<SocialPost?>(id == "123" ? context.Post : null);
            });

        Assert.Null(await RestoreAsync(21));
        Assert.Equal(0, requests);
        var restored = await RestoreAsync(42);

        Assert.NotNull(restored);
        Assert.True(restored.IsTranslated);
        Assert.Same(context.Message, restored.Context.Message);
        Assert.Equal(context.Post.Caption, restored.PostFor(false).Caption);
        Assert.True(cache.IsCurrent(restored));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task X_НеудачныйПереводКартинокСохраняетОригиналДляОтката(bool noText)
    {
        var cache = new XTranslationMessageCache(_root, new FixedClock(_now));
        var entry = cache.AddOrGet(Context(1, "Original", [Photo(1)]), _now);
        var renderer = new XTranslationRenderer(cache);
        byte[] content = [1, 2, 3];
        using var first = new XTranslationFiles(entry);
        var image = await first.SaveImageAsync("original", 1, content, "image/png");
        var result = await renderer.RenderAsync(entry, first, true, "Перевод", [image]);
        Assert.Equal(XTranslationResult.Success, result);
        string? discarded = null;

        await XTranslationHandler.ProcessReactionAsync(
            cache, entry, XTranslationKind.Images, new Emoji("🖼️"), 42,
            async files =>
            {
                var copy = await files.SaveImageAsync("original", 1, [9], "image/png");
                discarded = copy.FilePath;
                return noText ? XTranslationResult.NoText : XTranslationResult.Failed;
            });

        Assert.NotNull(discarded);
        Assert.False(File.Exists(discarded));
        Assert.Equal(content, await File.ReadAllBytesAsync(image.FilePath));
        Assert.Equal("Перевод", entry.PostFor(entry.IsTranslated).Caption);
        Assert.Equal(noText, entry.ImageTranslationStarted);
        using var rollback = new XTranslationFiles(entry);
        Assert.Equal(XTranslationResult.Success, await renderer.RenderAsync(entry, rollback, false));
        Assert.False(entry.IsTranslated);
    }

    [Fact]
    public async Task X_ТаймаутВозвращаетРеакциюИРазрешаетПовтор()
    {
        var cache = new XTranslationMessageCache(_root, new FixedClock(_now));
        var entry = cache.AddOrGet(Context(1), _now);
        var emote = new Emoji("🌐");

        await XTranslationHandler.ProcessReactionAsync(
            cache, entry, XTranslationKind.Text, emote, 42,
            _ => Task.FromException<XTranslationResult>(new TimeoutException()));

        Assert.False(entry.TextTranslationStarted);
        Assert.Contains("🌐", AddedReactions(entry));

        await XTranslationHandler.ProcessReactionAsync(
            cache, entry, XTranslationKind.Text, emote, 42,
            files => new XTranslationRenderer(cache).RenderAsync(entry, files, true, "Перевод"));

        Assert.True(entry.IsTranslated);
        Assert.Contains("🔄", AddedReactions(entry));
    }

    [Fact]
    public async Task X_ОдновременныеРеакцииНеДублируютУспешныйПеревод()
    {
        var cache = new XTranslationMessageCache(_root, new FixedClock(_now));
        var entry = cache.AddOrGet(Context(1), _now);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        Task TranslateAsync(ulong userId) => XTranslationHandler.ProcessReactionAsync(
            cache, entry, XTranslationKind.Text, new Emoji("🌐"), userId,
            async files =>
            {
                calls++;
                await gate.Task;
                return await new XTranslationRenderer(cache).RenderAsync(entry, files, true, "Перевод");
            });

        var first = TranslateAsync(41);
        var second = TranslateAsync(42);
        Assert.False(second.IsCompleted);
        gate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(1, calls);
        Assert.True(entry.IsTranslated);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task X_ВытеснениеОткладываетОчисткуИОтменяетПравкуСтаройКарточки(bool expired)
    {
        var cache = new XTranslationMessageCache(_root, new FixedClock(_now));
        var entry = cache.AddOrGet(Context(1), _now);
        string? freshPath = null;

        await entry.RunAsync(async () =>
        {
            using var files = new XTranslationFiles(entry);
            var image = await files.SaveImageAsync("original", 1, [1], "image/png");
            files.Commit();

            if (expired)
            {
                cache.CleanupExpired(_now.AddMinutes(10));
            }
            else
            {
                for (ulong id = 2; id <= XTranslationMessageCache.MaxEntries + 1; id++)
                {
                    cache.AddOrGet(Context(id), _now.AddSeconds(id));
                }
            }

            Assert.False(cache.IsCurrent(entry));
            Assert.True(File.Exists(image.FilePath));
            var fresh = cache.AddOrGet(Context(1), _now.AddMinutes(10));
            using var replacement = new XTranslationFiles(fresh);
            var newImage = await replacement.SaveImageAsync("original", 1, [2], "image/png");
            freshPath = newImage.FilePath;
            replacement.Commit();

            var result = await new XTranslationRenderer(cache).RenderAsync(entry, files, true, "Перевод");
            Assert.Equal(XTranslationResult.Expired, result);
            Assert.False(entry.IsTranslated);
        });

        Assert.False(Directory.Exists(entry.DirectoryPath));
        Assert.True(File.Exists(freshPath));
    }

    [Fact]
    public async Task X_БезВложенийDiscordЗагружаютсяТолькоОтправленныеФайлы()
    {
        var cache = new XTranslationMessageCache(_root, new FixedClock(_now));
        var context = Context(1, media: [Photo(1), Photo(2), Photo(3)]) with
        {
            FileNames = ["2.jpg", "3.jpg"],
            UploadedMedia = [Photo(2), Photo(3)],
            UploadLimit = 5
        };
        var entry = cache.AddOrGet(context, _now);
        using var files = new XTranslationFiles(entry);
        var requests = new List<(string, ulong)>();
        var originals = await XTranslationImages.DownloadOriginalAttachmentsAsync(entry, files, (url, budget) =>
        {
            requests.Add((url, budget));
            return Task.FromResult<MediaDownload?>(new(new MemoryStream([1, 2]), 2));
        });
        Assert.Equal([(Photo(2).Url, 5UL), (Photo(3).Url, 3UL)], requests);
        Assert.Equal(["x-original-1.jpg", "x-original-2.jpg"], originals!.Select(image => image.FileName));
    }

    [Fact]
    public async Task X_НедоступноеВложениеНеТеряетПереводПодписи()
    {
        var cache = new XTranslationMessageCache(_root, new FixedClock(_now));
        var entry = cache.AddOrGet(Context(1, "크리스마스 컨텐츠 추천", [Photo(1)]) with { FileNames = ["1.jpg"] }, _now);
        var renderer = new XTranslationRenderer(cache);
        await XTranslationHandler.ProcessReactionAsync(cache, entry, XTranslationKind.Text, new Emoji("🌐"), 7,
            files => renderer.RenderCaptionAsync(entry, files, "Что посмотреть на Рождество"));
        var proxy = (MessageProxy)(object)entry.Context.Message;
        Assert.Contains("Что посмотреть на Рождество", Assert.Single(proxy.Replies).Description);
        Assert.False(entry.IsTranslated);
        Assert.False(entry.HasTranslation);
        Assert.DoesNotContain("🔄", proxy.AddedReactions);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static PostMediaHandler.PostSentMessage Context(
        ulong id,
        string caption = "Текст",
        IReadOnlyList<SocialMedia>? media = null)
    {
        var message = DispatchProxy.Create<IUserMessage, MessageProxy>();
        var proxy = (MessageProxy)(object)message;
        proxy.Id = id;
        proxy.Author = DispatchProxy.Create<IUser, MessageProxy>();
        ((MessageProxy)(object)proxy.Author).Id = 42;
        var post = new SocialPost("Автор", "@author", caption, media ?? [], null);
        var style = new PostMediaHandler.PostStyle(
            default,
            "x",
            () => "X",
            () => null,
            (_, _) => string.Empty);

        return new PostMediaHandler.PostSentMessage(
            message,
            post,
            $"https://x.com/author/status/{id}",
            [],
            [],
            style,
            null,
            post.Media.Count > 0);
    }

    private static SocialMedia Photo(int index) =>
        new($"https://pbs.twimg.com/media/{index}.jpg", IsVideo: false, ThumbnailUrl: null);

    private static List<string> AddedReactions(XTranslationMessage entry) =>
        ((MessageProxy)(object)entry.Context.Message).AddedReactions;

    public class MessageProxy : DispatchProxy
    {
        public ulong Id { get; set; }

        public IUser? Author { get; set; }
        public IReadOnlyCollection<IEmbed> Embeds { get; set; } = [];

        public List<string> AddedReactions { get; } = [];
        public List<Embed> Replies { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_Id":
                    return Id;
                case "get_Author":
                    return Author;
                case "get_Embeds":
                    return Embeds;
                case "get_Components":
                    return Array.Empty<IMessageComponent>();
                case "get_Attachments":
                    return Array.Empty<IAttachment>();
                case "get_Channel":
                    var channel = DispatchProxy.Create<IMessageChannel, MessageProxy>();
                    ((MessageProxy)(object)channel).Replies = Replies;
                    return channel;
                case nameof(IMessageChannel.SendMessageAsync):
                    Replies.AddRange(args!.OfType<Embed>());
                    return Task.FromResult<IUserMessage?>(null);
            }

            if (targetMethod?.Name == nameof(IUserMessage.AddReactionAsync) &&
                args?.FirstOrDefault() is IEmote emote)
            {
                AddedReactions.Add(emote.Name);
                return Task.CompletedTask;
            }

            if (targetMethod?.ReturnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            return targetMethod?.ReturnType.IsValueType == true
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }
}
