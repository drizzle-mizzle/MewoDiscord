using MewoDiscord.Actions;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;

namespace MewoDiscord.Tests.Media;

[Collection("media-workspace")]
[Trait("Category", "Offline")]
public sealed class MediaWorkspaceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mewo-test-");

    private static readonly ProcessRunner.ProcessResult _success = new(0, "", "", false);

    [Fact]
    public async Task Media_ПослеКадрированияМодельПолучаетПоследнийРезультат()
    {
        using var workspace = await AcquireAsync();
        var info = new FfmpegRunner.MediaInfo(20, 10, 0.04, new FfmpegRunner.VideoStreamInfo("png", 20, 10, 25, 0));
        var original = new ConvertMedia.LocalMedia(workspace.PathFor("orig.png"), "orig.png", info);
        var cropped = new ConvertMedia.LocalMedia(workspace.PathFor("crop.png"), "crop.png", info);
        await File.WriteAllBytesAsync(original.Path, [1]);
        await File.WriteAllBytesAsync(cropped.Path, [2, 3]);

        var (FileName, Image, Error) = await ConvertMedia.PrepareForModelAsync(workspace, original, 111, 222, id =>
        {
            Assert.Equal(222ul, id);
            return Task.FromResult<(ConvertMedia.LocalMedia?, string?)>((cropped, null));
        });

        Assert.Null(Error);
        Assert.Equal(cropped.FileName, FileName);
        Assert.Equal(new byte[] { 2, 3 }, Image);

        var direct = await ConvertMedia.PrepareForModelAsync(workspace, original, 111, 111, _ => throw new InvalidOperationException());

        Assert.Equal(original.FileName, direct.FileName);
        Assert.Equal(new byte[] { 1 }, direct.Image);
    }

    [Fact]
    public async Task Media_УдалённыйРезультатНельзяПодменитьОригиналом()
    {
        using var workspace = await AcquireAsync();
        var original = new ConvertMedia.LocalMedia(workspace.PathFor("orig.png"), "orig.png", new FfmpegRunner.MediaInfo(20, 10, 0));
        var (FileName, Image, Error) = await ConvertMedia.PrepareForModelAsync(
            workspace, original, 111, 222, _ => Task.FromResult<(ConvertMedia.LocalMedia?, string?)>((null, BotMessages.MediaSourceGone())));

        Assert.Null(Image);
        Assert.Equal(BotMessages.MediaSourceGone(), Error);
    }

    [Fact]
    public async Task Media_УборкаУдаляетТолькоЗаброшенныеОперации()
    {
        var foreign = _root.CreateSubdirectory("photos");
        var file = Path.Combine(foreign.FullName, "photo.png");
        File.WriteAllBytes(file, [1]);
        var legacy = _root.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var jobs = _root.CreateSubdirectory(".mewo-jobs");
        var unmarked = jobs.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var named = jobs.CreateSubdirectory("backup");
        File.WriteAllText(Path.Combine(named.FullName, ".mewo-owner"), "");
        var abandoned = jobs.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        File.WriteAllText(Path.Combine(abandoned.FullName, ".mewo-owner"), "");
        File.WriteAllBytes(Path.Combine(abandoned.FullName, "partial.mp4"), [2]);

        using var workspace = await AcquireAsync();
        Assert.False(Directory.Exists(abandoned.FullName));
        Assert.True(File.Exists(file));
        Assert.True(Directory.Exists(legacy.FullName));
        Assert.True(Directory.Exists(unmarked.FullName));
        Assert.True(Directory.Exists(named.FullName));
    }

    [Fact]
    public async Task Media_ОткрытыйМаркерСохраняетАктивнуюОперациюДругогоПроцесса()
    {
        var jobs = _root.CreateSubdirectory(".mewo-jobs");
        var active = jobs.CreateSubdirectory(Guid.NewGuid().ToString("N"));

        using (File.Open(Path.Combine(active.FullName, ".mewo-owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var first = await AcquireAsync())
        {
            Assert.True(Directory.Exists(active.FullName));
            Assert.True(Directory.Exists(first.FullPath));
        }

        using var second = await AcquireAsync();
        Assert.False(Directory.Exists(active.FullName));
    }

    [Fact]
    public async Task Media_РабочийКаталогОчищаетсяИСлотОсвобождаетсяОдинРаз()
    {
        using var first = await AcquireAsync();
        File.WriteAllBytes(first.PathFor("clip.mp4"), [1, 2]);
        first.Dispose();
        Assert.False(Directory.Exists(first.FullPath));

        using var second = await AcquireAsync();
        first.Dispose();
        Assert.Null(await MediaWorkspace.TryAcquireAsync(TimeSpan.Zero, "проверка", _root.FullName, 10));
        Assert.True(Directory.Exists(second.FullPath));
    }

    [Fact]
    public async Task Media_СсылкаНаЧужойКаталогНеСчитаетсяЗаданием()
    {
        var jobs = _root.CreateSubdirectory(".mewo-jobs");
        var foreign = _root.CreateSubdirectory("photos");
        var file = Path.Combine(foreign.FullName, ".mewo-owner");
        File.WriteAllText(file, "");
        var link = Path.Combine(jobs.FullName, Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateSymbolicLink(link, foreign.FullName);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() &&
            (ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070522)))
        {
            // На Windows создание ссылок может требовать права SeCreateSymbolicLinkPrivilege.
            return;
        }

        using var workspace = await AcquireAsync();
        Assert.True(Directory.Exists(link));
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(12, 100, 8)]
    [InlineData(100, 12, 12)]
    public async Task Media_FfmpegУчитываетИсходникПромежуточныйФайлИРезерв(long budget, long free, long expected)
    {
        using var workspace = await AcquireAsync(budget, () => MediaWorkspace.ReserveBytes + free);
        File.WriteAllBytes(workspace.PathFor("source.mp4"), [1, 2, 3]);
        File.WriteAllBytes(workspace.PathFor("pass.mp4"), [4]);
        var path = workspace.PathFor("out.mp4");
        IReadOnlyList<string>? arguments = null;
        var result = await FfmpegRunner.ExecuteAsync(workspace, ["-y", path], path, "clip.mp4", "mp4", (args, _) =>
        {
            arguments = args;
            File.WriteAllBytes(path, [5]);
            return Task.FromResult(_success);
        });

        Assert.Equal(path, result.FilePath);
        Assert.Equal(["-y", "-fs", expected.ToString(), path], arguments);
        Assert.Equal(5, workspace.Measure()?.UsedBytes);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    public async Task Media_FfmpegНеЗапускаетсяБезМеста(long budget, long free)
    {
        using var workspace = await AcquireAsync(budget, () => MediaWorkspace.ReserveBytes + free);
        var path = workspace.PathFor("out.mp4");
        var started = false;
        var result = await FfmpegRunner.ExecuteAsync(workspace, [path], path, "clip.mp4", "mp4", (_, _) =>
        {
            started = true;
            return Task.FromResult(_success);
        });

        Assert.False(started);
        Assert.Null(result.FilePath);
        Assert.Equal(BotMessages.YoutubeNoRoom(), result.Error);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Media_НеполныйФайлНаГраницеБюджетаОтклоняетсяДажеПриУспехеFfmpeg(int length)
    {
        using var workspace = await AcquireAsync(4);
        var path = workspace.PathFor("out.mp4");
        var result = await FfmpegRunner.ExecuteAsync(workspace, [path], path, "clip.mp4", "mp4", (_, _) =>
        {
            File.WriteAllBytes(path, new byte[length]);
            return Task.FromResult(_success);
        });

        Assert.Null(result.FilePath);
        Assert.Equal(BotMessages.YoutubeNoRoom(), result.Error);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Media_СторожОстанавливаетКодированиеПриИсчерпанииРезерва()
    {
        var available = MediaWorkspace.ReserveBytes + 100;
        using var workspace = await AcquireAsync(100, () => available);
        var path = workspace.PathFor("out.mp4");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stopped = false;
        var result = await FfmpegRunner.ExecuteAsync(workspace, [path], path, "clip.mp4", "mp4", async (_, watch) =>
        {
            var guard = watch(timeout.Token);
            File.WriteAllBytes(path, [1]);
            available = MediaWorkspace.ReserveBytes;
            await guard;
            stopped = true;
            available += 100;
            return new ProcessRunner.ProcessResult(-1, "", "", true);
        });

        Assert.True(stopped);
        Assert.Null(result.FilePath);
        Assert.Equal(BotMessages.YoutubeNoRoom(), result.Error);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Media_НеизвестныйОстатокОстанавливаетКодирование()
    {
        using var workspace = await AcquireAsync(100, () => null);
        var path = workspace.PathFor("out.mp4");
        var result = await FfmpegRunner.ExecuteAsync(workspace, [path], path, "clip.mp4", "mp4",
            (_, _) => throw new InvalidOperationException());

        Assert.Null(result.FilePath);
        Assert.Equal(BotMessages.MediaDiskUnknown(), result.Error);
    }

    [Fact]
    public async Task Media_ТаймаутНеСчитаетсяНехваткойМеста()
    {
        using var workspace = await AcquireAsync();
        var path = workspace.PathFor("out.mp4");
        var result = await FfmpegRunner.ExecuteAsync(workspace, [path], path, "clip.mp4", "mp4", (_, _) =>
        {
            File.WriteAllBytes(path, [1]);
            return Task.FromResult(new ProcessRunner.ProcessResult(-1, "", "", true));
        });

        Assert.Null(result.FilePath);
        Assert.Equal(BotMessages.MediaEncodeTimeout(), result.Error);
        Assert.False(File.Exists(path));
    }

    private async Task<MediaWorkspace> AcquireAsync(long budget = 100, Func<long?>? freeSpace = null)
    {
        var workspace = await MediaWorkspace.TryAcquireAsync(
            TimeSpan.Zero, "проверка", _root.FullName, budget, freeSpace ?? (() => long.MaxValue));
        Assert.NotNull(workspace);
        return workspace;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
