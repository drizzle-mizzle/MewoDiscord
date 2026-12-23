namespace MewoDiscord.Media.Analysis;

internal record VideoWindow(double Start, double End, string? Region = null)
{
    internal const double MaxSeconds = 180;

    internal bool IsFrame => Start == End;

    internal bool ValidFor(double duration) =>
        Start >= 0 && Start < duration && End >= Start && End <= duration &&
        (IsFrame || End - Start >= 0.01) && End - Start <= MaxSeconds && (Region == null || IsFrame && Region is "tl" or "tr" or "bl" or "br");
}

internal record VideoSource(
    ulong MessageId, ulong AttachmentId, string FileName, bool Quoted,
    double Duration = 0, int Width = 0, int Height = 0,
    VideoWindow? Last = null, VideoWindow? AudioRange = null, AudioAnalysis? Audio = null);

internal record VideoContext(VideoSource[] Sources, int Active = 0, ulong Requester = 0, DateTimeOffset At = default,
    ulong Reply = 0, ulong[]? Channels = null);
