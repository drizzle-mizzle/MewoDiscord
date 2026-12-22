using System.Collections.Concurrent;
using System.Text;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using MewoDiscord.Chat.History;
using MewoDiscord.DiscordUi;
using static MewoDiscord.DiscordUi.BotMessages;

namespace MewoDiscord.Chat.Records;

[DefaultMemberPermissions(GuildPermission.Administrator)]
public class DossierCommands : InteractionModuleBase<SocketInteractionContext>
{
    private sealed record Screen(ulong User = 0, int ListPage = 0, int Page = 0, string Filter = "all", ulong? Remove = null);
    private sealed record Menu(ulong Guild, ulong Owner, ulong Message, DateTimeOffset Until, Screen Screen);
    private static readonly ConcurrentDictionary<string, Menu> _menus = new();

    private bool Admin => Context.Guild?.GetUser(Context.User.Id) is { IsBot: false } member &&
        (member.GuildPermissions.Administrator || member.Id == Context.Guild.OwnerId);

    [SlashCommand("dossier", "Карточки участников и заметки")]
    public async Task ShowAsync([Summary("участник", "Открыть карточку")] IUser? user = null)
    {
        if (!Admin || GuildMemory.Current == null)
        {
            await RespondAsync(DossierUnavailable(), ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var id = (await GetOriginalResponseAsync()).Id;
        await RenderAsync(id, new(user?.Id ?? 0), null);
    }

    [ComponentInteraction("dossier:*:*")]
    public async Task NavigateAsync(string key, string action)
    {
        if (!Admin || Context.Interaction is not SocketMessageComponent component ||
            !_menus.TryGetValue(key, out var menu) || menu.Guild != Context.Guild.Id || menu.Owner != Context.User.Id ||
            menu.Message != component.Message.Id || menu.Until <= DateTimeOffset.UtcNow || !_menus.TryRemove(key, out _))
        {
            await RespondAsync(DossierUnavailable(), ephemeral: true);
            return;
        }

        await component.DeferAsync();
        var view = menu.Screen;
        if (action == "confirm" && view.Remove is { } request && GuildMemory.Current is { } store && Admin)
        {
            var ok = request == 0 ? store.Members.Forget(menu.Guild, view.User) && store.Searches?.Forget(menu.Guild, view.User) != false :
                store.Members.DeleteNote(menu.Guild, view.User, request);
            await component.ModifyOriginalResponseAsync(m =>
            {
                m.Content = ok ? DossierRemoved() : DossierUnavailable();
                m.Components = new ComponentBuilder().Build();
            });
            return;
        }

        var next = action switch
        {
            "select" when ulong.TryParse(component.Data.Values.SingleOrDefault(), out var target) => new Screen(target, view.ListPage),
            "list" => new Screen(ListPage: view.ListPage),
            "all" or "notes" or "membership" or "moderation" => view with { Filter = action, Page = 0, Remove = null },
            "prev" or "next" => Move(view, action == "next" ? 1 : -1),
            _ when action.StartsWith("delete") && ulong.TryParse(action[6..], out var id) => view with { Remove = id },
            _ => view with { Remove = null }
        };
        await RenderAsync(menu.Message, next, component);
    }

    private static Screen Move(Screen view, int delta) => view.User == 0 ?
        view with { ListPage = Math.Max(0, view.ListPage + delta) } : view with { Page = Math.Max(0, view.Page + delta) };

    private async Task RenderAsync(ulong id, Screen view, SocketMessageComponent? component)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var old in _menus.Where(p => p.Value.Until <= now))
        {
            _menus.TryRemove(old.Key, out _);
        }

        var key = Guid.NewGuid().ToString("N");
        string Button(string action) => $"dossier:{key}:{action}";
        var rows = new ComponentBuilder();
        var body = new StringBuilder();
        var guild = Context.Guild.Id;
        var store = GuildMemory.Current!.Members;
        var page = view.User == 0 ? view.ListPage : view.Page;
        var more = false;
        if (!Admin || _menus.Count >= 64)
        {
            body.Append(DossierUnavailable());
        }
        else if (view.User == 0)
        {
            var list = store.List(guild, page, 15);
            body.AppendLine($"**{DossierList()} · {page + 1}**");
            if (list is { Items.Length: > 0 })
            {
                var select = new SelectMenuBuilder().WithCustomId(Button("select"));
                foreach (var card in list.Items)
                {
                    select.AddOption(card.Name, card.User.ToString(), card.User.ToString());
                }

                rows.WithSelectMenu(select, 0);
                more = list.More;
            }
            else
            {
                body.AppendLine(list == null ? DossierUnavailable() : DossierEmpty());
            }
        }
        else if (store.Get(guild, view.User) is { } card)
        {
            body.AppendLine($"**{DossierTitle()} · {card.Name} · {card.User} · {page + 1}**");
            if (view.Remove is { } remove)
            {
                body.AppendLine(remove == 0 ? DossierForget() : $"{DossierRemove()} · {remove}");
                rows.WithButton(DossierConfirm(), Button("confirm"), ButtonStyle.Danger)
                    .WithButton(NoteCancel(), Button("cancel"), ButtonStyle.Secondary);
            }
            else
            {
                var clock = ChannelClock.At(now);
                if (card.First is { } first)
                {
                    body.AppendLine($"{DossierFirst()} · {clock.Format(SnowflakeUtils.FromSnowflake(first.Message))}");
                }

                if (!card.Complete)
                {
                    body.AppendLine(DossierPartial());
                }

                var events = store.Page(guild, card.User, view.Filter, page, 1);
                var names = DossierActions().Split('|');
                if (events is { Items.Length: > 0 })
                {
                    more = events.More;
                    foreach (var item in events.Items)
                    {
                        body.AppendLine($"**{names[(int)item.Kind]}** · {clock.Format(item.At)}");
                        if (item.Since is { } since)
                        {
                            body.AppendLine($"↔ {clock.Format(since)}");
                        }

                        if (item.Category == "moderation" || item.Text != null)
                        {
                            body.AppendLine(item.Text ?? (item.Official ? DossierReasonMissing() : DossierReasonUnknown()));
                        }

                        if (item.Kind == RecordKind.Note)
                        {
                            var request = item.Key[5..];
                            body.AppendLine($"{item.Writer} · {request}");
                            foreach (var source in item.Sources ?? [])
                            {
                                body.AppendLine($"<https://discord.com/channels/{guild}/{source.Channel}/{source.Message}>");
                            }

                            rows.WithButton($"{DossierRemove()} · {request}", Button("delete" + request), ButtonStyle.Secondary, row: 3);
                        }
                    }
                }
                else
                {
                    body.AppendLine(events == null ? DossierUnavailable() : DossierEmpty());
                }

                rows.WithButton(DossierAll(), Button("all"), row: 1)
                    .WithButton(DossierNotes(), Button("notes"), row: 1)
                    .WithButton(DossierMembership(), Button("membership"), row: 1)
                    .WithButton(DossierModeration(), Button("moderation"), row: 1)
                    .WithButton(DossierList(), Button("list"), ButtonStyle.Secondary, row: 2)
                    .WithButton(DossierForget(), Button("delete0"), ButtonStyle.Danger, row: 4);
            }
        }
        else
        {
            body.AppendLine(DossierUnavailable());
            rows.WithButton(DossierList(), Button("list"));
        }

        if (view.Remove == null)
        {
            rows.WithButton(DossierBack(), Button("prev"), ButtonStyle.Secondary, disabled: page == 0, row: 2)
                .WithButton(DossierNext(), Button("next"), ButtonStyle.Secondary, disabled: !more, row: 2);
        }

        if (!Admin)
        {
            return;
        }

        _menus[key] = new(guild, Context.User.Id, id, now.AddMinutes(5), view);
        void Apply(MessageProperties props)
        {
            props.Content = body.ToString();
            props.AllowedMentions = AllowedMentions.None;
            props.Components = rows.Build();
        }

        if (component == null)
        {
            await ModifyOriginalResponseAsync(Apply);
        }
        else
        {
            await component.ModifyOriginalResponseAsync(Apply);
        }
    }
}
