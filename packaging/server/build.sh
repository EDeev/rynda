#!/usr/bin/env bash
# Пакет rynda-server: packaging/server/build.sh <папка> [amd64|arm64] [версия]
# Версия по умолчанию - из Directory.Build.props; своя нужна проверке обновления (packaging/server/test.sh)
set -euo pipefail
cd "$(dirname "$0")/../.."
OUT=$(realpath -m "${1:?нужна папка для пакета}")
ARCH=${2:-amd64}
VERSION=${3:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)}
case "$ARCH" in amd64) RID=linux-x64 ;; arm64) RID=linux-arm64 ;; *) echo "Архитектура: amd64 или arm64" >&2; exit 2 ;; esac
HERE=packaging/server
ROOT=$(mktemp -d)
trap 'rm -rf "$ROOT"' EXIT

dotnet publish src/Rynda.Api -c Release -r "$RID" --self-contained -o "$ROOT/opt/rynda-server" -p:PublishReadyToRun=true -p:DebugType=none \
    -p:SatelliteResourceLanguages=en -p:Version="$VERSION" -v:q -nologo
rm -f "$ROOT"/opt/rynda-server/{appsettings.Development.json,web.config,createdump,*.xml}
install -Dm 644 "$HERE/deb/rynda-server.service" "$ROOT/usr/lib/systemd/system/rynda-server.service"
install -Dm 755 "$HERE/deb/rynda-setup" "$ROOT/usr/sbin/rynda-setup"
for f in rynda-rules.yml rynda-rules.en.yml; do install -Dm 644 "$HERE/$f" "$ROOT/usr/share/rynda-server/$f"; done
find "$ROOT" -type d -exec chmod 755 {} +
find "$ROOT" -type f -exec chmod u=rwX,go=rX {} +
install -d -m 755 "$ROOT/DEBIAN"
for f in preinst postinst prerm postrm; do install -m 755 "$HERE/deb/$f" "$ROOT/DEBIAN/$f"; done
sed -e "s/@VERSION@/$VERSION/" -e "s/@ARCH@/$ARCH/" -e "s/@SIZE@/$(du -sk "$ROOT/opt" | cut -f1)/" "$HERE/deb/control" > "$ROOT/DEBIAN/control"
mkdir -p "$OUT"
fakeroot dpkg-deb --build -Zxz "$ROOT" "$OUT/rynda-server_${VERSION}_${ARCH}.deb" >/dev/null
echo "$OUT/rynda-server_${VERSION}_${ARCH}.deb"
