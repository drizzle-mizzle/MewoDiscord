using Discord;

namespace MewoDiscord.DiscordUi;

internal static class DiscordComponents
{
    internal static List<string> TextDisplays(IReadOnlyCollection<IMessageComponent> components)
    {
        var result = new List<string>();

        foreach (var component in components)
        {
            switch (component)
            {
                case TextDisplayComponent text:
                    result.Add(text.Content);
                    break;
                case ContainerComponent container:
                    result.AddRange(TextDisplays(container.Components));
                    break;
                case SectionComponent section:
                    result.AddRange(TextDisplays(section.Components));
                    break;
                case ActionRowComponent row:
                    result.AddRange(TextDisplays(row.Components));
                    break;
            }
        }

        return result;
    }
}
