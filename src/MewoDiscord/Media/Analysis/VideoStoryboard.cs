using System.Globalization;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media.Analysis;

internal record VideoStoryboard(byte[] Image, string Description)
{
    internal static async Task<VideoStoryboard?> RenderAsync(
        MediaWorkspace workspace, string path, FfmpegRunner.MediaInfo info, VideoWindow window, bool overview)
    {
        if (!window.ValidFor(info.DurationSeconds))
        {
            return null;
        }

        var target = workspace.PathFor("view.jpg");
        var (filters, description) = Filters(window, info.Width < info.Height, overview);
        var result = await ProcessRunner.RunAsync(AppConfig.FfmpegPath,
            [
                "-nostdin", "-v", "error", "-y", "-threads", "2", "-filter_threads", "1",
                .. FfmpegRunner.LocalInputOptions,
                "-ss", Number(window.Start), "-i", path, "-map", "0:V:0", "-an", "-sn", "-dn",
                "-vf", filters, "-frames:v", "1", "-q:v", "3", "-threads", "1", target
            ], TimeSpan.FromSeconds(25));

        if (!result.Ok || new FileInfo(target) is not { Exists: true, Length: > 0 and <= 3 * 1024 * 1024 })
        {
            return null;
        }

        return new VideoStoryboard(await File.ReadAllBytesAsync(target), description);
    }

    internal static (string Filters, string Description) Filters(VideoWindow window, bool portrait, bool overview)
    {
        if (window.IsFrame)
        {
            var crop = window.Region == null ? "" :
                $"crop=iw/2:ih/2:{(window.Region[1] == 'l' ? "0" : "iw/2")}:{(window.Region[0] == 't' ? "0" : "ih/2")},";
            var size = portrait ? (720, 1280) : (1280, 720);
            return (crop + $"scale='min(iw,{size.Item1})':'min(ih,{size.Item2})':force_original_aspect_ratio=decrease:force_divisible_by=2",
                $"frame at {Time(window.Start)}, region {window.Region ?? "full"}");
        }

        var seconds = window.End - window.Start;
        var compact = overview && seconds <= 3;
        var columns = compact ? 3 : 4;
        var rows = compact ? 2 : 3;
        var width = overview ? 320 : 384;
        var height = overview ? 180 : 216;
        if (portrait)
        {
            (columns, rows) = (rows, columns);
            (width, height) = (height, width);
        }

        var count = columns * rows;
        // После fps временная база слишком груба для смещения начала диапазона.
        var filter = $"trim=duration={Number(seconds)},fps={Number(count / seconds)}:round=up:eof_action=pass," +
            $"scale={width}:{height}:force_original_aspect_ratio=decrease,setsar=1," +
            $"pad={width}:{height + 22}:(ow-iw)/2:({height}-ih)/2:black,settb=AVTB,setpts=PTS+{Number(window.Start)}/TB," +
            $"drawtext=fontcolor=white:fontsize=16:x=(w-text_w)/2:y={height + 2}:text='%{{pts\\:hms}}',tile={columns}x{rows}";
        return (filter, $"storyboard {columns}x{rows}, {Time(window.Start)}–{Time(window.End)}, approximate sample times");
    }

    internal static async Task<AudioAnalysis> AudioAsync(
        MediaWorkspace workspace, string path, VideoWindow range, string models, bool sounds)
    {
        var pcm = workspace.PathFor("audio.raw");
        try
        {
            var result = await ProcessRunner.RunAsync(AppConfig.FfmpegPath,
                [
                    "-nostdin", "-v", "error", "-y", "-threads", "2", .. FfmpegRunner.LocalInputOptions,
                    "-ss", Number(range.Start), "-i", path, "-t", Number(range.End - range.Start),
                    "-map", "0:a:0", "-vn", "-sn", "-dn", "-af", "aresample=async=1:first_pts=0",
                    "-ac", "1", "-ar", "16000", "-f", "f32le", "-fs", "12000000", pcm
                ], TimeSpan.FromSeconds(15));
            if (!result.Ok || !File.Exists(pcm))
            {
                return AudioAnalysis.Unavailable;
            }

            var audio = await AudioAnalysis.AnalyzeAsync(pcm, models, sounds);
            if (sounds && AppConfig.MediaSettings.RecognizeMusic)
            {
                try
                {
                    audio = audio with { Sample = await MusicSample.ExtractAsync(pcm, audio, range.Start) };
                }
                catch (Exception ex)
                {
                    BotLogger.Warning("Не удалось выделить фрагмент музыки ({ErrorType})", ex.GetType().Name);
                }
            }

            return audio with
            {
                Cues = [.. audio.Cues.Select(cue => cue with
                {
                    Start = cue.Start + range.Start,
                    End = Math.Min(range.End, cue.End + range.Start)
                })]
            };
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Анализ звука недоступен ({ErrorType})", ex.GetType().Name);
            return AudioAnalysis.Unavailable;
        }
        finally
        {
            MediaWorkspace.Delete(pcm);
        }
    }

    internal static string Time(double seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
