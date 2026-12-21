using System.Reflection;
using Discord;

using MewoDiscord.DiscordUi;

namespace MewoDiscord.Tests.DiscordUi;

[Trait("Category", "Offline")]
public class LoadingReactionTests
{
    [Fact]
    public async Task КороткийЗапросНеОставляетРеакций()
    {
        var message = DispatchProxy.Create<IUserMessage, ReactionProxy>();
        await using (new LoadingReaction(message, 17, TimeSpan.FromSeconds(5)))
        {
        }

        Assert.Empty(((ReactionProxy)(object)message).Calls);
    }

    [Fact]
    public async Task РеакцияСнимаетсяТолькоУБотаИОдинРаз()
    {
        var message = DispatchProxy.Create<IUserMessage, ReactionProxy>();
        var reaction = new LoadingReaction(message, 17, TimeSpan.Zero);
        await reaction.DisposeAsync();
        await reaction.DisposeAsync();
        Assert.Equal(["add", "remove:17"], ((ReactionProxy)(object)message).Calls);
    }

    public class ReactionProxy : DispatchProxy
    {
        internal List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod?.Name switch
            {
                nameof(IMessage.AddReactionAsync) => "add",
                nameof(IMessage.RemoveReactionAsync) => $"remove:{args![1]}",
                _ => "unexpected"
            });
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void X_ИндикаторИспользуетAnimatedЭмодзиПриложения()
    {
        var loading = new Emote(123, "translation_loading", true);

        var reaction = BotEmotes.LoadingOrDefault(loading);

        Assert.Same(loading, reaction);
        Assert.True(loading.Animated);
    }

    [Fact]
    public void X_ИндикаторБезЭмодзиПриложенияИспользуетПесочныеЧасы()
    {
        var reaction = BotEmotes.LoadingOrDefault(null);

        var emoji = Assert.IsType<Emoji>(reaction);
        Assert.Equal("⏳", emoji.Name);
    }
}
