#!/bin/sh
set -eu

revision=${1:-}
if ! printf '%s\n' "$revision" | grep -Eq '^[0-9a-f]{40}$'; then
    echo "Expected a full Git commit SHA" >&2
    exit 2
fi

exec 9>.git/mewo-deploy.lock
flock -n 9

export MEWO_IMAGE="ghcr.io/drizzle-mizzle/mewodiscord:$revision"

now() { date +%s%3N; }

start=$(now)
docker compose -f docker-compose.yml -f compose.registry.yml pull --policy missing mewo-bot
pulled=$(now)
test "$(docker image inspect -f '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$MEWO_IMAGE")" = "$revision"
docker compose -f docker-compose.yml -f compose.registry.yml up -d --force-recreate --no-deps --no-build --pull never mewo-bot
started=$(now)
printf 'PullMs=%s\nRecreateMs=%s\n' "$((pulled - start))" "$((started - pulled))"
