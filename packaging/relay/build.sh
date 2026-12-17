#!/usr/bin/env bash
# Посредник уведомлений одним файлом: packaging/relay/build.sh <папка>
# Машинный код привязывается к системной библиотеке той системы, где собран, поэтому собираем в контейнере с самой старой из нужных
# (Ubuntu 22.04). Нужен Docker и .NET SDK в ~/.dotnet.
set -euo pipefail
cd "$(dirname "$0")/../.."
OUT=$(realpath -m "${1:?нужна папка}")
mkdir -p "$OUT"
docker build -q -t rynda-aot:22.04 - >/dev/null <<'DOCKER'
FROM ubuntu:22.04
RUN apt-get update -q && DEBIAN_FRONTEND=noninteractive apt-get install -y -q --no-install-recommends clang zlib1g-dev libicu70 ca-certificates >/dev/null
DOCKER
# Исходники - копией: сборка в контейнере не должна оставить в рабочей папке свои obj и bin
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
git ls-files -z -- src/Rynda.Push src/Rynda.Relay Directory.Build.props Directory.Packages.props global.json | xargs -0 cp --parents -t "$WORK"
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 -e NuGetAudit=false -e NUGET_PACKAGES=/nuget \
    -v "${DOTNET_ROOT:-$HOME/.dotnet}:/dotnet:ro" -v "$HOME/.nuget/packages:/nuget" -v "$WORK:/src" -v "$OUT:/out" -w /src rynda-aot:22.04 \
    /dotnet/dotnet publish src/Rynda.Relay -c Release -r linux-x64 -o /out -v:q -nologo
rm -f "$OUT"/*.dbg "$OUT"/*.pdb "$OUT"/appsettings*.json "$OUT"/*.staticwebassets*.json "$OUT"/web.config
ls -la "$OUT"
