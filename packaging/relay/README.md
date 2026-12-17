# Посредник уведомлений

Отправляет уведомления в Firebase за установки Rynda, у которых нет своего ключа Firebase. Код в `src/Rynda.Relay`, у пользователей
Rynda он не ставится: работает один, на `https://lightearth.ru/rynda/push/`.

Что он видит: токен телефона в Firebase, срок уведомления, порядковый номер события и закрытый текст. Ключ от текста есть только у сервера человека и у его
телефона. На диске лежат `relay.secret` (им подписаны ключи установок) и `blocked.txt` (отозванные). Адреса серверов нужны для
предела на новые ключи и живут в памяти сутки.

| Запрос | Что делает |
| --- | --- |
| `POST /v1/installations` | Выдаёт ключ установки. До 10 в сутки с одного адреса |
| `POST /v1/push` | Отправляет одно уведомление: `token`, `ttl`, `sealed` (закрытый текст) и `id` (номер события), хотя бы одно из двух |
| `GET /health` | Жив ли |
| `GET /metrics` | Счётчики для Prometheus, наружу не отдаётся |

Пределы: 200 уведомлений в час и 1000 в сутки на установку, 200 в час на телефон. Меняются переменными `Limits__PerInstallationHour`,
`Limits__PerInstallationDay`, `Limits__PerPhoneHour`, `Limits__NewPerAddressDay`, `Limits__NewPerDay`.

## Установка

```sh
packaging/relay/build.sh artifacts/relay          # один файл rynda-relay под Ubuntu 22.04 и новее
```

На сервере: пользователь `useradd --system --no-create-home --shell /usr/sbin/nologin rynda-relay`, файл в `/usr/local/bin/`,
`rynda-relay.service` в `/etc/systemd/system/`, ключ сервисного аккаунта в `/etc/rynda-relay/firebase.json` (640,
`root:rynda-relay`), в `/etc/rynda-relay/relay.env` строка `Firebase__ProjectId=...`. Затем `systemctl enable --now rynda-relay`. В Caddy, в блок сайта:

```caddyfile
@rynda_push path /rynda/push/v1/* /rynda/push/health
log_skip @rynda_push   # адреса серверов в журнал сайта не попадают
handle @rynda_push {
	uri strip_prefix /rynda/push
	reverse_proxy 127.0.0.1:8795
}
```

Отозвать установку: номер есть в журнале (`journalctl -u rynda-relay`), его строкой дописать в
`/var/lib/rynda-relay/blocked.txt`. Подействует через десять секунд, перезапуск не нужен.
