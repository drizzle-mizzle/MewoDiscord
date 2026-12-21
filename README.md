# MewoDiscord

Discord bot for a small friend server. Built with .NET 10.0 and [Discord.NET](https://github.com/discord-net/Discord.Net).

## Features

- **Voice activity log** — posts joins, leaves, mute/deafen and streaming to a status channel (public
  voice channels get their own thread) or into the voice channel itself if it is private. Every line is
  followed by the session duration on its own, and a session that goes quiet prints it unprompted every
  half hour
- **Alone check** — half an hour alone in a voice channel and the bot asks "приём-приём?" with a
  ping and an "I'm still here" button; a minute without an answer disconnects the user from voice
  (needs the Move Members permission). Pressing the button restarts the half hour; anyone else
  pressing it is turned away
- **Common events** — conversation start/end are published on a small event bus and relayed to the
  general chat, so the server sees an invitation to join without the rest of the log. If a conversation
  lasts less than a minute, the relay deletes its start message and skips the end message; exactly one
  minute keeps both. If the start is unknown after a restart, the end is posted normally. Stream events
  stay in the activity log. Private voice channels never publish: their log deliberately stays inside
  the channel
- **Lonely channel rename** — when someone is left alone in a public voice channel, its name is replaced
  with a fixed phrase after 5 seconds and restored as soon as anyone else joins or the channel empties;
  the bot saves the original name before renaming the channel and retries if the save fails
- **Telegram media** — when a message contains a link to a post in a public Telegram channel, the bot
  fetches the post, downloads its video or photos and replies with a blue Components V2 container that
  plays the media inline next to the post caption; files above the server upload limit are linked with a
  preview instead, and Discord's own link preview is suppressed on the original message
- **X media and translations** — links to X/Twitter posts get the same media container treatment as
  Telegram. With ChatGPT enabled, a post with a caption gets a 🌐 reaction that replaces it with a
  Russian translation. A post containing 1–6 still images (and no video) also gets 🖼️: a cheap
  vision model first checks every panel for meaningful non-Russian text, then only approved images
  are redrawn with Russian lettering. Translations show one continuously animated application emoji
  (or an hourglass if it is unavailable). 🔄 restores the original text and images, removes the
  translation note and brings back the available 🌐/🖼️ reactions. A 20-message, 10-minute cache
  keeps both text variants in memory and both image variants on disk; cleanup runs every 5 minutes
  and stale files are removed on startup. After eviction 🔄 fetches the original post from X again,
  without assessing or regenerating any translations
- **YouTube stats** — Discord's own YouTube preview stays untouched (it carries the player, and a bot
  cannot embed one anywhere); the bot replies under it with a thin red embed: likes, dislikes estimated
  by Return YouTube Dislike, views and the publish date, plus the full title when Discord's preview
  truncated it. The title, date, likes and views come from the YouTube Data API when `YoutubeApiKey` is
  set; without a key the bot falls back to the watch page, which YouTube strips of the date for
  datacenter IPs. Dislikes always come from RYD
- **Admin slash commands** — bulk message deletion, speaking as the bot and reinstalling the command list
- **ChatGPT sessions** — `/chatgpt new` pins a session to the bot's reply; replying to that message
  continues the conversation, so several chats can run side by side in one channel. Requests go through
  a CLIProxyAPI sidecar backed by a ChatGPT Plus subscription, and the model decides on its own whether
  to answer with text or draw a picture, exactly like the web UI. With `UseWebSearch` enabled, the model
  can also search the web and its source citations become clickable links in the Discord reply
- **Custom AI actions** — a ping can mean "do it", not just "talk". A cheap system gate runs first
  (no network), then a per-action prompt goes to a cheap instant model that answers yes or no; the first
  action that hits takes over. Actions are flat ini files in `Files/custom_ai_actions/`, one per file,
  each paired with a processor. One action edits a mentioned user's avatar. It downloads the
  picture, opens a regular ChatGPT session around it and asks for the edit, so follow-up tweaks are
  ordinary replies. A second action does mechanical media work — trimming, cropping,
  resizing and format changes — where the model only translates the phrasing into a typed plan and
  ffmpeg does the work under hard limits
- **YouTube downloads** — `@bot скачай <link>` fetches the video with yt-dlp and posts it as an
  attachment, together with a short note on the container, resolution and both tracks. A bare link is
  ignored: the gate needs an actual request next to it. Quality is chosen before anything is downloaded,
  by estimating each resolution against the server's upload limit — the best one that fits wins, and a
  reduced pick is noted in the reply. A video that could not reach the limit at watchable quality is
  refused up front rather than after twenty minutes of work. Trims are downloaded as a range, so
  "обрежь с 1:04 по 1:40" costs megabytes rather than the whole file, and the same action also converts
  formats, extracts the audio track and makes gifs. Everything runs one job at a time in a scratch
  volume that is swept clean afterwards

The former OpenRouter AI features (joke chat and the profanity censor) are dormant: the code is still
there, but its entry points, settings and commands are disabled pending a rewrite on top of the proxy
API. Their prompts are archived in `src/Files/ai_prompts.legacy.ini`.

## Setup

1. Install [.NET 10 SDK](https://dotnet.microsoft.com/download)
2. Copy `src/Files/config.example.ini` to `src/Files/config.ini`
3. Fill in the `[COMMON]` section:

   | Key | Required | Description |
   |---|---|---|
   | `BotToken` | yes | Bot token; the bot refuses to start without it |
   | `VoiceStatusChannel` | no | Text channel ID for the voice activity log; `0` disables it for public voice channels (private ones always log into themselves) |
   | `LogsChannel` | no | Channel ID for command and ChatGPT activity logs. `0` disables logging to Discord |
   | `GeneralChatChannel` | no | Text channel ID that common events are relayed to (conversation start/end in public voice channels); stream start/end stay in the voice activity log; `0` disables it |
   | `LocalTimeZone` | no | IANA time zone used by `/purge by-time` and log timestamps |
   | `YoutubeApiKey` | no | YouTube Data API v3 key for YouTube previews; without it previews on a server IP have no publish date |
   | `UseChatGpt` | no (default `false`) | Master switch for the ChatGPT part: sessions, the `/chatgpt` commands and the log thread |
   | `ChatGptProxyUrl`, `ChatGptProxyApiKey` | if `UseChatGpt: true` | Address and client key of the CLIProxyAPI sidecar |
   | `ChatGptManagementKey` | if `UseChatGpt: true` | Password of the proxy management API, used by `/chatgpt-auth login` |

   The `[CHATGPT_SETTINGS]` section holds the chat model, token limit and system prompt. Set
   `UseWebSearch: true` to let regular chats use OpenAI's built-in web search through the Responses API;
   the default is `false`. Image generation remains available in the same session. If the proxy or model
   rejects that API, the bot falls back to the previous Chat Completions flow, which answers without web
   search. Instant requests used by custom AI actions always use Chat Completions.

4. Run:
```bash
cd src
dotnet run
```

`config.ini` and `messages.ini` are re-read while the bot is running, so texts, models and prompts can be
tweaked without a restart. `UseChatGpt` is the exception — it is read once at startup.

ChatGPT logs record activity and message sizes. The bot stores conversation history and images
in `state/chatgpt_sessions/`. Restrict access to this directory and to older logs.

## Commands

Everyone can use `/help` and, when ChatGPT is enabled, `/chatgpt new` and `/chatgpt sessions`.
All other commands require the Administrator permission.

| Command | Description |
|---|---|
| `/help` | Show the available features and examples in a private reply |
| `/purge by-count` | Delete the last N messages (1–100), optionally only from one user |
| `/purge by-time` | Delete messages in a `yyyy-MM-dd HH:mm` range, optionally only from one user |
| `/say` | Post a message as the bot |
| `/reinstall` | Wipe every registered slash command, including stale ones, and register the current set on this guild |
| `/chatgpt new` | Start a ChatGPT session pinned to the bot's reply (anyone can use it; refuses until an account is connected) |
| `/chatgpt sessions` | List sessions in this server where you can read the message history |
| `/chatgpt-auth login` | Sign in to the ChatGPT account through the proxy's OAuth flow |
| `/chatgpt-auth status` | Show the accounts currently connected to the proxy |

Discord does not allow bulk-deleting messages older than 14 days; both purge commands report how many
messages were skipped for that reason.

## Tests

Run the self-contained tests from the repository root with the shared
[offline filter](src/MewoDiscord.Tests/offline.runsettings).

```bash
dotnet test src/MewoDiscord.Tests -c Release --settings src/MewoDiscord.Tests/offline.runsettings
```

These tests include X translations and voice event delivery. They use local fixtures and do not
launch ffmpeg or yt-dlp. An unfiltered run also starts live `АИ_*` tests that contact CLIProxyAPI
or require the legacy OpenRouter configuration.

## Working with Codex

[AGENTS.md](AGENTS.md) contains the project instructions. The [architecture notes](docs/architecture.md)
explain how the handlers, sessions and media processors interact.

After implementing a feature or fix, Codex should run the
[$feature-finalize](.agents/skills/feature-finalize/SKILL.md) skill before committing or pushing.
You can also request `$feature-finalize` explicitly. It formats the solution, verifies formatting,
builds Release, runs the offline tests, validates Compose and builds the `mewo-bot` image.
The full cycle must pass before publication. It needs a running Docker Engine and a local
`cliproxy/management.env` (see [the example](cliproxy/management.example.env)).
You can run the same checks from the repository root in Bash.

```bash
bash .agents/skills/feature-finalize/scripts/finalize.sh
```

## Dev bot

`src/MewoDiscord.DevBot` is a small debugging console app that reads Discord with the production bot's
token, over REST only. It never opens a gateway session, so it receives no events, cannot answer
anything and does not touch the bot's presence — it is safe to run next to the live bot. Every command
is read-only. Put the token into `src/MewoDiscord.DevBot/devbot.ini` (see `devbot.example.ini`; the
file is ignored by git and Docker), then from the repository root:

```bash
dotnet run --project src/MewoDiscord.DevBot -- message <message link> [--raw]
dotnet run --project src/MewoDiscord.DevBot -- recent <channel link or id> [N]
```

`message` prints the author, text, flags and the raw JSON of embeds and components — what Discord
actually stored, not how the client drew it.

## Docker

The image is built from source; `config.ini` is kept out of the image and mounted read-only instead.
Logs live in the `bot-logs` volume and runtime state (channel names, ChatGPT sessions) in `bot-state`,
so both survive `docker compose up --build`. A `cliproxy` sidecar (CLIProxyAPI) runs next to the bot and
serves the ChatGPT part; its config comes from `cliproxy/config.yaml`, the management password from
`cliproxy/management.env`, and Codex OAuth tokens live in the `cliproxy-auth` volume.

ffmpeg comes from apt; yt-dlp and deno are pulled into the build stage as static release binaries and
copied across, so the runtime image needs neither python nor curl. Both are verified with `--version`
in the runtime stage rather than the build stage, because deno is dynamically linked and could be
missing a library exactly there. Versions are pinned by `YTDLP_VERSION` and `DENO_VERSION` — YouTube
breaks yt-dlp roughly monthly and upstream fixes land within days, so when the bot starts replying
"похоже, пора обновить yt-dlp", bump that line and rebuild.

**deno is not optional.** YouTube hands out stream URLs behind a signature computed by its own player
JavaScript, and yt-dlp needs a JS runtime to solve it. Without one it still reaches YouTube, then fails
with `Signature solving failed` and `The page needs to be reloaded` — nothing downloads at all. The
solver scripts (`yt-dlp-ejs`) already ship inside the standalone binary; only the engine was missing.
deno is the one yt-dlp discovers on its own, with no `--js-runtimes` flag; 2.3.0 is the minimum.

### The media volume

The bot runs one media job at a time under `WorkDirectory/.mewo-jobs/`. Docker mounts the
`mewo-media` volume at `/media`. The bot removes finished jobs and reclaims abandoned jobs
with an unlocked ownership marker. Older directories without markers are left in place.

`BudgetMb` covers the source and output files for one job. The bot checks disk usage during
downloads and encoding, aiming to keep 512 MiB free. Writes can exceed the limit between checks.
For a hard limit, mount a fixed-size filesystem and point `driver_opts` at it.

```bash
fallocate -l 4G /srv/mewo-media.img && mkfs.ext4 /srv/mewo-media.img
```

If YouTube starts asking the bot to confirm it is not a robot — likely on a datacenter IP — set
`YtDlpExtraArgs` to rotate the player client, or supply a Netscape cookie jar via `YoutubeCookiesFile`.
Use a throwaway Google account for that, and mount the file read-write: yt-dlp rewrites it on exit.

```bash
docker compose up -d --build
```

Sign in to the ChatGPT account with `/chatgpt-auth login` in Discord. As a fallback, the proxy supports a
console device flow:

```bash
docker compose run --rm cliproxy --codex-device-login
```

## Publish

```bash
cd src
dotnet publish MewoDiscord.csproj -p:PublishProfile=FolderProfile
```

The Windows profile writes a framework-dependent executable to `publish/MewoDiscord/`.
Publish to a clean directory. Older outputs may still contain private files.
Create `Files/config.ini` from the published `Files/config.example.ini` on the target machine.
Supply YouTube cookies separately if needed. Local builds still copy private settings to `bin/`.
