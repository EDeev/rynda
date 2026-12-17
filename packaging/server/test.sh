#!/usr/bin/env bash
# Проверка пакета на чистых системах в Docker (контейнер с systemd): установка, мастер, вход, обновление, возврат прежней
# версии, сломанное обновление, удаление. Нужен Docker и доступ в интернет, идёт по несколько минут на систему.
#   packaging/server/test.sh                    Debian 12 и 13, Ubuntu 22.04, 24.04 и 26.04
#   packaging/server/test.sh debian:13          одна система
set -euo pipefail
cd "$(dirname "$0")/../.."
IMAGES=("$@")
[[ ${#IMAGES[@]} -gt 0 ]] || IMAGES=(debian:12 debian:13 ubuntu:22.04 ubuntu:24.04 ubuntu:26.04)
WORK=$(mktemp -d)
NAME=rynda-package-test
trap 'docker rm -f "$NAME" >/dev/null 2>&1; rm -rf "$WORK"' EXIT

echo "== Сборка: нынешняя версия, следующая и сломанная"
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
OLD=$(packaging/server/build.sh "$WORK/deb" amd64)
NEW=$(packaging/server/build.sh "$WORK/deb" amd64 "$VERSION+next")
# Сломанная: программа цела, а служба не запускается - как при неудачной миграции базы
dpkg-deb -R "$NEW" "$WORK/broken"
sed -i 's:^ExecStart=.*:ExecStart=/bin/false:' "$WORK/broken/usr/lib/systemd/system/rynda-server.service"
sed -i "s/^Version: .*/Version: $VERSION+next2/" "$WORK/broken/DEBIAN/control"
BROKEN="$WORK/deb/rynda-server_broken_amd64.deb"
fakeroot dpkg-deb --build -Zgzip "$WORK/broken" "$BROKEN" >/dev/null
chmod -R a+rX "$WORK"

in_box() { docker exec "$NAME" "$@"; }
fail() { echo "✗ $1"; in_box sh -c 'journalctl -u rynda-server -n 30 --no-pager; tail -30 /var/log/rynda-setup.log' || true; exit 1; }
install_deb() { in_box sh -c "DEBIAN_FRONTEND=noninteractive apt-get install -y -q --allow-downgrades /deb/$(basename "$1") 2>&1" | tee "$WORK/apt.log" | grep -aE '✓|✗|!|rynda-setup|error' || true; }
sql() { in_box runuser -u postgres -- psql -d rynda -tAqXc "$1"; }
api() { in_box curl -fsS -m 5 "http://127.0.0.1:8791/rynda/api/$1"; }
running() { in_box sh -c 'readlink /proc/$(systemctl show -p MainPID --value rynda-server)/exe'; }

for image in "${IMAGES[@]}"; do
    echo; echo "== $image"
    tag="rynda-systemd:${image//:/-}"
    docker build -q -t "$tag" - >/dev/null <<DOCKER
FROM $image
RUN apt-get update -q && DEBIAN_FRONTEND=noninteractive apt-get install -y -q --no-install-recommends systemd systemd-sysv dbus ca-certificates curl procps >/dev/null
RUN rm -f /usr/sbin/policy-rc.d /lib/systemd/system/multi-user.target.wants/getty*
STOPSIGNAL SIGRTMIN+3
CMD ["/sbin/init"]
DOCKER
    docker rm -f "$NAME" >/dev/null 2>&1 || true
    # Сервис уведомлений в проверке не участвует: ключи у настоящего посредника брать незачем
    docker run -d --name "$NAME" -e Relay__Url=http://127.0.0.1:9/ --hostname home --privileged --cgroupns=private --tmpfs /run --tmpfs /run/lock -v "$WORK/deb:/deb:ro" "$tag" >/dev/null
    for _ in $(seq 30); do in_box systemctl is-system-running 2>/dev/null | grep -qE 'running|degraded' && break; sleep 1; done

    install_deb "$OLD"
    in_box rynda-setup --yes > "$WORK/setup.log" || { cat "$WORK/setup.log"; fail "мастер"; }
    grep -q '#' "$WORK/setup.log" || fail "мастер не напечатал код"
    in_box rynda-setup check || fail "проверка после установки"
    in_box rynda-setup --yes >/dev/null || fail "повторный запуск мастера"
    in_box sh -c 'cp /etc/rynda/server.json /tmp/was; rynda-setup </dev/null' >/dev/null && fail "прерванный мастер сказал, что всё хорошо"
    in_box sh -c 'cmp /tmp/was /etc/rynda/server.json' || fail "прерванный мастер изменил настройки"
    for _ in $(seq 40); do in_box sh -c "curl -fsS 'http://127.0.0.1:9090/api/v1/query?query=up' | grep -q node_rynda" && break; sleep 5; done
    in_box sh -c "curl -fsS 'http://127.0.0.1:9090/api/v1/query?query=up' | grep -q node_rynda" || fail "Prometheus не опрашивает этот сервер"
    in_box promtool check rules /usr/share/rynda-server/rynda-rules.yml >/dev/null || fail "правила алертов не подходят здешнему Prometheus"

    echo "-- английский"
    in_box rynda-setup --yes --lang en > "$WORK/setup.log" || { cat "$WORK/setup.log"; fail "мастер на английском"; }
    in_box rynda-setup check >> "$WORK/setup.log" || fail "проверка на английском"
    if grep -P '[А-Яа-яЁё]' "$WORK/setup.log"; then fail "в английском мастере остался русский текст"; fi
    grep -q 'rynda-rules.en.yml' <<<"$(in_box promtool check config /etc/prometheus/prometheus.yml)" || fail "правила алертов не на английском"
    in_box rynda-setup --yes --lang ru >/dev/null || fail "возврат к русскому"

    echo "-- обновление"
    sql "INSERT INTO settings (key, value, version, updated_at) VALUES ('test.before', '1', 1, now())" || fail "запись в базу"
    install_deb "$NEW"
    api health >/dev/null || fail "после обновления служба не отвечает"
    # Следующая версия завела бы свою таблицу: при возврате её быть не должно
    in_box runuser -u rynda -- psql -d rynda -qXc "CREATE TABLE from_next (id int); INSERT INTO settings (key, value, version, updated_at) VALUES ('test.after', '1', 1, now())"

    echo "-- возврат"
    in_box sh -c 'echo д | rynda-setup rollback' || fail "возврат"
    [[ "$(running)" == /var/backups/rynda/previous/* ]] || fail "работает не прежняя версия: $(running)"
    [[ "$(sql "SELECT string_agg(key, ',') FROM settings WHERE key LIKE 'test.%'")" == test.before ]] || fail "база не та, что до обновления"
    [[ -z "$(sql "SELECT to_regclass('from_next')")" ]] || fail "таблица новой версии осталась"
    in_box rynda-setup check || fail "проверка после возврата"
    in_box rynda-setup upgrade || fail "переход на новую после возврата"
    [[ "$(running)" == /opt/rynda-server/* ]] || fail "после перехода работает не новая версия"

    sum=$(in_box sha256sum /var/backups/rynda/before-upgrade.dump)
    in_box rynda-setup upgrade | grep -q 'уже в работе' || fail "повторный upgrade"
    [[ "$(in_box sha256sum /var/backups/rynda/before-upgrade.dump)" == "$sum" ]] || fail "повторный upgrade испортил копию базы"

    echo "-- обновление, когда копия базы не выходит"
    in_box sh -c 'mv /usr/bin/pg_dump /usr/bin/pg_dump.away'
    install_deb "$OLD"
    api health >/dev/null || fail "без копии базы служба не отвечает"
    [[ "$(running)" == /var/backups/rynda/previous/* ]] || fail "без копии базы запущена другая версия"
    in_box sh -c 'mv /usr/bin/pg_dump.away /usr/bin/pg_dump'

    echo "-- сломанное обновление"
    install_deb "$BROKEN"
    api health >/dev/null || fail "после сломанного обновления служба не отвечает"
    [[ "$(running)" == /var/backups/rynda/previous/* ]] || fail "после сломанного обновления работает не прежняя версия"
    install_deb "$NEW"
    [[ "$(running)" == /opt/rynda-server/* ]] || fail "исправленная версия не заработала"
    in_box rynda-setup check || fail "проверка после исправленной версии"

    echo "-- удаление"
    in_box apt-get purge -y -q rynda-server >/dev/null 2>&1 || fail "удаление"
    in_box sh -c '! test -e /etc/rynda/server.json && ! systemctl is-active -q rynda-server' || fail "после удаления что-то осталось"
    echo "✓ $image"
done
echo; echo "✓ Пакет проверен: ${IMAGES[*]}"
