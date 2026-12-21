namespace MewoDiscord.Media;

public static class MediaShrink
{
    internal const int MaxAttempts = 3;

    private const double TargetBitsPerPixel = 0.06;

    private const double MinBitsPerPixel = 0.03;

    private const long MinVideoBitrateBps = 120_000;

    private const int MaxShrinkFps = 30;

    private const double Undershoot = 0.97;

    private static readonly int[] _heightLadder = [1080, 720, 576, 480, 360, 240];

    private static readonly long[] _audioLadder = [128_000, 96_000, 64_000, 48_000, 32_000];

    internal const int MinGifWidth = 240;

    internal const int MinGifFps = 8;

    private static readonly int[] _colorLadder = [64, 32];

    public enum ShrinkKind
    {
        Video,
        Gif,
        Audio
    }

    public static FfmpegRunner.EncodeSettings? Plan(
        ShrinkKind kind,
        FfmpegRunner.MediaInfo info,
        double outputSeconds,
        long targetBytes,
        long currentBytes) => kind switch
        {
            ShrinkKind.Video => PlanVideo(info, outputSeconds, targetBytes),
            ShrinkKind.Audio => PlanAudio(outputSeconds, targetBytes),
            ShrinkKind.Gif => StepGif(CurrentGif(info), currentBytes, targetBytes),
            _ => null
        };

    public static FfmpegRunner.EncodeSettings? Correct(
        ShrinkKind kind,
        FfmpegRunner.EncodeSettings previous,
        long actualBytes,
        long targetBytes,
        FfmpegRunner.MediaInfo info) => kind switch
        {
            ShrinkKind.Video => CorrectVideo(previous, actualBytes, targetBytes, info),
            ShrinkKind.Audio => CorrectAudio(previous, actualBytes, targetBytes),
            ShrinkKind.Gif => StepGif(previous, actualBytes, targetBytes),
            _ => null
        };

    // Оцениваем достижимость целевого размера до скачивания.
    public static bool CanFitVideo(double outputSeconds, long targetBytes) =>
        PlanVideo(new FfmpegRunner.MediaInfo(0, 0, outputSeconds), outputSeconds, targetBytes) != null;

    internal static FfmpegRunner.EncodeSettings? PlanVideo(
        FfmpegRunner.MediaInfo info,
        double outputSeconds,
        long targetBytes)
    {
        if (outputSeconds <= 0 || targetBytes <= 0)
        {
            return null;
        }

        var totalBps = (long)(targetBytes * 8 / outputSeconds);
        var audioBps = ChooseVideoAudio(totalBps);

        // Оставляем место под заголовки контейнера.
        var videoBps = (long)((totalBps - audioBps) * Undershoot);

        return Compose(videoBps, audioBps, info);
    }

    internal static FfmpegRunner.EncodeSettings? CorrectVideo(
        FfmpegRunner.EncodeSettings previous,
        long actualBytes,
        long targetBytes,
        FfmpegRunner.MediaInfo info)
    {
        if (actualBytes <= 0)
        {
            return null;
        }

        // Ограничиваем падение битрейта при большом числе ключевых кадров.
        var ratio = Math.Clamp((double)targetBytes / actualBytes, 0.5, 1.0);
        var videoBps = (long)(previous.VideoBitrateBps * ratio * Undershoot);
        var audioBps = ChooseVideoAudio(videoBps + previous.AudioBitrateBps);

        return Compose(videoBps, audioBps, info);
    }

    private static FfmpegRunner.EncodeSettings? Compose(long videoBps, long audioBps, FfmpegRunner.MediaInfo info)
    {
        if (videoBps < MinVideoBitrateBps)
        {
            return null;
        }

        var sourceFps = info.Video?.Fps ?? 0;
        var fps = sourceFps > 0 ? (int)Math.Round(Math.Min(sourceFps, MaxShrinkFps)) : MaxShrinkFps;
        fps = Math.Max(fps, 1);

        var applicable = _heightLadder.Where(height => info.Height <= 0 || height <= info.Height).ToList();

        if (applicable.Count == 0)
        {
            applicable = [Math.Max(info.Height, 1)];
        }

        var channels = audioBps >= 64_000 ? 2 : 1;

        foreach (var height in applicable)
        {
            var (width, fitted) = FitSize(info, height);

            if (Density(videoBps, width, fitted, fps) >= TargetBitsPerPixel)
            {
                return new FfmpegRunner.EncodeSettings(videoBps, audioBps, width, fitted, fps, Channels: channels);
            }
        }

        var lowest = applicable[^1];
        var (lowestWidth, lowestHeight) = FitSize(info, lowest);

        return Density(videoBps, lowestWidth, lowestHeight, fps) >= MinBitsPerPixel
            ? new FfmpegRunner.EncodeSettings(videoBps, audioBps, lowestWidth, lowestHeight, fps, Channels: channels)
            : null;
    }

    private static double Density(long videoBps, int width, int height, int fps) =>
        width <= 0 || height <= 0 || fps <= 0 ? 0 : (double)videoBps / ((long)width * height * fps);

    private static (int Width, int Height) FitSize(FfmpegRunner.MediaInfo info, int targetHeight)
    {
        var height = Even(info.Height > 0 ? Math.Min(targetHeight, info.Height) : targetHeight);

        if (info.Width <= 0 || info.Height <= 0)
        {
            return (Even(height * 16 / 9), height);
        }

        var width = Even((int)Math.Round((double)info.Width * height / info.Height));

        return (width, height);
    }

    private static int Even(int value) => Math.Max(value - (value % 2), 2);

    private static long ChooseVideoAudio(long totalBps) => totalBps switch
    {
        > 1_000_000 => 128_000,
        > 500_000 => 96_000,
        > 250_000 => 64_000,
        _ => 48_000
    };

    internal static FfmpegRunner.EncodeSettings? PlanAudio(double outputSeconds, long targetBytes)
    {
        if (outputSeconds <= 0 || targetBytes <= 0)
        {
            return null;
        }

        var available = (long)(targetBytes * 8 / outputSeconds * Undershoot);

        return Snap(available);
    }

    private static FfmpegRunner.EncodeSettings? CorrectAudio(
        FfmpegRunner.EncodeSettings previous,
        long actualBytes,
        long targetBytes)
    {
        if (actualBytes <= 0)
        {
            return null;
        }

        var ratio = Math.Clamp((double)targetBytes / actualBytes, 0.5, 1.0);
        var wanted = (long)(previous.AudioBitrateBps * ratio * Undershoot);

        // С прежним битрейтом повторное кодирование даст тот же размер.
        return Snap(Math.Min(wanted, previous.AudioBitrateBps - 1));
    }

    private static FfmpegRunner.EncodeSettings? Snap(long bitrateBps)
    {
        foreach (var rung in _audioLadder)
        {
            if (rung <= bitrateBps)
            {
                return new FfmpegRunner.EncodeSettings(
                    AudioBitrateBps: rung,
                    Channels: rung >= 64_000 ? 2 : 1);
            }
        }

        return null;
    }

    private static FfmpegRunner.EncodeSettings CurrentGif(FfmpegRunner.MediaInfo info)
    {
        var width = info.Width > 0 ? Math.Min(info.Width, FfmpegRunner.MaxGifWidth) : FfmpegRunner.MaxGifWidth;
        var sourceFps = info.Video?.Fps ?? 0;
        var fps = sourceFps > 0 ? (int)Math.Round(Math.Min(sourceFps, FfmpegRunner.MaxGifFps)) : FfmpegRunner.MaxGifFps;

        return new FfmpegRunner.EncodeSettings(Width: width, Fps: Math.Max(fps, 1));
    }

    private static FfmpegRunner.EncodeSettings? StepGif(
        FfmpegRunner.EncodeSettings previous,
        long actualBytes,
        long targetBytes)
    {
        if (actualBytes <= 0 || previous.Fps <= 0 || previous.Width <= 0)
        {
            return null;
        }

        var ratio = Math.Clamp((double)targetBytes / actualBytes, 0.1, 0.95);

        var fps = Math.Max(MinGifFps, (int)Math.Round(previous.Fps * ratio));
        var remaining = ratio / ((double)fps / previous.Fps);

        var colors = previous.Colors;

        if (remaining < 1)
        {
            var next = _colorLadder.FirstOrDefault(rung => colors == 0 || rung < colors);

            if (next != 0)
            {
                colors = next;

                remaining /= 0.75;
            }
        }

        // Снижаем ширину в последнюю очередь, чтобы сохранить детали.
        var width = previous.Width;

        if (remaining < 1)
        {
            width = (int)Math.Round(width * Math.Sqrt(remaining));
        }

        width = Even(width);

        if (width < MinGifWidth || fps < MinGifFps)
        {
            return null;
        }

        if (width == previous.Width && fps == previous.Fps && colors == previous.Colors)
        {
            return null;
        }

        return new FfmpegRunner.EncodeSettings(Width: width, Fps: fps, Colors: colors);
    }
}
