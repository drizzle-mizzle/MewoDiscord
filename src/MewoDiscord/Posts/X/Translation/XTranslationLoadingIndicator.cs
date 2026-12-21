using Discord;

using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.X.Translation;

internal sealed class XTranslationLoadingIndicator
{
    private static readonly Emoji _fallback = new("⏳");

    private readonly IUserMessage _message;
    private readonly IEmote _reaction;
    private int _stopped;

    private XTranslationLoadingIndicator(IUserMessage message)
    {
        _message = message;
        _reaction = ReactionFor(BotEmotes.Loading);
    }

    public static async Task<XTranslationLoadingIndicator> StartAsync(IUserMessage message)
    {
        var indicator = new XTranslationLoadingIndicator(message);
        await indicator.AddQuietlyAsync();
        return indicator;
    }

    internal static IEmote ReactionFor(Emote? loading) => (IEmote?)loading ?? _fallback;

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        await ClearAsync();
    }

    private async Task AddQuietlyAsync()
    {
        try
        {
            await _message.AddReactionAsync(_reaction);
        }
        catch (Exception ex)
        {
            BotLogger.Information(
                "Не удалось поставить индикатор перевода {MessageId}: {Message}",
                _message.Id,
                ex.Message);
        }
    }

    private async Task ClearAsync()
    {
        try
        {
            await _message.RemoveAllReactionsForEmoteAsync(_reaction);
        }
        catch
        {
            // Без Manage Messages можно снять хотя бы собственную реакцию.
            try
            {
                await _message.RemoveReactionAsync(_reaction, _message.Author);
            }
            catch (Exception ex)
            {
                BotLogger.Information(
                    "Не удалось снять индикатор перевода {MessageId} ({ErrorType})",
                    _message.Id,
                    ex.GetType().Name);
            }
        }
    }
}
