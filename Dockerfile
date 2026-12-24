FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /build

FROM build AS audio-models
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /models
COPY scripts/audio-models.sh ./
RUN sh audio-models.sh . && rm audio-models.sh

FROM build AS publish
ARG TARGETARCH
COPY src/Directory.Build.props ./
COPY src/MewoDiscord/MewoDiscord.csproj MewoDiscord/
RUN case "$TARGETARCH" in \
      amd64) echo linux-x64 ;; arm64) echo linux-arm64 ;; *) exit 1 ;; \
    esac >/tmp/dotnet-rid \
    && dotnet restore MewoDiscord/MewoDiscord.csproj -r "$(cat /tmp/dotnet-rid)" -p:SelfContained=false -p:UseAppHost=false

COPY .editorconfig ./
COPY src/MewoDiscord/ MewoDiscord/
COPY src/Files/ Files/
RUN dotnet publish MewoDiscord/MewoDiscord.csproj -c Release -r "$(cat /tmp/dotnet-rid)" \
      --no-self-contained -p:UseAppHost=false -o /app --no-restore \
    && mkdir /release \
    && mv /app/MewoDiscord.* /app/Files /release/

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

RUN mkdir -p /media

COPY --from=audio-models /models ./models
COPY --from=publish /app ./
COPY --from=publish /release ./

# Проверяем загрузку обеих нативных библиотек без подключения к Discord.
RUN ffmpeg -v error -f lavfi -i "sine=f=500:duration=2" -ar 16000 -f f32le /tmp/tone.raw \
    && dotnet MewoDiscord.dll --analyze-audio /tmp/tone.raw /app/models on | grep -q "no speech detected, sound events estimated" \
    && rm /tmp/tone.raw \
    && ffmpeg -v error -f lavfi -i "sine=f=500:duration=5" -ar 16000 -f f32le - \
        | python3 -I -B Files/recognize_music.py --self-test

ENTRYPOINT ["dotnet", "MewoDiscord.dll"]
