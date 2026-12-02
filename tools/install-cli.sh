#!/bin/bash
# Установка или обновление командной строки rynda на этом компьютере (Linux): самодостаточная сборка (.NET ставить
# не нужно) в ~/.local/opt/rynda и ссылка ~/.local/bin/rynda. Запуск из корня репозитория: tools/install-cli.sh
set -euo pipefail
cd "$(dirname "$0")/.."
dest="$HOME/.local/opt/rynda"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
# IncludeNativeLibrariesForSelfExtract — нативная библиотека SQLite (кеш) внутри единого файла; без неё кеш не открывался
dotnet publish src/Rynda.Cli -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$tmp" -v q
[ -x "$tmp/rynda" ] || { echo "✗ сборка не дала rynda" >&2; exit 1; }
mkdir -p "$dest" "$HOME/.local/bin"
install -m 755 "$tmp/rynda" "$dest/rynda"
ln -sfn "$dest/rynda" "$HOME/.local/bin/rynda"
echo "✓ $("$HOME/.local/bin/rynda" --version) — $HOME/.local/bin/rynda"
case ":$PATH:" in *":$HOME/.local/bin:"*) ;; *) echo "  ~/.local/bin нет в PATH — добавьте в ~/.profile: export PATH=\"\$HOME/.local/bin:\$PATH\"";; esac
