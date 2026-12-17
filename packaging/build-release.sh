#!/usr/bin/env bash
# Выпуск Rynda: файлы для установки в artifacts/release/<версия>/
#   rynda-<версия>-android.apk      — Android 8+, подпись своим ключом (обновления ставятся поверх)
#   rynda_<версия>_amd64.deb        — Linux x64 (Ubuntu, Debian): приложение, команда rynda, ярлык в меню
#   rynda-<версия>-windows-setup.exe — Windows 10/11 x64: установщик NSIS (ярлыки, удаление через «Приложения»)
#   rynda-server_<версия>_amd64.deb — серверная часть для Debian и Ubuntu: API и мастер rynda-setup
# и SHA256SUMS. Версия — из Directory.Build.props.
#
# Нужно: .NET 10 SDK с модулем android, dpkg-deb, fakeroot, makensis (sudo apt install nsis), python3 + Pillow.
# Ключ подписи Android — снаружи репозитория:
#   RYNDA_KEYSTORE=/путь/к/rynda-release.keystore RYNDA_KEYSTORE_PASS=… packaging/build-release.sh
# Без ключа (RYNDA_KEYSTORE не задан) Android пропускается, остальное собирается.
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Версия «$VERSION» не X.Y.Z" >&2; exit 1; }
OUT="artifacts/release/$VERSION"
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
rm -rf "$OUT"
mkdir -p "$OUT"
echo "Rynda $VERSION → $OUT"

# ---------- Android ----------
if [[ -n "${RYNDA_KEYSTORE:-}" ]]; then
    : "${RYNDA_KEYSTORE_PASS:?нужен пароль ключа в RYNDA_KEYSTORE_PASS}"
    [[ -f "$RYNDA_KEYSTORE" ]] || { echo "Нет файла ключа $RYNDA_KEYSTORE" >&2; exit 1; }
    echo "== Android"
    # С чистого листа: иначе publish возьмёт APK, уже подписанный отладочным ключом (например, после ./checks.sh)
    rm -rf src/Rynda.App.Android/bin/Release src/Rynda.App.Android/obj/Release
    dotnet publish src/Rynda.App.Android -c Release -f net10.0-android -o "$WORK/android" \
        -p:AndroidKeyStore=true -p:AndroidSigningKeyStore="$(realpath "$RYNDA_KEYSTORE")" -p:AndroidSigningKeyAlias=rynda \
        -p:AndroidSigningStorePass=env:RYNDA_KEYSTORE_PASS -p:AndroidSigningKeyPass=env:RYNDA_KEYSTORE_PASS -v:q -nologo
    cp "$WORK"/android/*-Signed.apk "$OUT/rynda-$VERSION-android.apk"
    # Подпись — своим ключом, не отладочным: иначе обновление поверх установленного выпуска не встанет
    APKSIGNER=$(ls -d "${ANDROID_HOME:-$HOME/Android/Sdk}"/build-tools/*/apksigner 2>/dev/null | sort -V | tail -1)
    if [[ -n "$APKSIGNER" ]]; then
        signer=$("$APKSIGNER" verify --print-certs "$OUT/rynda-$VERSION-android.apk" | sed -n 's/^Signer #1 certificate DN: //p')
        [[ "$signer" != *"Android Debug"* && -n "$signer" ]] || { echo "APK подписан не тем ключом: «$signer»" >&2; exit 1; }
        echo "   подпись: $signer"
    fi
else
    echo "== Android пропущен: не задан RYNDA_KEYSTORE"
fi

# ---------- компьютер: приложение и команда rynda в одной папке (общая среда .NET внутри) ----------
publish_desktop() {
    local rid=$1 dir=$2
    dotnet publish src/Rynda.App.Desktop -c Release -r "$rid" --self-contained -o "$dir" -p:DebugType=none -v:q -nologo
    dotnet publish src/Rynda.Cli -c Release -r "$rid" --self-contained -o "$dir" -p:DebugType=none -v:q -nologo
}

# ---------- Linux .deb ----------
echo "== Linux"
DEB="$WORK/deb"
publish_desktop linux-x64 "$DEB/opt/rynda"
mkdir -p "$DEB/DEBIAN" "$DEB/usr/bin" "$DEB/usr/share/applications"
ln -s /opt/rynda/rynda "$DEB/usr/bin/rynda"
# Окно запускается сценарием, а не ссылкой: своя HarfBuzz приложения подгружается раньше системной. Иначе при первом
# запуске, пока fontconfig строит кэш шрифтов, вызовы двух разных HarfBuzz смешиваются и окно падает
# (free(): invalid pointer в hb_font_create)
cat > "$DEB/usr/bin/rynda-app" <<'SH'
#!/bin/sh
LD_PRELOAD="/opt/rynda/libHarfBuzzSharp.so${LD_PRELOAD:+:$LD_PRELOAD}" exec /opt/rynda/Rynda.Desktop "$@"
SH
chmod 755 "$DEB/usr/bin/rynda-app"
cp packaging/linux/su.deev.rynda.desktop "$DEB/usr/share/applications/"
# Значки меню — из rynda.ico (там есть 16…256 px)
python3 - "$DEB" <<'PY'
import os, sys
from PIL import Image
root = sys.argv[1]
ico = Image.open("src/Rynda.App/Assets/rynda.ico")
for size in (16, 24, 32, 48, 64, 128, 256):
    ico.size = (size, size)
    d = f"{root}/usr/share/icons/hicolor/{size}x{size}/apps"
    os.makedirs(d, exist_ok=True)
    ico.copy().convert("RGBA").save(f"{d}/su.deev.rynda.png")
PY
# Права как у системных пакетов: папки 755, файлы без записи для группы и остальных
find "$DEB" -type d -exec chmod 755 {} +
find "$DEB" -type f -exec chmod go-w {} +
SIZE=$(du -sk "$DEB/opt" | cut -f1)
sed -e "s/@VERSION@/$VERSION/" -e "s/@SIZE@/$SIZE/" packaging/linux/control > "$DEB/DEBIAN/control"
fakeroot dpkg-deb --build -Zxz "$DEB" "$OUT/rynda_${VERSION}_amd64.deb" >/dev/null

# ---------- Windows: установщик ----------
echo "== Windows"
publish_desktop win-x64 "$WORK/win/app"
# Список установленного для удаления: только свои файлы, папки — лишь пустые (чужое в папке установки не трогаем)
python3 - "$WORK/win/app" "$WORK/win/uninstall-files.nsh" "$WORK/win/uninstall-dirs.nsh" <<'PY'
import os, sys
root, out_files, out_dirs = sys.argv[1], sys.argv[2], sys.argv[3]
files, dirs = [], []
for base, subdirs, names in os.walk(root):
    rel = os.path.relpath(base, root)
    if rel != ".": dirs.append(rel)
    files += [os.path.normpath(os.path.join(rel, n)) for n in names]
win = lambda p: p.replace("/", "\\")
with open(out_files, "w", encoding="utf-8") as f:   # уже удалённое (повторное удаление) пропускается, не считаясь ошибкой
    for p in sorted(files):
        f.write(f'IfFileExists "$INSTDIR\\{win(p)}" 0 +2\n  Delete "$INSTDIR\\{win(p)}"\n')
with open(out_dirs, "w", encoding="utf-8") as f:
    for d in sorted(dirs, key=lambda d: -d.count(os.sep)): f.write(f'RMDir "$INSTDIR\\{win(d)}"\n')
PY
makensis -V2 -DVERSION="$VERSION" -DSOURCE="$WORK/win/app" \
    -DUNINSTALL_FILES="$WORK/win/uninstall-files.nsh" -DUNINSTALL_DIRS="$WORK/win/uninstall-dirs.nsh" \
    -DOUTFILE="$(realpath "$OUT")/rynda-$VERSION-windows-setup.exe" -DICON="$(realpath src/Rynda.App/Assets/rynda.ico)" \
    packaging/windows/rynda.nsi

# ---------- серверная часть ----------
echo "== Сервер"
packaging/server/build.sh "$OUT" amd64 >/dev/null

# ---------- контрольные суммы ----------
(cd "$OUT" && sha256sum -- * > SHA256SUMS)
echo "Готово:"
ls -lh "$OUT"
