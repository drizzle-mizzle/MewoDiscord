using Discord;
using Discord.WebSocket;

namespace MewoDiscord.Actions;

public record CustomAiActionContext(
    SocketUserMessage Message,
    string Text,
    CustomAiAction Action,
    IMessage? Quoted = null);

// Ключи совпадают с именами файлов действий без расширения.
public static class ActionRegistry
{
    private static readonly Dictionary<string, Func<CustomAiActionContext, Task>> _processors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["convert_media"] = ConvertMedia.RunAsync,
            ["download_video"] = DownloadVideo.RunAsync,
            ["edit_profile_picture"] = EditProfilePicture.RunAsync
        };

    public static Func<CustomAiActionContext, Task>? Find(string actionId) =>
        _processors.GetValueOrDefault(actionId);
}
