using MewoDiscord.Actions;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using MewoDiscord.Media;

namespace MewoDiscord.Tests.Media;

[Trait("Category", "Offline")]
[Collection("state-directory")]
public class MediaSessionTests
{
    [Fact]
    public void Media_ПланПереживаетСериализацию()
    {
        var plan = new FfmpegRunner.MediaPlan(
            "gif",
            Start: 2.5,
            End: 6,
            Crop: new FfmpegRunner.CropBox(192, 432, 1920, 1296),
            Width: 480,
            Fps: 15);

        var restored = MediaPlanParser.Parse(MediaPlanParser.Serialize(plan));

        Assert.Equal(plan, restored);
    }

    [Fact]
    public void Media_ПустойПланСериализуетсяВПустойОбъект()
    {
        var empty = new FfmpegRunner.MediaPlan();

        Assert.Equal("{}", MediaPlanParser.Serialize(empty));
        Assert.True(MediaPlanParser.Parse(MediaPlanParser.Serialize(empty))!.IsEmpty);

        var audio = new FfmpegRunner.MediaPlan(AudioOnly: true);
        Assert.True(MediaPlanParser.Parse(MediaPlanParser.Serialize(audio))!.AudioOnly);
    }

    [Fact]
    public void Media_ВСериализованномПланеНетТабуляцийИПереводовСтрок()
    {
        var nasty = new FfmpegRunner.MediaPlan("gif\tmp4\nwebm");
        var line = MediaPlanParser.Serialize(nasty);

        Assert.DoesNotContain('\t', line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
    }

    [Fact]
    public void Media_СтрокаСессииРазбираетсяОбратно()
    {
        var session = new MediaSession(
            AnchorMessageId: 111,
            ChannelId: 222,
            SourceMessageId: 333,
            Plan: """{"crop":{"x":192,"y":432,"w":1920,"h":1296}}""",
            UpdatedAt: new DateTimeOffset(2026, 8, 23, 16, 21, 34, TimeSpan.Zero));

        var restored = MediaSessionStore.Parse(MediaSessionStore.Format(session));

        Assert.NotNull(restored);
        Assert.Equal(session.AnchorMessageId, restored.AnchorMessageId);
        Assert.Equal(session.ChannelId, restored.ChannelId);
        Assert.Equal(session.SourceMessageId, restored.SourceMessageId);
        Assert.Equal(session.Plan, restored.Plan);
        Assert.Equal(session.UpdatedAt, restored.UpdatedAt);
    }

    [Fact]
    public void Media_ПослеПерезапускаРезультатыТойЖеСерииИсключаютсяИзПродолжения()
    {
        var originalState = AppConfig.StateDirectory;
        var state = Directory.CreateTempSubdirectory();
        try
        {
            AppConfig.StateDirectory = state.FullName;
            File.WriteAllText(Path.Combine(state.FullName, "media_sessions.txt"), "10\t20\t30\t0\t{\"format\":\"gif\"}\n");
            MediaSessionStore.Load();
            var oldResult = MediaSessionStore.FindByAnchor(10)!;
            Assert.Equal(0UL, oldResult.SourceFileId);
            Assert.Equal(new ulong[] { 70 }, MediaSessionStore.CompletedFiles(oldResult, 70));

            MediaSessionStore.Remember(11, 20, 30, """{"format":"gif"}""", sourceFileIds: [72, 73], batchId: oldResult.GroupId);
            MediaSessionStore.Remember(12, 20, 30, """{"format":"gif"}""", sourceFileIds: [71], batchId: 12);
            MediaSessionStore.Load();

            var result = MediaSessionStore.FindByAnchor(11)!;
            Assert.Equal(72UL, result.SourceFileId);
            Assert.Equal([72, 73], result.SourceFileIds);
            Assert.Equal(10UL, result.GroupId);
            Assert.Equal(new ulong[] { 70, 72, 73 }, MediaSessionStore.CompletedFiles(result, 70).Order());
        }
        finally
        {
            AppConfig.StateDirectory = originalState;
            MediaSessionStore.Load();
            state.Delete(recursive: true);
        }
    }

    [Fact]
    public void Media_ПрежняяОдиночнаяЗаписьЧитаетсяКакСписокИзОдногоФайла()
    {
        var session = MediaSessionStore.Parse("10\t20\t30\t0\t{}\t72\t4");

        Assert.NotNull(session);
        Assert.Equal(72UL, Assert.Single(session.SourceFileIds!));
        Assert.Equal(4UL, session.GroupId);
    }

    [Fact]
    public void Media_ДесятьНебольшихФайловПомещаютсяВОдноСообщение()
    {
        var file = new ConvertMedia.ConvertedFile("result.gif", "result.gif", 2 * 1024 * 1024, 1, 1, 0);
        var pending = new List<ConvertMedia.ConvertedFile>();
        for (var index = 0; index < 10; index++)
        {
            Assert.True(ConvertMedia.FitsUpload(pending, file));
            pending.Add(file);
        }

        Assert.False(ConvertMedia.FitsUpload(pending, file));
    }

    [Fact]
    public void Media_СовокупныйРазмерФайловОграниченДажеЕслиКаждыйФайлПомещается()
    {
        var first = new ConvertMedia.ConvertedFile("first.gif", "first.gif", 20 * 1024 * 1024, 1, 1, 0);
        var second = first with { Bytes = DiscordLimits.MessageFileBudget - first.Bytes, Number = 2 };

        Assert.True(ConvertMedia.FitsUpload([first], second));
        Assert.False(ConvertMedia.FitsUpload([first], second with { Bytes = second.Bytes + 1 }));
    }

    [Fact]
    public void Media_НекорректнаяДатаНеМешаетЗагрузитьОстальныеСессии()
    {
        var first = new MediaSession(1, 2, 3, "{}", DateTimeOffset.MinValue);
        var last = new MediaSession(4, 5, 6, "{}", DateTimeOffset.MaxValue);
        var sessions = MediaSessionStore.ReadSessions([
            MediaSessionStore.Format(first),
            "7\t8\t9\t-1\t{}",
            "10\t11\t12\t9223372036854775807\t{}",
            MediaSessionStore.Format(last)
        ]);

        Assert.Equal([first, last], sessions);
    }

    [Fact]
    public void Media_ФотоСТелефонаСчитаетсяНеподвижнойКартинкой()
    {
        var photo = FfmpegRunner.ParseProbe("""
            {"streams":[{"codec_type":"video","codec_name":"mjpeg","width":3072,"height":4096,
                         "avg_frame_rate":"25/1"}],
             "format":{"duration":"0.040000","format_name":"image2","size":"7800000"}}
            """);

        Assert.NotNull(photo);
        Assert.True(ConvertMedia.IsStillImage(photo));
    }

    [Fact]
    public void Media_ВидеоИГифкаМоделиНеОтдаются()
    {
        var clip = new FfmpegRunner.MediaInfo(
            640,
            360,
            12,
            VideoCodec: "h264");

        Assert.False(ConvertMedia.IsStillImage(clip));

        var audio = new FfmpegRunner.MediaInfo(
            0,
            0,
            120,
            AudioCodec: "aac");

        Assert.False(ConvertMedia.IsStillImage(audio));
    }

    [Fact]
    public void Media_БитаяСтрокаСессииПропускается()
    {
        Assert.Null(MediaSessionStore.Parse(string.Empty));
        Assert.Null(MediaSessionStore.Parse("111\t222\t333"));
        Assert.Null(MediaSessionStore.Parse("не число\t222\t333\t0\t{}"));
    }
}
