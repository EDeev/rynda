#!/usr/bin/env bash
# Предпросмотр записки: пересобирает .docx из черновика и переводит его в PDF через LibreOffice в контейнере
# (ставить LibreOffice не нужно). Результат — build/preview/Rynda-coursework.pdf (в git не идёт). Образ собирается
# при первом запуске. Содержание — обычный текст: номера страниц берутся из этого же PDF (toc-pages.py → toc-pages.json,
# файл в git) и записка пересобирается, пока номера не перестанут меняться.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="$here/preview"
image=rynda-docs-office:local
name=Rynda-coursework

docker image inspect "$image" >/dev/null 2>&1 || docker build -q -t "$image" -f "$here/Dockerfile.office" "$here"
mkdir -p "$out"

convert() {
  rm -f "$out/$name.pdf"            # сначала — чтобы при любом сбое ниже не остался прошлый PDF
  TOC_ENTRIES_OUT="$out/toc-entries.json" node "$here/build-docx.mjs" "$@"   # всегда свежий .docx
  cp "$here/../$name.docx" "$out/"
  if ! log=$(docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$out":/work "$image" \
        -env:UserInstallation=file:///tmp/lo --convert-to pdf --outdir /work "/work/$name.docx" 2>&1) \
     || [ ! -s "$out/$name.pdf" ]; then
    echo "✗ LibreOffice не сделал PDF:" >&2
    echo "$log" >&2
    exit 1
  fi
}

# Содержание: до трёх проходов — номера страниц из PDF, пересборка, пока не совпадут с теми, что в записке
for pass in 1 2 3; do
  convert "$@"
  before=$(cat "$here/toc-pages.json" 2>/dev/null || true)
  python3 "$here/toc-pages.py" "$out/$name.pdf" "$out/toc-entries.json" "$here/toc-pages.json" || exit 1
  [ "$before" = "$(cat "$here/toc-pages.json")" ] && break
  [ "$pass" = 3 ] && { echo "✗ номера страниц в содержании не устоялись за 3 прохода" >&2; exit 1; }
  echo "содержание: номера страниц обновлены, пересборка"
done
pages=$(pdfinfo "$out/$name.pdf" 2>/dev/null | awk '/^Pages/ {print $2}' || true)
echo "предпросмотр: $out/$name.pdf${pages:+ — $pages стр.}"

# Страницы текста — от «ВВЕДЕНИЕ» до «СПИСОК ИСПОЛЬЗОВАННЫХ ИСТОЧНИКОВ» (решение владельца: не больше 25)
if command -v pdftotext >/dev/null && [ -n "$pages" ]; then
  intro=""; refs=""
  for p in $(seq 1 "$pages"); do
    t=$(pdftotext -f "$p" -l "$p" -layout "$out/$name.pdf" - 2>/dev/null)
    [ -z "$intro" ] && grep -qE '^\s*ВВЕДЕНИЕ\s*$' <<<"$t" && intro=$p
    [ -n "$intro" ] && [ -z "$refs" ] && grep -qE '^\s*СПИСОК ИСПОЛЬЗОВАННЫХ ИСТОЧНИКОВ\s*$' <<<"$t" && refs=$p
  done
  if [ -n "$intro" ] && [ -n "$refs" ]; then
    text=$((refs - intro))
    if [ "$text" -gt 25 ]; then echo "✗ текст записки: $text стр. — больше 25 (введение — заключение)"; else echo "текст записки: $text стр. из 25 (введение — заключение)"; fi
  fi
fi
