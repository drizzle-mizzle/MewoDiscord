# MewoDiscord — рабочие заметки Kimi

Это краткая карта проекта для дальнейшей совместной работы. Подробная и основная документация — `CLAUDE.md`; этот файл не заменяет её и не должен превращаться во вторую копию.

## Снимок состояния

- При первичном анализе: ветка `master`, HEAD `aa75ae729207b8ca39d3470c4a64a1b35feac0ef`, рабочая копия совпадала с `origin/master` и была чистой.
- В репозитории 82 коммита. Отдельного `AGENTS.md` нет; агентские правила и обширное описание проекта собраны в `CLAUDE.md`.
- CI/CD-конфигурации в отслеживаемых файлах не обнаружено. Публикация и запуск описаны ручными командами и Docker Compose.
- Секреты находятся в локальных `config.ini`, `devbot.ini`, `cliproxy/config.yaml`, `cliproxy/management.env`; они исключены из Git. Содержимое секретов в заметки не переносить.

## Назначение и стек

Небольшой Discord-бот для дружеского сервера (~20 человек): журнал и автоматизация голосовых каналов, медиа из Telegram/X, сведения о YouTube-видео, ChatGPT-сессии, генерация и механическая обработка изображений/видео, административные команды.

- .NET 10 / C#, `net10.0`.
- Discord.Net 3.20.1, Interaction Framework, Components V2.
- xUnit для тестов; StyleCop и правила `.editorconfig` применяются при сборке.
- Serilog для консоли, файлов и Discord-логов.
- AngleSharp для HTML; YouTube Data API и Return YouTube Dislike.
- CLIProxyAPI sidecar для OpenAI-совместимого доступа через Codex OAuth.
- ffmpeg/ffprobe, yt-dlp и обязательный для YouTube deno.
- Docker Compose для бота и прокси; Windows-публикация через отдельный publish profile.

## Карта кода

- `src/Program.cs` — состав приложения, загрузка состояния, регистрация модулей и команд, подписки gateway, фоновая диспетчеризация и завершение работы.
- `src/Handlers/MessageHandler.cs` — вход сообщений. Сначала независимо запускаются Telegram/X/YouTube preview, затем сообщение может быть потреблено ChatGPT/медиа-маршрутизацией. Ниже в файле лежит недостижимая старая OpenRouter-логика.
- `src/Handlers/ChatGptSessionHandler.cs` — маршрутизация реплаев и пингов, порядок «медиа-сессия раньше ChatGPT-сессии», сериализация ходов замком сессии.
- `src/Handlers/CustomAiActionHandler.cs` — дешёвые системные гейты, затем классификация через instant-модель и запуск первого подходящего процессора.
- `src/AiActionsProcessors/` — `ConvertMedia`, `DownloadVideo`, `EditProfilePicture`, общий `MediaReply` и реестр процессоров.
- `src/Utils/ChatGptClient.cs` — единственный активный путь к ИИ: запросы, история, изображения, instant-запросы и разбор ответов прокси. `ChatGptClient.Responses.cs` добавляет опциональный Responses API с `web_search` и `image_generation`; при `UseWebSearch: true` он основной, Chat Completions остаётся fallback и путём для instant-запросов.
- `src/Utils/ProcessRunner.cs` — единственная точка запуска внешних процессов; аргументы передаются списком без shell.
- `src/Utils/MediaWorkspace.cs` — один глобальный слот тяжёлой медиа-работы, временный каталог, очистка и бюджет диска.
- `src/Utils/FfmpegRunner.cs`, `MediaPlanParser.cs`, `MediaShrink.cs`, `YtDlpRunner.cs` — типизированный план, белые списки, аргументы, probe, выбор качества и пережатие.
- `src/Utils/SocialPost.cs` и `PostMediaHandler.cs` — общая модель соцпоста, сетевые ограничения, скачивание и Components V2; источники подключаются тонкими обработчиками.
- `src/Handlers/VoiceStatusHandler.cs` — журнал сессий, общие события, таймеры длительности и одиночества.
- `src/Handlers/ChannelRenameWatcher.cs` — отдельный актор на канал, восстановление имён и обход rate limit без блокировки журнала.
- `src/MewoDiscord.DevBot/` — read-only REST-утилита для просмотра фактического содержимого Discord-сообщений; gateway не открывает.
- `src/MewoDiscord.Tests/` — автономные unit/fixture-тесты и отдельные ручные сетевые тесты `АИ_*`.

## Потоки данных и состояние

- Все события Discord выполняются в фоне с последним рубежом логирования; сообщения одного канала сериализуются канальным замком.
- Долгие операции не держат канальный замок: ChatGPT сериализуется замком конкретной сессии, тяжёлые ffmpeg/yt-dlp — единственным `MediaWorkspace`.
- Состояние живёт рядом с исполняемым файлом в `state/`, отдельно от read-only `Files/`:
  - `voice_channels.txt` — исходные имена переименованных каналов;
  - `chatgpt_sessions.txt` и `chatgpt_sessions/{id}.json` — индекс, история и последние изображения;
  - `media_sessions.txt` — привязка уточняющих реплаев к исходному медиа и накопленному плану.
- `StateFiles` используется для атомарной записи файлового состояния.
- `config.ini` и `messages.ini` перечитываются на лету; `UseChatGpt` фиксируется при запуске.
- OpenRouter-код, цензор и старый шуточный чат сохранены, но их точки входа отключены. Новые вызовы должны идти через `ChatGptClient`, а не через старый `AiClient`.

## Правила изменений

1. Перед задачей читать относящийся к ней раздел `CLAUDE.md`: там зафиксированы не только инструкции, но и причины неочевидных решений.
2. Сохранять локальный архитектурный стиль: статические handlers/helpers, небольшие процессоры и общие слои вместо преждевременного переустройства на DI.
3. Пользовательские тексты добавлять через `BotMessages` и `messages.ini`; системные ответы оборачивать через `BotEmbeds`.
4. Комментарии и пользовательские сообщения — на русском. Соблюдать `_camelCase` для приватных полей, PascalCase для приватных констант, обязательные скобки и пустую строку после `}`.
5. Модель не должна формировать командную строку ffmpeg/yt-dlp: только типизированный план, проверка и аргументы, собранные кодом.
6. Для нового custom action нужны ini-файл, процессор, регистрация и запись в соответствующем theory-тесте.
7. При изменении поведения обновлять `CLAUDE.md`; если затронуты запуск, команды или пользовательские возможности — также `README.md`.
8. Не запускать боевого бота, сетевые `АИ_*` тесты или DevBot против реального сервера без отдельной необходимости. Не выводить секреты в логи и ответы.
9. После фичи или исправления до коммита/push самостоятельно запускать `feature-finalize`; явная `/feature-finalize` делает то же самое. Порядок и строгий критерий успеха — в `.agents/skills/feature-finalize/SKILL.md`.

## Проверка

Стандартный автономный прогон из `src/`:

```bash
dotnet test --filter "FullyQualifiedName~Regex_|FullyQualifiedName~Store_|FullyQualifiedName~Telegram_|FullyQualifiedName~X_|FullyQualifiedName~Watcher_|FullyQualifiedName~Gpt_|FullyQualifiedName~Messages_|FullyQualifiedName~Action_|FullyQualifiedName~Mentions_|FullyQualifiedName~Media_|FullyQualifiedName~Events_"
```

Последняя проверка исправления X-перевода: Release-сборка всего решения прошла без ошибок и предупреждений, **429 автономных тестов прошло**. Сетевые `АИ_*` и живой Discord не запускались.

Если SDK 10.0.403 падает с `ArgumentNullException (path1)` внутри NuGet, в окружении процесса нет `ProgramFiles`. Не менять глобальные настройки: запускать через `env 'ProgramFiles=C:\Program Files' 'ProgramFiles(x86)=C:\Program Files (x86)' 'ProgramW6432=C:\Program Files'`. При изолированном `NUGET_PACKAGES` дополнительно использовать `MSBUILDDISABLENODEREUSE=1` и `-nodeReuse:false`. Docker на машине по-прежнему недоступен.

## Небольшие расхождения и хозяйственные наблюдения

- `README.md` отстаёт от `CLAUDE.md`: его фильтр автономных тестов не включает `X_` и `Events_`; в обзоре возможностей не описан X, а в разделе команд не упомянут публичный `/help`.
- В Git отслеживается `src/__pycache__/_trim_helper.cpython-314.pyc`; исходного `_trim_helper.py` и ссылок на него в проекте не найдено. Похоже на случайно закоммиченный артефакт, кандидат на удаление вместе с правилом игнорирования `__pycache__/`.
- Полноценный security-аудит, живые проверки Discord/ChatGPT/yt-dlp и Docker-сборка в рамках первичного анализа не проводились.
