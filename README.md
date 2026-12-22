# MewoDiscord

A Discord bot for a small group of friends. It logs voice activity, previews X and Telegram posts
and shows YouTube statistics. Enable ChatGPT for conversations, translation and media requests.

## Run locally

1. Install the .NET 10 SDK. Enable the **Message Content** intent for your Discord bot.
2. Copy [config.example.ini](src/Files/config.example.ini) to `src/Files/config.ini` and set `BotToken`.
3. Set `WorkDirectory` to a writable directory or remove the setting to use the system temporary directory.
4. Run `dotnet run --project src/MewoDiscord` from the repository root.

Use `/help` to see the enabled features. Try posting a public Telegram or X link.

## Run with Docker Compose

Create these local files before starting the stack. Compose loads the proxy environment file
even when ChatGPT is disabled.

| Copy from | Save as | Set |
|---|---|---|
| [Bot settings](src/Files/config.example.ini) | `src/Files/config.ini` | `BotToken` |
| [Proxy configuration](cliproxy/config.example.yaml) | `cliproxy/config.yaml` | A private key under `api-keys` |
| [Management settings](cliproxy/management.example.env) | `cliproxy/management.env` | A separate `MANAGEMENT_PASSWORD` |

```sh
docker compose config --quiet
docker compose up -d --build
```

The image includes ffmpeg, ffprobe, yt-dlp and Deno. Logs, state, temporary media and proxy
credentials use separate volumes. Keep private configuration and backups out of Git.

## Discord permissions

Invite the bot with the `bot` and `applications.commands` scopes. Allow it to view channels,
read message history, send messages, embed links and attach files. Grant additional permissions
for the features you use.

| Feature | Permissions |
|---|---|
| Voice journals and command logs | Create Public Threads, Send Messages in Threads |
| Voice channel renaming and idle disconnects | Manage Channels, Move Members |
| X translation controls | Add Reactions, Read Message History |
| Bulk deletion, removing reactions and hiding duplicate previews | Manage Messages |

## Features and settings

- **Voice activity.** Set `VoiceStatusChannelId` for public conversation logs and `GeneralChatChannelId`
  for start and end announcements. Private conversations stay in their voice channel. The bot saves
  a channel's name before renaming it when one person remains. It asks for confirmation before
  disconnecting an idle participant.
- **Posts.** X and Telegram links show photos or videos. YouTube links retain the player and add
  statistics, including estimates from Return YouTube Dislike. Set `YoutubeApiKey` for the YouTube Data API.
  If a preview fails, Mewo lists the affected X or Telegram links in one reply per service.
  Text-only posts and successful fallback requests produce no warning.
- **Logging.** Set `LogsChannelId` for command and ChatGPT activity logs and operational alerts.
  Discord receives at most one alert per category per minute. Local logs retain every failure.
  Set the channel ID to `0` to disable Discord logging.
  ChatGPT history and images are stored under `state/chatgpt_sessions/`.
- **Time.** Set `LocalTimeZone` to an IANA time zone for chat dates, cleanup commands and logs.

The bot reloads configuration, messages and action definitions on file changes. Restart after
changing `BotToken`, `UseChatGpt` or `LogsChannelId`. Older channel keys without the `Id` suffix
and the media keys `BudgetMb` and `MaxSourceMb` still work.

## ChatGPT

Set `UseChatGpt: true`. Match `ChatGptProxyApiKey` to the proxy API key and `ChatGptManagementKey`
to `MANAGEMENT_PASSWORD`. Use `http://cliproxy:8317` inside Compose or `http://127.0.0.1:8317`
when running the bot on the host. Restart and run `/chatgpt-auth login` as an administrator.
Paste the full callback URL only into the bot's form.

The example enables `UseWebSearch`. Omitting the setting disables search. Set `ChatModel` and,
optionally, `InstantModel` to models available through your proxy.

- Reply to the bot's latest message to continue a conversation or edit a file again.
- In an active chat, mention the bot in a reply to ask about a message, its embeds or its images.
  X and Telegram cards include the visible caption, original author and source link when available.
  The chat distinguishes your files from quoted files.
- On X cards, use 🌐 to translate the caption, 🖼️ to translate image text and 🔄 to switch versions.
- Attach a file and mention the bot, for example `@бот обрежь справа 10%`.
- Add a YouTube link to `@бот скачай с 1:00 до 1:30`. Some streams require a full download.
- Try `@бот добавь @другу шляпу` to edit a profile picture.

Image generation and creative edits show a status with an **Отменить** button.
If the proxy doesn't signal when drawing starts, Mewo shows a general status
after 15 seconds. Only the requester can cancel. Cancellation stops Mewo from
waiting for and posting the result. The provider may still finish the request.

During file preparation, conversion and YouTube lookup, a temporary loading
reaction appears after two seconds. Mewo removes only its own reaction.

### Combining images

Ask `Покажи мою аватарку` or `Пришли аватарку @друга` to get the Discord avatar
as a 512 px PNG. This works without web search. Ask for a description or an edit
to use the avatar without reposting it. Mewo can also attach photos it selects
from web search results.

In an active chat, try `Найди фото музыканта в интернете и замени его персонажем с моей аватарки`.
Mewo can use the author's avatar, a mentioned participant's avatar or the avatar of
someone found in channel history. It can combine these with uploads, video frames
and photos from a web search. The result is posted in chat. Discord profiles stay unchanged.

Web photos and image editing require `UseWebSearch` and a compatible Responses API proxy.
Mewo sends the photo query to web search and fetches up to three public images
(2 MiB each). If the provider only returns links, Mewo tries the pages' preview images.

### Follow-up messages

After a local text reply, Mewo considers the next two messages for up to three
minutes. A short follow-up such as `А почему?` can continue the same session
without a mention. The author, elapsed time, message order and question mark
affect selection. The instant model receives a short excerpt of the bot's last
answer and the candidate text to check who is being addressed. Set `AutoContinue: false`
under `[CHATGPT_SETTINGS]` to disable this behavior. It also requires channel history.

### Channel history

Mention Mewo or reply to its latest answer and ask about the conversation, for example
`Он прав?` or `Из какого аниме он кидал картинки?`. Ask `Покажи сообщение с Hellsing`
to get a Discord link and file numbers.

In an active session, mention Mewo on its own to bring it into the discussion.
Mewo reads up to 20 preceding messages from this channel before answering, even
when the activity cache is empty. It can then request older messages or inspect
specific files. Replies and messages with attachments keep their own context.
This works independently of `AutoContinue` and respects `ChannelHistoryLimit`.

Mewo sends a count of recent messages, files and authors to the model. The count is
approximate after restarts and long gaps. The model can request earlier messages in
pages of 20, read individual messages and select images, GIFs or videos. Up to ten
images fit on one numbered sheet. A single image can be requested for closer inspection.

For questions like `Какое аниме мы обсуждали летом?`, Mewo can search Discord's
message index in the current channel, including before the session. It can filter
by author and local dates, try different words, then read the conversation around
a match and link to it. Discord may still be indexing older messages. A word
fragment may miss other forms of the word.

To include other channels, name them explicitly or ask for all available or
public channels. For example, try `Поищи во всех каналах за лето` or follow up
with `И в #аниме тоже поищи`. For ten minutes the same user can reuse the last
search and its filters in a new scope, or ask `Дальше` for older matches.
A new question defaults to the current channel.

Each turn allows four search requests and four windows of up to eleven messages.
A search page contains up to ten matches. Large channel lists use one request per
125 channels. All results share the channel history budget. Mewo keeps no local index.

Ask `Найди в этом канале картинку с пивом «Мотор»` to look for an image posted
before the current session. Mewo scans up to 1,000 messages in this channel, newest
first, and sends up to 12 images in two numbered sheets to the model. The scan
uses a shared 20 MiB download budget per turn. Matches link back to the original
Discord message. Mewo builds each link from the label printed above the image.
Ask `Перепроверь ссылки` to reopen previously shown images while their references
remain in the session. A removed attachment cannot be recovered.

For `Найди фото, которое я присылал в этом году`, Mewo can filter by Discord author
before downloading images. The 1,000-message limit still counts all scanned posts.
Mention the author if their name is ambiguous.

Reply `Ищи дальше` to pick up at the next file or `В сентябре` to search that
month from the newest message. Mewo can also infer the search or date range from
the conversation. It remembers each requester's last search while the exchange
remains in this session's recent history.

Both the requester and Mewo need Read Message History. Ordinary browsing stays in
the current channel and starts at session creation or the last saved bot reply
for older sessions. Direct replies, image searches and explicit time ranges can reach earlier messages.
Requested pages go to the AI provider for this turn. Selected media previews and
source references stay in the session history.

Ask for a recap with “Что обсуждали за последний час?”, “Сделай сводку с начала декабря”
or “Суммаризируй чат в этом канале за сентябрь–декабрь”. Month ranges include both
months and stop at the time of your request in the configured time zone. If Mewo
asks for confirmation, you can confirm the local recap in the next turn within
10 minutes. Ask “Кто больше всего писал за месяц?” for message counts,
unique authors, file counts and the most active authors. Mewo counts these directly.

Under `[CHATGPT_SETTINGS]`, `ChannelHistoryLimit` controls detailed lookups (default 160,
maximum 200). Set it to 0 to disable all history tools, including reports. Each turn
allows up to 12 tool calls. Tool results use up to 64 KiB of the 256 KiB text budget.
Contact sheets count toward the eight-image limit.

### Session memory

Ask `Что ты уже проверил?` or `Почему не получилось?` to review earlier actions.
Mewo can check its available tools, permissions and remaining limits. The session
keeps the last 24 operations with timestamps, outcomes and error codes.

For follow-ups like `А что за песня была в том ролике?`, Mewo can search up to 64
saved exchanges and summaries. It can reopen a recorded message in this channel
if the message is still available and falls within the session. Cross-channel
results require a fresh permission check. Start a separate memory with `/chatgpt new`.

Mewo keeps the latest three exchanges in detail, subject to the input limits.
Older media previews expire. When the history reaches 24 turns or 60% of the
text budget, the instant model can summarize older exchanges in the background.
One background summary runs at a time. Summaries can omit details. Ask Mewo to
check the original message when exact wording matters.

### Period reports

Mewo reads backward in pages of up to 100 messages. When Discord rate-limits a read,
the bot waits and retries the same page. Short conversations go directly
to the main model. For longer conversations, the instant model summarizes batches
of up to 48 KiB or 500 messages, then combines the results as needed. Each batch
includes your question. Reports use text and attachment metadata only. Mewo keeps
the final reply in the session and discards the pages and intermediate summaries.
Recaps run from oldest to newest, with monthly headings or shorter sections for
brief periods. The footer shows local dates, counts and coverage.

In an active session, reply to your own earlier @Mewo recap request with
“давай ещё раз” to rerun it without another mention. Mewo checks permissions
again and resolves relative dates from the original message time. This also
works after a restart or a session reset. Mention Mewo again to change the dates.

`ReportMessageLimit` sets the total message budget across all selected channels
(default and maximum 20,000). Reports also stop at 100 input batches or 10 minutes.
Long requests show progress with a cancel button for the requester. The reply
includes the date range, counts and any gaps in coverage. If a message cannot be
formatted, Mewo skips it and marks the report as partial. If a limit cuts the
period short, request the earlier dates separately.

### Multi-channel search and reports

Enable **Server Members Intent** in the [Discord Developer Portal](https://discord.com/developers/applications)
under **Bot → Privileged Gateway Intents** and restart Mewo. Mewo checks the application flags
at startup and keeps a local member list. Without the intent or a complete member list,
cross-channel reads are unavailable. Single-channel chat still works.

- `Какие каналы ты включишь в сводку?` lists eligible channels without reading messages.
- `Сделай сводку за июль во всех каналах` combines independent channel summaries.
- `О чём вчера говорили в #general?` reads one channel. Mention channels to limit the scope.
- `Сделай сводку канала #general за месяц` starts reading before the main model
  answers. Select the channel from Discord’s mention picker. If the read fails,
  Mewo explains the failure and keeps the notice in the conversation for follow-ups.

For a direct reply, Mewo, the requester and everyone who can see the reply must
be able to view each source and read its history. Explicitly asking for public channels extends this check to everyone on
the server. Both checks ignore other bots, even though they may see the posted summary.
Mewo checks effective permissions, including roles and individual overrides. Sources
are text and announcement channels on the same server. Age-restricted sources require
an age-restricted destination.

For a specific set of channels, mention them, give their IDs or use unique names.
If only some readers have access, Mewo offers one private preview of the entire
answer. Review the text, links, images and destination, then click **Опубликовать**
within five minutes or cancel. Only the reviewed content is sent. The bot checks
access again before posting. A changed audience requires a new preview.

If you lack access, only the server owner or an administrator who can read all
sources can review the request. Approval applies once and grants no channel access.
Requests for all channels automatically skip incompatible sources.

Mewo holds at most two drafts in memory, one per reviewer, up to 10 MiB each.
A restart discards pending drafts. If delivery stops partway through, check which
parts arrived before retrying.

A report covers up to 20 channels, two at a time. At most two instant model calls
run concurrently across all reports. The main model combines the channel summaries.
The reply flags partial or skipped channels.

### Video and audio

Attach a video or reply to a message with an attachment, gallery or video embed.
For old X and Telegram cards, mention Mewo in your reply. If Discord can't supply
the file, Mewo tries the original post. A new chat can read older cards.
You can also reply to a GIF from Tenor, Klipy or GIPHY. If Discord supplies only a poster,
Mewo looks for a downloadable animation in the page metadata.
Ask `Что происходит?`, then reply to the latest answer with `Посмотри с 22 по 33 секунду`,
`На 1:24 справа сверху` or `А на втором видео?`. Mewo samples up to 12 frames per sheet.
Brief events can be missed. For clips longer than three minutes, specify a shorter interval.

Mewo analyzes up to two videos per turn and downloads up to 100 MiB in total, including
retries. It sends sampled frames, speech transcripts and estimated sound events to the
chat model. Follow-ups require access to the original message. Only direct media files
from supported CDNs can be downloaded. Other players may provide just a preview.

The local video cache holds up to 128 MiB for 15 minutes. Adjust `VideoCacheMiB` under
`[MEDIA]` (0–512 MiB). Set it to 0 to delete source files after each inspection.

Docker includes FFmpeg, Whisper base, Silero VAD and YAMNet. For a local install, use FFmpeg
with `drawtext` and `tile`, and run `sh scripts/audio-models.sh /path/to/models`. Set
`AudioModelsDirectory` in `[MEDIA]` to that directory. Without models, frames still work.
Set `AnalyzeSounds: false` to disable sound classification or `AnalyzeVideo: false` to disable
video analysis. `UseVideoTool: false` under `[CHATGPT_SETTINGS]` disables the model's optional
extra inspection. Explicit time requests still work.

### Music recognition

When YAMNet detects music, Mewo automatically tries to identify one track per turn.
It sends a fingerprint of up to 10 seconds of audio to Shazam through
[ShazamIO](https://github.com/shazamio/ShazamIO). Audio stays on the host. This unofficial
client needs no API key. Matches and service availability are not guaranteed.
If the first attempt fails, ask about a different part of the track. Mewo can check
another segment on a later turn, even if it has already analyzed the audio.

Docker includes the Python worker. For a local setup, install `shazamio==0.9.0` in a Python
virtual environment and set `MusicPythonPath` in `[MEDIA]` to its interpreter. To keep sound
classification local and disable track identification, set `RecognizeMusic: false`.
Disabling `AnalyzeSounds` also disables music recognition.

## Commands

Everyone can use `/help`. With ChatGPT enabled, `/chatgpt new` starts a conversation unless
the proxy confirms there is no working account. `/chatgpt sessions` lists readable conversations
on this server. The remaining commands require Administrator.

| Command | Action |
|---|---|
| `/purge by-count` | Delete recent messages, optionally filtering by author |
| `/purge by-time` | Delete a range through the final minute, subject to Discord's 14-day limit |
| `/say` | Send a message as the bot |
| `/reinstall` | Remove stale global commands and refresh this server's commands |
| `/chatgpt-auth login` | Connect a ChatGPT account |
| `/chatgpt-auth status` | List connected accounts |

## Development

```sh
dotnet build src/MewoDiscord.sln -c Release
dotnet test src/MewoDiscord.Tests -c Release --no-build --settings src/MewoDiscord.Tests/offline.runsettings
```

An unfiltered test run contacts external services. [Feature finalization](.agents/skills/feature-finalize/SKILL.md)
formats the solution, runs offline checks and builds the Docker image. See the [architecture notes](docs/architecture.md).

Codex uses [mewo-host](.agents/skills/mewo-host/SKILL.md) for SSH status and message diagnostics
and [mewo-deploy](.agents/skills/mewo-deploy/SKILL.md) for requested deployments. Both use
PowerShell 7, Posh-SSH, a trusted host key and the operator's untracked `deploy.ps1`.

**DevBot** is a read-only Discord REST client. Copy [the example](src/MewoDiscord.DevBot/devbot.example.ini)
to `src/MewoDiscord.DevBot/devbot.ini` and set the bot token.

```sh
dotnet run --project src/MewoDiscord.DevBot -- message <message-link> [--raw]
dotnet run --project src/MewoDiscord.DevBot -- recent <channel-link-or-id> [N]
```

**Windows publication.** Run `dotnet publish src/MewoDiscord/MewoDiscord.csproj -p:PublishProfile=FolderProfile`.
Use a clean `publish/MewoDiscord/` directory. Create `Files/config.ini` on the target machine and
supply cookies separately. Local builds still copy private settings to `bin/`.

## Troubleshooting

- **Missing previews.** Check Message Content, channel access and attachment permissions.
- **No media processing.** For local runs, install ffmpeg, ffprobe, yt-dlp and Deno. Check PATH,
  the configured tool paths and write access to `WorkDirectory`. Jobs use `.mewo-jobs/`.
- **Disk space.** `WorkspaceBudgetMiB` covers one job, including the source and temporary files.
  `MaxSourceMiB` limits the download. The bot aims to keep 512 MiB free. Use a filesystem quota
  for a hard limit. Unmarked directories from older versions require manual review.
- **YouTube errors.** Check the failure category in the log and the installed yt-dlp version.
  If using `YoutubeCookiesFile`, give yt-dlp write access to the Netscape cookie file.
- **Sign-in errors.** Check the proxy address, both keys and `/chatgpt-auth status`.
  For device login, run `docker compose run --rm cliproxy --codex-device-login`.
