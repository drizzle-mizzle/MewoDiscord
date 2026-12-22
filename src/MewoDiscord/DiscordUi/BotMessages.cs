using MewoDiscord.Infrastructure;
using MewoDiscord.Voice;

namespace MewoDiscord.DiscordUi;

public static class BotMessages
{
    public static string DossierTitle() => Format(nameof(DossierTitle));
    public static string DossierList() => Format(nameof(DossierList));
    public static string DossierBack() => Format(nameof(DossierBack));
    public static string DossierNext() => Format(nameof(DossierNext));
    public static string DossierAll() => Format(nameof(DossierAll));
    public static string DossierNotes() => Format(nameof(DossierNotes));
    public static string DossierMembership() => Format(nameof(DossierMembership));
    public static string DossierModeration() => Format(nameof(DossierModeration));
    public static string DossierEmpty() => Format(nameof(DossierEmpty));
    public static string DossierUnavailable() => Format(nameof(DossierUnavailable));
    public static string DossierFirst() => Format(nameof(DossierFirst));
    public static string DossierPartial() => Format(nameof(DossierPartial));
    public static string DossierReasonMissing() => Format(nameof(DossierReasonMissing));
    public static string DossierReasonUnknown() => Format(nameof(DossierReasonUnknown));
    public static string DossierActions() => Format(nameof(DossierActions));
    public static string DossierForget() => Format(nameof(DossierForget));
    public static string DossierRemove() => Format(nameof(DossierRemove));
    public static string DossierConfirm() => Format(nameof(DossierConfirm));
    public static string DossierRemoved() => Format(nameof(DossierRemoved));
    public static string NoteCheck() => Format(nameof(NoteCheck));
    public static string NoteWarning() => Format(nameof(NoteWarning));
    public static string NoteSave() => Format(nameof(NoteSave));
    public static string NoteCancel() => Format(nameof(NoteCancel));
    public static string NoteCancelled() => Format(nameof(NoteCancelled));
    public static string NoteSaved() => Format(nameof(NoteSaved));
    public static string NoteFailed() => Format(nameof(NoteFailed));
    public static string NotePending() => Format(nameof(NotePending));

    public static string VoiceSessionDuration(string timer) =>
        Format(nameof(VoiceSessionDuration), ("{timer}", timer));

    public static string VoiceConversationStarted() =>
        Format(nameof(VoiceConversationStarted));

    public static string VoiceConversationEnded(string channel) =>
        Format(nameof(VoiceConversationEnded), ("{channel}", channel));

    public static string VoiceUserJoined(string user, string channel) =>
        Format(nameof(VoiceUserJoined), ("{user}", user), ("{channel}", channel));

    public static string VoiceUserLeft(string user, string channel) =>
        Format(nameof(VoiceUserLeft), ("{user}", user), ("{channel}", channel));

    public static string VoiceUserKicked(string bot, string user) =>
        Format(nameof(VoiceUserKicked), ("{bot}", bot), ("{user}", user));

    public static string VoiceUserMuted(string user) =>
        Format(nameof(VoiceUserMuted), ("{user}", user));

    public static string VoiceUserUnmuted(string user) =>
        Format(nameof(VoiceUserUnmuted), ("{user}", user));

    public static string VoiceUserServerMuted(string user) =>
        Format(nameof(VoiceUserServerMuted), ("{user}", user));

    public static string VoiceUserServerUnmuted(string user) =>
        Format(nameof(VoiceUserServerUnmuted), ("{user}", user));

    public static string VoiceUserDeafened(string user) =>
        Format(nameof(VoiceUserDeafened), ("{user}", user));

    public static string VoiceUserUndeafened(string user) =>
        Format(nameof(VoiceUserUndeafened), ("{user}", user));

    public static string VoiceUserServerDeafened(string user) =>
        Format(nameof(VoiceUserServerDeafened), ("{user}", user));

    public static string VoiceUserServerUndeafened(string user) =>
        Format(nameof(VoiceUserServerUndeafened), ("{user}", user));

    public static string VoiceUserStartedStream(string user) =>
        Format(nameof(VoiceUserStartedStream), ("{user}", user));

    public static string VoiceUserStoppedStream(string user) =>
        Format(nameof(VoiceUserStoppedStream), ("{user}", user));

    // Те же события для общего чата: там нет ни треда, ни таймера сессии — зато нужен канал

    public static string VoiceCommonWithLink(string text, string link) =>
        Format(nameof(VoiceCommonWithLink), ("{text}", text), ("{link}", link));

    public static string VoiceConversationStartedCommon(string user, string channel) =>
        Format(nameof(VoiceConversationStartedCommon), ("{user}", user), ("{channel}", channel));

    public static string VoiceConversationEndedCommon(string channel) =>
        Format(nameof(VoiceConversationEndedCommon), ("{channel}", channel));

    public static string VoiceAloneCheck(string user, int seconds) =>
        Format(nameof(VoiceAloneCheck), ("{user}", user), ("{seconds}", seconds.ToString()));

    public static string VoiceAloneButton() =>
        Format(nameof(VoiceAloneButton));

    public static string VoiceAloneConfirmed(string user) =>
        Format(nameof(VoiceAloneConfirmed), ("{user}", user));

    public static string VoiceAloneNoAnswer(string user) =>
        Format(nameof(VoiceAloneNoAnswer), ("{user}", user));

    public static string VoiceAloneNotYours() =>
        Format(nameof(VoiceAloneNotYours));

    public static string VoiceAloneStale() =>
        Format(nameof(VoiceAloneStale));

    public static string VoiceChannelRenamed(string oldName, string newName) =>
        Format(nameof(VoiceChannelRenamed), ("{oldName}", oldName), ("{newName}", newName));

    public static string ReinstallDone(string global, string guild, string registered) =>
        Format(nameof(ReinstallDone), ("{global}", global), ("{guild}", guild), ("{registered}", registered));

    public static string SayDone() =>
        Format(nameof(SayDone));

    public static string HelpText() =>
        Format(nameof(HelpText));

    public static string HelpTextChatGpt() =>
        Format(nameof(HelpTextChatGpt));

    public static string HelpTranslation() => Format(nameof(HelpTranslation));
    public static string HelpHistory() => Format(nameof(HelpHistory));
    public static string HelpMedia() => Format(nameof(HelpMedia));
    public static string HelpVideo() => Format(nameof(HelpVideo));
    public static string HelpImages() => Format(nameof(HelpImages));
    public static string HelpRecords() => Format(nameof(HelpRecords));
    public static string HelpNote() => Format(nameof(HelpNote));
    public static string HelpAdmin() => Format(nameof(HelpAdmin));
    public static string HelpAdminChat() => Format(nameof(HelpAdminChat));
    public static string HelpAdminRecords() => Format(nameof(HelpAdminRecords));

    public static string PurgeDone(int count) =>
        Format(nameof(PurgeDone), ("{count}", count.ToString()));

    public static string PurgeTooOld(int count) =>
        Format(nameof(PurgeTooOld), ("{count}", count.ToString()));

    public static string PurgeNoPermission() =>
        Format(nameof(PurgeNoPermission));

    public static string PurgeScanned(int count) =>
        Format(nameof(PurgeScanned), ("{count}", count.ToString()));

    public static string PurgeScanStopped(int found, int requested) =>
        Format(nameof(PurgeScanStopped), ("{found}", found.ToString()), ("{requested}", requested.ToString()));

    public static string PurgeScanLimit(int found, int requested, int scanned) =>
        Format(nameof(PurgeScanLimit), ("{found}", found.ToString()), ("{requested}", requested.ToString()), ("{scanned}", scanned.ToString()));

    public static string PurgeFailed() =>
        Format(nameof(PurgeFailed));

    public static string PurgePartial(int deleted, int selected) =>
        Format(nameof(PurgePartial), ("{deleted}", deleted.ToString()), ("{selected}", selected.ToString()));

    public static string PurgeReadFailed() =>
        Format(nameof(PurgeReadFailed));

    public static string PurgeBadTimeZone() =>
        Format(nameof(PurgeBadTimeZone));

    public static string PurgeInvalidLocalTime() =>
        Format(nameof(PurgeInvalidLocalTime));

    public static string PurgeBadPeriod() =>
        Format(nameof(PurgeBadPeriod));

    public static string PurgePeriodClamped() =>
        Format(nameof(PurgePeriodClamped));

    public static string PurgeNotTextChannel() =>
        Format(nameof(PurgeNotTextChannel));

    public static string PurgeBadDateFormat() =>
        Format(nameof(PurgeBadDateFormat));

    public static string SetTemperature(string value) =>
        Format(nameof(SetTemperature), ("{value}", value));

    public static string TelegramPreviewFailed(string url) =>
        Format(nameof(TelegramPreviewFailed), ("{url}", url));

    public static string TelegramFooter() =>
        Format(nameof(TelegramFooter));

    public static string TelegramTooBig(string size, string url) =>
        Format(nameof(TelegramTooBig), ("{size}", size), ("{url}", url));

    public static string XFooter() =>
        Format(nameof(XFooter));

    public static string XPreviewFailed(string url) =>
        Format(nameof(XPreviewFailed), ("{url}", url));

    public static string XTooBig(string size, string url) =>
        Format(nameof(XTooBig), ("{size}", size), ("{url}", url));

    public static string XTranslationNoText() =>
        Format(nameof(XTranslationNoText));

    public static string XTranslationTooBig() =>
        Format(nameof(XTranslationTooBig));

    public static string XTranslationFailed() =>
        Format(nameof(XTranslationFailed));

    public static string XTranslationTranslatedNote() =>
        Format(nameof(XTranslationTranslatedNote));

    public static string YoutubePreviewTitle(string title) =>
        Format(nameof(YoutubePreviewTitle), ("{title}", title));

    public static string YoutubePreviewVotes(string likes, string dislikes) =>
        Format(nameof(YoutubePreviewVotes), ("{likes}", likes), ("{dislikes}", dislikes));

    public static string YoutubePreviewViews(long count, string views) =>
        Format(PluralKey(nameof(YoutubePreviewViews), count), ("{views}", views));

    public static string YoutubeFooter() =>
        Format(nameof(YoutubeFooter));

    public static string ChatGptLoginInstructions(string url) =>
        Format(nameof(ChatGptLoginInstructions), ("{url}", url));

    public static string ChatGptLoginStartFailed() =>
        Format(nameof(ChatGptLoginStartFailed));

    public static string ChatGptLoginDone() =>
        Format(nameof(ChatGptLoginDone));

    public static string ChatGptLoginFailed(string error) =>
        Format(nameof(ChatGptLoginFailed), ("{error}", error));

    public static string ChatGptStatusEmpty() =>
        Format(nameof(ChatGptStatusEmpty));

    public static string ChatGptStatusHeader(string count) =>
        Format(nameof(ChatGptStatusHeader), ("{count}", count));

    public static string ChatGptStatusUnavailable() =>
        Format(nameof(ChatGptStatusUnavailable));

    public static string ChatGptSessionNew() =>
        Format(nameof(ChatGptSessionNew));

    public static string ChatGptSessionsEmpty() =>
        Format(nameof(ChatGptSessionsEmpty));

    public static string ChatGptSessionsTitle() =>
        Format(nameof(ChatGptSessionsTitle));

    public static string ChatGptSessionsLine(string index, string channel, string count, string updated, string link) =>
        Format(
            nameof(ChatGptSessionsLine),
            ("{index}", index),
            ("{channel}", channel),
            ("{count}", count),
            ("{updated}", updated),
            ("{link}", link));

    public static string InteractionFailed() =>
        Format(nameof(InteractionFailed));

    public static string ChatGptChannelList(string channels) =>
        Format(nameof(ChatGptChannelList), ("{channels}", channels));

    public static string ChatGptMembersUnavailable() => Format(nameof(ChatGptMembersUnavailable));

    public static string ChatGptMembersDisabled() => Format(nameof(ChatGptMembersDisabled));

    public static string ChatGptMembersProbeFailed() => Format(nameof(ChatGptMembersProbeFailed));

    public static string ChatGptAccessUnavailable() => Format(nameof(ChatGptAccessUnavailable));

    public static string ReviewAuditFailed() => Format(nameof(ReviewAuditFailed));

    public static string ChatGptChannelRestricted() => Format(nameof(ChatGptChannelRestricted));

    public static string ChatGptNoChannels() => Format(nameof(ChatGptNoChannels));

    public static string ReportProgress(int read, int done, string oldest) =>
        Format(nameof(ReportProgress), ("{read}", read.ToString()), ("{done}", done.ToString()), ("{oldest}", oldest));

    public static string ReportCancel() => Format(nameof(ReportCancel));

    public static string ChatGeneratingImage() => Format(nameof(ChatGeneratingImage));

    public static string ChatEditingImage() => Format(nameof(ChatEditingImage));

    public static string ChatPreparingReply() => Format(nameof(ChatPreparingReply));

    public static string ReportCancelUnavailable() => Format(nameof(ReportCancelUnavailable));

    public static string ReviewOffer() => Format(nameof(ReviewOffer));

    public static string ReviewDenied() => Format(nameof(ReviewDenied));

    public static string ReviewOpen() => Format(nameof(ReviewOpen));

    public static string ReviewAdmin() => Format(nameof(ReviewAdmin));

    public static string ReviewUnavailable() => Format(nameof(ReviewUnavailable));

    public static string ReviewBusy() => Format(nameof(ReviewBusy));

    public static string ReviewWorking() => Format(nameof(ReviewWorking));

    public static string ReviewReady() => Format(nameof(ReviewReady));

    public static string ReviewConfirm(string channel) => Format(nameof(ReviewConfirm), ("{channel}", channel));

    public static string ReviewPublish() => Format(nameof(ReviewPublish));

    public static string ReviewSent() => Format(nameof(ReviewSent));

    public static string ReviewCancelled() => Format(nameof(ReviewCancelled));

    public static string ReviewFailed() => Format(nameof(ReviewFailed));

    public static string ReviewSize() => Format(nameof(ReviewSize));

    public static string ReviewPartial(string count) => Format(nameof(ReviewPartial), ("{count}", count));

    public static string ReportCancelled() => Format(nameof(ReportCancelled));

    public static string ReportTimeout() => Format(nameof(ReportTimeout));

    public static string ReportReadFailed() => Format(nameof(ReportReadFailed));

    public static string ReportProcessingFailed() => Format(nameof(ReportProcessingFailed));

    public static string ReportDigestFailed() => Format(nameof(ReportDigestFailed));

    public static string ReportEmpty() => Format(nameof(ReportEmpty));

    public static string ReportPeriodNeeded() => Format(nameof(ReportPeriodNeeded));

    public static string ReportDisabled() => Format(nameof(ReportDisabled));

    public static string ReportHistoryUnavailable() => Format(nameof(ReportHistoryUnavailable));

    public static string ReportCounts(string from, string to, int messages, int authors, int files) =>
        Format(nameof(ReportCounts), ("{from}", from), ("{to}", to), ("{messages}", messages.ToString()),
            ("{authors}", authors.ToString()), ("{files}", files.ToString()));

    public static string ReportComplete() => Format(nameof(ReportComplete));

    public static string ReportPartial(string oldest) => Format(nameof(ReportPartial), ("{oldest}", oldest));

    public static string ReportReadInterrupted() => Format(nameof(ReportReadInterrupted));

    public static string ChatGptReportLimits(string count) =>
        Format(nameof(ChatGptReportLimits), ("{count}", count));

    public static string ChatGptChangedAccess() => Format(nameof(ChatGptChangedAccess));

    public static string ChatGptIncompleteReport(string partial, string skipped) =>
        Format(nameof(ChatGptIncompleteReport), ("{partial}", partial), ("{skipped}", skipped));

    public static string ChatGptPartialHistory(string oldest) =>
        Format(nameof(ChatGptPartialHistory), ("{oldest}", oldest));

    public static string ChatGptInterrupted() =>
        Format(nameof(ChatGptInterrupted));

    public static string ChatGptRequestFailed() =>
        Format(nameof(ChatGptRequestFailed));

    public static string ChatGptConnectionFailed() => Format(nameof(ChatGptConnectionFailed));

    public static string ChatGptTimeout() => Format(nameof(ChatGptTimeout));

    public static string ChatGptImageTooBig(string size) =>
        Format(nameof(ChatGptImageTooBig), ("{size}", size));

    public static string ChatGptAttachmentLimit(int count) =>
        Format(nameof(ChatGptAttachmentLimit), ("{count}", count.ToString()));

    public static string ChatGptImageSource(int number, string link) =>
        Format(nameof(ChatGptImageSource), ("{number}", number.ToString()), ("{link}", link));

    public static string ChatGptImageSourceUnknown() =>
        Format(nameof(ChatGptImageSourceUnknown));

    public static string ChatGptEmptyPrompt() =>
        Format(nameof(ChatGptEmptyPrompt));

    public static string ChatGptGuildOnly() =>
        Format(nameof(ChatGptGuildOnly));

    public static string ChatGptNotAuthorized() =>
        Format(nameof(ChatGptNotAuthorized));

    public static string AiActionAvatarCard(string user) =>
        Format(nameof(AiActionAvatarCard), ("{user}", user));

    public static string AiActionAvatarFailed(string user) =>
        Format(nameof(AiActionAvatarFailed), ("{user}", user));

    public static string AiActionUserNotFound() =>
        Format(nameof(AiActionUserNotFound));

    public static string MediaTooBig(string size, string limit) =>
        Format(nameof(MediaTooBig), ("{size}", size), ("{limit}", limit));

    public static string MediaResultTooBig(string size) =>
        Format(nameof(MediaResultTooBig), ("{size}", size));

    public static string MediaNotReadable() =>
        Format(nameof(MediaNotReadable));

    public static string MediaFormatNotSupported(string format, string formats) =>
        Format(nameof(MediaFormatNotSupported), ("{format}", format), ("{formats}", formats));

    public static string MediaPlanInvalid() => Format(nameof(MediaPlanInvalid));

    public static string MediaInvalidRange() => Format(nameof(MediaInvalidRange));

    public static string ChatGptStatusFailed() => Format(nameof(ChatGptStatusFailed));

    public static string MediaDeliveryFailed() =>
        Format(nameof(MediaDeliveryFailed));

    public static string MediaFailed() =>
        Format(nameof(MediaFailed));

    public static string MediaDiskUnknown() =>
        Format(nameof(MediaDiskUnknown));

    public static string MediaEncodeTimeout() =>
        Format(nameof(MediaEncodeTimeout));

    public static string MediaBusy(string what) =>
        Format(nameof(MediaBusy), ("{what}", what));

    public static string MediaPlanFailed() =>
        Format(nameof(MediaPlanFailed));

    public static string MediaTruncated(string seconds) =>
        Format(nameof(MediaTruncated), ("{seconds}", seconds));

    public static string MediaShrinkFailed(string limit) =>
        Format(nameof(MediaShrinkFailed), ("{limit}", limit));

    public static string MediaGifTooHeavy() =>
        Format(nameof(MediaGifTooHeavy));

    public static string MediaSourceGone() =>
        Format(nameof(MediaSourceGone));

    public static string MediaModelNeedsStill() =>
        Format(nameof(MediaModelNeedsStill));

    public static string YoutubeDownloading(string quality) =>
        Format(nameof(YoutubeDownloading), ("{quality}", quality));

    public static string YoutubeCompressing() =>
        Format(nameof(YoutubeCompressing));

    public static string YoutubeMeta(string container, string resolution, string video, string audio) =>
        Format(
            nameof(YoutubeMeta),
            ("{container}", container),
            ("{resolution}", resolution),
            ("{video}", video),
            ("{audio}", audio));

    public static string YoutubeNoAudio() =>
        Format(nameof(YoutubeNoAudio));

    public static string YoutubeQualityReduced(string quality, string best) =>
        Format(nameof(YoutubeQualityReduced), ("{quality}", quality), ("{best}", best));

    public static string YoutubeRecompressed(string limit) =>
        Format(nameof(YoutubeRecompressed), ("{limit}", limit));

    public static string YoutubeTooBig(string size) =>
        Format(nameof(YoutubeTooBig), ("{size}", size));

    public static string YoutubeTooLong(string duration, string limit) =>
        Format(nameof(YoutubeTooLong), ("{duration}", duration), ("{limit}", limit));

    public static string YoutubeLive() =>
        Format(nameof(YoutubeLive));

    public static string YoutubeAgeRestricted() =>
        Format(nameof(YoutubeAgeRestricted));

    public static string YoutubeBotCheck() =>
        Format(nameof(YoutubeBotCheck));

    public static string YoutubePrivate() =>
        Format(nameof(YoutubePrivate));

    public static string YoutubeGeoBlocked() =>
        Format(nameof(YoutubeGeoBlocked));

    public static string YoutubeUnavailable() =>
        Format(nameof(YoutubeUnavailable));

    public static string YoutubeToolOutdated() =>
        Format(nameof(YoutubeToolOutdated));

    public static string YoutubeJsRuntime() =>
        Format(nameof(YoutubeJsRuntime));

    public static string YoutubeNoRoom() =>
        Format(nameof(YoutubeNoRoom));

    public static string YoutubeFailed() =>
        Format(nameof(YoutubeFailed));

    #region Internals

    private static string MessagesPath => Path.Combine(AppConfig.FilesDirectory, "messages.ini");
    private static volatile Dictionary<string, string> _templates = [];

    private static readonly HotReload? _watcher;

    static BotMessages()
    {
        Reload();

        _watcher = HotReload.Watch(Path.GetDirectoryName(MessagesPath) ?? ".", Path.GetFileName(MessagesPath), Reload);
    }

    private static void Reload()
    {
        try
        {
            if (!File.Exists(MessagesPath))
            {
                return;
            }

            var parsed = Parse(File.ReadAllLines(MessagesPath));
            if (parsed.Count == 0 || _templates.Keys.Except(parsed.Keys).Any())
            {
                BotLogger.Warning("Неполный messages.ini. Сохранены предыдущие тексты");
                return;
            }

            _templates = parsed;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка при загрузке messages.ini: {ex.Message}");
        }
    }

    internal static Dictionary<string, string> Parse(IEnumerable<string> source) =>
        IniFormat.Parse(source, sections: false)[""];

    internal static string PluralKey(string key, long count)
    {
        var lastTwo = Math.Abs(count % 100);

        if (lastTwo is >= 11 and <= 14)
        {
            return key + "Many";
        }

        return (lastTwo % 10) switch
        {
            1 => key + "One",
            >= 2 and <= 4 => key + "Few",
            _ => key + "Many"
        };
    }

    private static string Format(string key, params (string placeholder, string value)[] replacements)
    {
        var template = _templates.GetValueOrDefault(key, key);
        foreach (var (placeholder, val) in replacements)
        {
            template = template.Replace(placeholder, val);
        }

        return template;
    }

    #endregion
}
