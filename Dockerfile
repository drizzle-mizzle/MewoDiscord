FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /build

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates unzip \
    && rm -rf /var/lib/apt/lists/*

# Для ARM64 нужны yt-dlp_linux_aarch64 и deno-aarch64-unknown-linux-gnu.
ARG YTDLP_VERSION=2026.08.19
RUN curl -fsSL -o /usr/local/bin/yt-dlp \
        "https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/yt-dlp_linux" \
    && chmod 0755 /usr/local/bin/yt-dlp \
    && /usr/local/bin/yt-dlp --version

ARG DENO_VERSION=v2.9.5
RUN curl -fsSL -o /tmp/deno.zip \
        "https://github.com/denoland/deno/releases/download/${DENO_VERSION}/deno-x86_64-unknown-linux-gnu.zip" \
    && unzip -q -o /tmp/deno.zip -d /usr/local/bin \
    && rm /tmp/deno.zip \
    && chmod 0755 /usr/local/bin/deno

FROM build AS audio-models
WORKDIR /models
COPY scripts/audio-models.sh ./
RUN sh audio-models.sh . && rm audio-models.sh

FROM build AS publish
COPY src/Directory.Build.props ./
COPY src/MewoDiscord/MewoDiscord.csproj MewoDiscord/
RUN dotnet restore MewoDiscord/MewoDiscord.csproj

COPY .editorconfig ./
COPY src/MewoDiscord/ MewoDiscord/
COPY src/Files/ Files/
RUN dotnet publish MewoDiscord/MewoDiscord.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg fonts-dejavu-core libgomp1 python3 \
    && rm -rf /var/lib/apt/lists/*

FROM runtime AS shazam
RUN apt-get update \
    && apt-get install -y --no-install-recommends python3-venv \
    && python3 -m venv /opt/shazam \
    && /opt/shazam/bin/pip install --no-cache-dir --no-compile --only-binary=:all: shazamio==0.9.0 \
    && /opt/shazam/bin/pip uninstall -y pip

FROM runtime
COPY --from=shazam /opt/shazam /opt/shazam
ENV PATH="/opt/shazam/bin:$PATH"

COPY --from=build /usr/local/bin/yt-dlp /usr/local/bin/yt-dlp
COPY --from=build /usr/local/bin/deno /usr/local/bin/deno

# В образе выполнения проверяем доступность динамических библиотек.
RUN deno --version && yt-dlp --version

RUN mkdir -p /media

COPY --from=audio-models /models ./models
COPY --from=publish /app ./

# Проверяем загрузку обеих нативных библиотек без подключения к Discord.
RUN ffmpeg -v error -f lavfi -i "sine=f=500:duration=2" -ar 16000 -f f32le /tmp/tone.raw \
    && dotnet MewoDiscord.dll --analyze-audio /tmp/tone.raw /app/models on | grep -q "no speech detected, sound events estimated" \
    && rm /tmp/tone.raw \
    && ffmpeg -v error -f lavfi -i "sine=f=500:duration=5" -ar 16000 -f f32le - \
        | python3 -I -B Files/recognize_music.py --self-test

ENTRYPOINT ["dotnet", "MewoDiscord.dll"]
