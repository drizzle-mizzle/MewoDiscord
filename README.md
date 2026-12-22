# MewoDiscord

Mewo previews X and Telegram posts, shows YouTube statistics and logs voice activity
on Discord. Enable ChatGPT to search conversations, summarize channels, keep member
notes and work with images, audio and video.

## Using Mewo

Paste a post link to see its media. On X posts, use 🌐 to translate the caption,
🖼️ to translate text in images and 🔄 to switch back. Translation requires ChatGPT.

Use `/help` for examples. Start a conversation with `/chatgpt new`, then mention
Mewo or reply to its latest answer. `/chatgpt sessions` lists conversations you can read.

| Task | Example |
|---|---|
| Catch up | Mention Mewo without any text to bring it into the current discussion. |
| Find a message | “When did we first mention Duck Game?” Follow up with “Keep looking” or “Try #games too.” |
| Get a recap | “What did we discuss in September?” or “Who posted the most across all public channels last week?” |
| Inspect a file | Mention Mewo in a reply to a GIF or video. Ask what happens at 0:22 or which song is playing. |
| Edit media | Attach a clip and ask for the first 10 seconds, or ask Mewo to draw a hat on your avatar. |
| Look up a member | “When did @Alex join?” For a former member, link an old message and ask “Create a dossier for the author.” |
| Add a note | “Remember that @Alex likes cats.” Notes are visible across the server. |

### Who can see what?

- **History.** Searches and recaps stay in the current channel unless you name other
  channels or ask for all of them. Mewo checks who can read each source. An all-channel
  request skips incompatible channels. For a named channel with a smaller audience,
  you have five minutes to review the reply privately and approve it. If you lack
  access, only an administrator or owner who can read the source can approve.
- **Member records.** Anyone can ask about notes, join and departure dates, the first
  message date (including restricted channels) and moderation reasons. Anyone can
  add notes by default. Saving information from a restricted source requires the
  requester's confirmation. Ask an administrator to correct or remove a note.
- **External services.** Selected messages, media and transcripts go to the AI provider.
  Music recognition sends an audio fingerprint to Shazam. Set `RecognizeMusic: false`
  to turn it off.

## Setup

Invite the bot with `bot` and `applications.commands`. Enable **Message Content** in
the [Discord Developer Portal](https://discord.com/developers/applications).
For cross-channel access and member tracking, also enable **Server Members Intent**.

Grant View Channel, Read Message History, Send Messages, Embed Links and Attach Files.
Add permissions as needed.

| Feature | Extra permissions |
|---|---|
| Voice journals and log threads | Create Public Threads, Send Messages in Threads |
| Voice channel renaming and idle disconnects | Manage Channels, Move Members |
| Translations and loading indicators | Add Reactions |
| Bulk deletion and hiding duplicate previews | Manage Messages |
| Moderation history and reasons | View Audit Log |

Copy [config.example.ini](src/Files/config.example.ini) to `src/Files/config.ini`.
Set `BotToken` and `LocalTimeZone`. Set `YoutubeApiKey` to use the YouTube Data API
for statistics. The following channel IDs are optional. Leave them at `0` to skip posting.

- `VoiceStatusChannelId` receives public voice logs. Private logs stay in the voice channel.
- `GeneralChatChannelId` receives announcements when public calls start and end.
- `LogsChannelId` receives command logs and alerts. Use a private channel.

### Docker Compose

Compose needs both proxy files even with ChatGPT disabled. Copy
[config.example.yaml](cliproxy/config.example.yaml) to `cliproxy/config.yaml` and
[management.example.env](cliproxy/management.example.env) to `cliproxy/management.env`.
Choose separate secrets for `api-keys` and `MANAGEMENT_PASSWORD`.

```sh
docker compose config --quiet
docker compose up -d --build
```

### Run locally

Install the .NET 10 SDK. Remove `WorkDirectory` from the configuration to use the
system temp directory. Run `dotnet run --project src/MewoDiscord` from the repository root.
For media processing, install FFmpeg and ffprobe. The Docker image includes the
[audio models](scripts/audio-models.sh) and the music recognition worker.

### ChatGPT

Set `UseChatGpt: true`. Copy the proxy API key to `ChatGptProxyApiKey` and the management
password to `ChatGptManagementKey`. Use `http://cliproxy:8317` inside Compose or
`http://127.0.0.1:8317` from the host. Restart the bot, run `/chatgpt-auth login` as
an administrator and paste the callback URL into the private form.

- `UseWebSearch` enables web search and image generation with a compatible proxy.
- `ChannelHistoryLimit: 0` disables history and member lookups in chat. `ReportMessageLimit` caps a recap
  at 20,000 messages by default. Check the footer for gaps.
- `MemberNoteWriterRoleId` limits note authors to one role. Append `_<server ID>`
  to override it for one server. An empty value or `@everyone` allows everyone.
- `SearchMemory: false` disables the shared search cache after a restart. The cache
  holds up to 32 MiB. Mewo rechecks access before reusing a result.

## Administration

| Command | Action |
|---|---|
| `/purge by-count`, `/purge by-time` | Delete recent messages by count or time range, up to 14 days back. |
| `/say` | Post a message as Mewo. |
| `/reinstall` | Refresh slash commands. |
| `/chatgpt-auth login`, `/chatgpt-auth status` | Connect an account or list connected accounts. |
| `/dossier` | Browse member records privately, remove notes or erase a record. |

Keep credentials, logs and state private. Member records persist after departure.
Back up `state/memory/` with its encryption keys. Losing the keys makes the records
unreadable. Access audit logs in `logs/audit/` expire after 14 days or 32 MiB.

## Development

```sh
dotnet build src/MewoDiscord.sln -c Release
dotnet test src/MewoDiscord.Tests -c Release --no-build --settings src/MewoDiscord.Tests/offline.runsettings
```

Unfiltered tests contact external services. To inspect Discord messages with the
read-only DevBot, copy [devbot.example.ini](src/MewoDiscord.DevBot/devbot.example.ini)
to `src/MewoDiscord.DevBot/devbot.ini`, set the token and run
`dotnet run --project src/MewoDiscord.DevBot -- message <message-link>`.

[Architecture](docs/architecture.md) · [Video analysis](docs/video-analysis.md) ·
[Release checks](.agents/skills/feature-finalize/SKILL.md) ·
[Host diagnostics](.agents/skills/mewo-host/SKILL.md) · [Deployment](.agents/skills/mewo-deploy/SKILL.md)
