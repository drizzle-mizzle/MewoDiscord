using Discord;

namespace MewoDiscord.DiscordUi;

internal static class DiscordComponents
{
    internal static List<string> TextDisplays(IReadOnlyCollection<IMessageComponent> components) =>
        [.. Flatten(components).OfType<TextDisplayComponent>().Select(text => text.Content)];

    internal static IEnumerable<IMessageComponent> Flatten(IEnumerable<IMessageComponent> components)
    {

        foreach (var component in components)
        {
            yield return component;
            IEnumerable<IMessageComponent>? children = component switch
            {
                ContainerComponent container => container.Components,
                SectionComponent section => section.Components,
                ActionRowComponent row => row.Components,
                _ => null
            };

            if (children != null)
            {
                foreach (var child in Flatten(children))
                {
                    yield return child;
                }
            }
        }
    }
}
