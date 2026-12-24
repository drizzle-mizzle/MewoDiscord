using System.Reflection;
using Discord;
using MewoDiscord.DiscordUi;
using MewoDiscord.Media;

namespace MewoDiscord.Tests.Media;

[Trait("Category", "Offline")]
public class MediaProgressTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task СтатусПоказываетсяТолькоДляДолгойОбработкиИУдаляется(bool slow)
    {
        var channel = DispatchProxy.Create<IMessageChannel, ProgressProxy>();
        var mock = (ProgressProxy)(object)channel;
        await using (var progress = new MediaProgress(channel, 42, slow ? TimeSpan.Zero : TimeSpan.FromMinutes(1)))
        {
            progress.Start();
            if (slow)
            {
                var embed = await mock.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Contains(BotMessages.MediaProcessing(), embed.Description);
                await progress.StopAsync();
            }
        }

        Assert.Equal(slow, mock.Shown.Task.IsCompletedSuccessfully);
        Assert.Equal(slow ? 1 : 0, mock.DeleteCount);
    }

    public class ProgressProxy : DispatchProxy
    {
        private ProgressProxy? _message;
        private int _deleted;
        internal TaskCompletionSource<Embed> Shown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DeleteCount => _message?._deleted ?? 0;

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IMessageChannel.SendMessageAsync))
            {
                var message = DispatchProxy.Create<IUserMessage, ProgressProxy>();
                _message = (ProgressProxy)(object)message;
                Shown.SetResult(Assert.Single(args!.OfType<Embed>()));
                return Task.FromResult(message);
            }

            if (targetMethod?.Name == nameof(IUserMessage.DeleteAsync))
            {
                _deleted++;
                return Task.CompletedTask;
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
