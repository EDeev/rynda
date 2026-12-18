# Rynda

[Русский](README.md) · **English**

Rynda shows the state of your own servers, services and websites on desktop and phone, and notifies you when something
stops working.

**Status:** a 2026 coursework project, still developed · release 2.1.0 · [lightearth.ru/rynda](https://lightearth.ru/rynda)

**Coursework report (in Russian):** [Word](docs/coursework/Rynda-coursework.docx) · [PDF](docs/coursework/Rynda-coursework.pdf) · [all coursework materials](docs/coursework/)

![Rynda on a phone](docs/screenshots/en/phone-main.png)

**Stack:** C# · .NET 10 · Avalonia 12 · LiveCharts2 · CommunityToolkit.Mvvm · ASP.NET Core · Entity Framework Core · PostgreSQL · SQLite · SignalR · Firebase Cloud Messaging

## Features

- Servers: availability, CPU, memory, disk, swap, load, temperature, uptime. Charts for an hour, a day, a week and a
  month.
- Services and websites: current state, 30-day availability by day, downtime intervals, response time, certificate
  expiry.
- PostgreSQL, MySQL, MariaDB, Redis and Valkey databases: whether they respond, response time, connections, size. Databases that
  already have an exporter in Prometheus show up on their own.
- A searchable catalog of websites and admin panels.
- Alertmanager alerts: active ones, history, rules and silences for maintenance.
- Incident history with filters and a timeline of each outage. Gaps in monitoring are shown in the timeline.
- Notifications: on Android through Firebase Cloud Messaging, including when the phone is in deep sleep; on desktop as
  system notifications. Categories, switches and quiet hours are set on each device.
- Offline mode: the last received state, with the time it was received.
- `.rynda` snapshots: data and the open screen in one file. A snapshot opens offline in the app (Ctrl+O) and in the
  terminal (`rynda snapshot show`).
- Light and dark themes, interface scaling, hotkeys: 1-7 for sections, R or F5 to refresh, Esc, F1.
- The `rynda` command: the same data in the terminal, `rynda watch`, `rynda snapshot`, JSON output.
- English and Russian. Russian is the default. To switch, press "English" on the sign-in screen or open settings and choose the
  language there; in the terminal run `rynda language en` or add `--lang en`.

## Quick start

Builds are in [GitHub releases](https://github.com/EDeev/rynda/releases) and on the
[project page](https://lightearth.ru/rynda), with `SHA256SUMS`.

| Platform | File | Install |
| --- | --- | --- |
| Ubuntu, Debian | `rynda_2.1.0_amd64.deb` | `sudo apt install ./rynda_2.1.0_amd64.deb`; adds Rynda to the menu and the `rynda` command |
| Windows 10 and 11 | `rynda-2.1.0-windows-setup.exe` | Installer with shortcuts, uninstall from Apps |
| Android 8 and later | `rynda-2.1.0-android.apk` | Install the APK; updates install over it |

The app starts in Russian: press "English" on the sign-in screen to switch. "View demo" there opens the app without a server. To watch your own
servers, install [the `rynda-server` package](#install-on-your-server) on one of them: the first charts appear a few minutes later.

```sh
rynda login rynda.example.org#4K7M-92XD   # sign in to your own server with a connect code
rynda              # summary: servers, services, certificates, alerts
rynda watch        # refresh the summary every 15 seconds until Ctrl+C
rynda --help       # all commands
```

## Screenshots

![Phone sections: databases, one database, websites, settings](docs/screenshots/en/phone-more.png)

![Desktop window: all servers](docs/screenshots/en/desktop-servers.png)

![Desktop window: one server](docs/screenshots/en/desktop-server.png)

![Desktop window: a database](docs/screenshots/en/desktop-database.png)

## How it works

```text
 Desktop (Linux, Windows)  Android  rynda (CLI)
          \                 |          /
           └──── HTTPS: own Rynda API (ASP.NET Core) ──────┐
                      │            │            │          │
                 Prometheus   Alertmanager  PostgreSQL    FCM
```

Clients talk only to Rynda's own API. The API reads metrics from Prometheus and alerts from Alertmanager, stores the
catalog, events and incidents in PostgreSQL and sends notifications. The model and rules live in shared libraries, so
the server and the clients compute thresholds and summaries with the same code.

| Project | Contents |
| --- | --- |
| `src/Rynda.Core` | Model and rules: thresholds, summaries, incidents. No UI, no network |
| `src/Rynda.Client` | API client, cache, offline mode, settings, notification policy |
| `src/Rynda.Api` | API: monitoring, alerts, notifications, catalog, incidents |
| `src/Rynda.App` | Shared Avalonia UI, launched by `Rynda.App.Desktop` and `Rynda.App.Android` |
| `src/Rynda.Cli` | The `rynda` command |
| `src/Rynda.Push`, `src/Rynda.Relay` | Sending to Firebase and the notification relay |
| `tests/Rynda.Tests` | 800 tests on xUnit v3; API tests run against PostgreSQL in Docker |
| `tools/Rynda.Snap` | Headless Avalonia screenshots |
| `packaging/` | Release build: APK, `.deb`, NSIS installer, the `rynda-server` package |

More (in Russian):

- [Coursework report source](docs/coursework/report/) by chapter: analysis, design, implementation and testing.
- [API contract](docs/api-design.md).
- [Jupyter notebook](docs/coursework/demo/rynda-demo.ipynb) with `rynda` examples and saved output.
- [Interactive interface mockup](docs/design/karman/) on anonymized data.
- [The "Arc" logo](docs/design/logo/): variants and animation.

## Install on your server

The server part is a package for Debian 12 and 13 or Ubuntu 22.04, 24.04 and 26.04 (x64), no Docker needed. Download
`rynda-server_<version>_amd64.deb` from [releases](https://github.com/EDeev/rynda/releases) and run on the server:

```sh
sudo apt install ./rynda-server_2.1.0_amd64.deb
sudo rynda-setup
```

You need 1 GB of memory and 3 GB of free disk space: chart history takes up to 2 GB. The wizard first asks for a language (type 2 for English), then goes through four steps and checks every answer:

1. **Database for Rynda itself.** It finds PostgreSQL on this server and creates a separate database there, installs it from the
   system packages, or connects to a database on another server.
2. **Charts and alerts.** It connects to your Prometheus and Alertmanager or installs and configures them. Your own Prometheus
   settings stay yours: the wizard shows a block to paste once.
3. **Address for the app.** With a domain, Caddy gets a certificate; if a web server is already there, the wizard prints settings
   for it. Without a domain Rynda creates its own certificate, and the app recognises it by the fingerprint in the connect code.
4. **Phone notifications.** Whether to send them through the Rynda service. Without it they arrive only while the app is open.

At the end it prints a QR and a connect code valid for 15 minutes. Scan the QR with your phone or paste the code on the sign-in
screen and choose a password. The first server is already in the list. A second device needs the address and the password, or
a new code.

| Command on the server | What it does |
| --- | --- |
| `sudo rynda-setup` | The wizard; run it again any time, previous answers are kept |
| `sudo rynda-setup --lang ru` | The wizard and later server messages in Russian |
| `sudo rynda-setup code` | A code for one more device |
| `sudo rynda-setup check` | Checks the service, database, Prometheus, Alertmanager and address |
| `sudo rynda-setup password` | Forgot the password: a temporary one for 24 hours, all devices sign out |
| `sudo rynda-setup prometheus` | The block for `prometheus.yml` with a new token |
| `sudo rynda-setup rollback` | Returns the version and database from before the update. Back to the new one: `sudo rynda-setup upgrade` |

To update, run the same `apt install` with the new file. The previous version and a copy of the database are saved to
`/var/backups/rynda` first. If the new version does not start, the previous one comes back by itself.

The service keeps about 100 MB in memory, uses 0.3 % of one core when idle and takes 135 MB on disk. If the wizard installed
everything, a fresh Prometheus, Alertmanager and `node_exporter` add about 60 MB of memory, PostgreSQL 50 MB.

Settings are in `/etc/rynda/server.json`, environment variables override the file (write `__` instead of `:` in names):

| Setting | Sets |
| --- | --- |
| `ConnectionStrings:Rynda` | PostgreSQL connection string |
| `Prometheus:Url`, `Prometheus:Token` | Prometheus address and token, if it is protected. Default: `http://127.0.0.1:9090/` |
| `Prometheus:ServerLabel` | Label that tells servers apart. Default: `server`, or `instance` if there is none |
| `Prometheus:Server` | Code of the server Prometheus itself runs on (targets at 127.0.0.1 belong to it) |
| `Alertmanager:Url`, `Alertmanager:Token` | Alertmanager address and token, if it is protected. With a token, plain `http` only on the same server |
| `Secrets:KeyFile` | Key file for database passwords, created automatically |
| `Config:Path` | Where `rynda.yml` is. Default: `/etc/rynda/rynda.yml` |
| `Names:Services:<job>` | Your own service name: `"Names": {"Services": {"shop_api": "Shop"}}` |
| `Firebase:ProjectId`, `Firebase:ServiceAccountFile` | Firebase project and path to the service account file |

### Phone notifications

Android receives notifications through Firebase, and only the author of the app has the key to it. So your server passes a notification
to the relay at `https://lightearth.ru/rynda/push/`, and the relay sends it to Firebase. The relay and Google see that there was a
notification and its sequence number, but not what it says: the text is encrypted (AES-256-GCM) with a key known only to your server and your phone. The relay
does not store texts, phone tokens or server addresses. Its code is in `src/Rynda.Relay`.

The limit is 200 notifications per hour for one installation. Turn it on or off and send a test one in the app settings, section
"Monitoring". If you build the app yourself with your own Firebase project, set `Firebase:ProjectId` and
`Firebase:ServiceAccountFile`, and notifications go directly.

### What to watch

Sites, ports, servers and links are added with the "Add" button in the app, with a command or with a file. Rynda
checks sites and ports itself, so you do not need `blackbox_exporter`. A server you want to watch needs `node_exporter`:
`sudo apt install prometheus-node-exporter`.

If you have your own Prometheus, connect Rynda to it once: the wizard or `sudo rynda-setup prometheus` shows the block for
`prometheus.yml`. After that everything you add reaches Prometheus by itself.

```sh
rynda add site example.org                 # checks and adds it, takes the name from the page
rynda add port 192.168.1.5:22 --name SSH
rynda add server 192.168.1.10 --name "Home server"
rynda added                                # what is added and whether it responds
rynda edit example.org --word "Cart"       # the site is broken if the word is missing from the page
rynda remove example.org
```

The same can be described in `/etc/rynda/rynda.yml` on the server. Rynda notices changes itself, and the app shows such
entries with a lock. Check the file with `rynda config check`, export what you have added with `rynda config export`.

```yaml
sites:
  - url: https://example.org
    name: My site
    status: 200        # optional: response code to expect
    word: Cart         # optional: word on the page
    every: 2m          # optional: how often to check, 15s to 4m
ports:
  - address: 192.168.1.5:22
    name: SSH
servers:
  - address: 192.168.1.10
    name: Home server
links:
  - url: https://hosting.example.com
    group: Providers
```

### Databases

Rynda connects to PostgreSQL, MySQL, MariaDB, Redis and Valkey itself once a minute and shows whether the database responds,
response time, connections, size and replica lag. No separate exporter is needed. The database user is created with a ready
command from the "Add" form and has no rights to read or change your data (other than what PostgreSQL allows any user).

```sh
rynda add database 192.168.1.5 --type postgresql --command   # prints the command that creates the user
rynda add database 192.168.1.5 --type postgresql --name Main   # asks for the password without showing it
```

```yaml
databases:
  - name: Main
    type: postgresql              # postgresql, mysql, mariadb, redis or valkey
    address: 192.168.1.5
    user: rynda_monitor
    password_file: /etc/rynda/pg  # one line with the password
    warn_connections: 80          # optional: warn when this percentage of connections is in use
```

Passwords are stored encrypted, and the key is kept apart from the Rynda database (`/var/lib/rynda/secret.key`). Back it up together with
the database: without the key you will have to enter the passwords again. Passwords are never sent to clients and do not get into
exports or snapshots.

If an exporter for the database already runs in Prometheus (`postgres_exporter`, `mysqld_exporter` or `redis_exporter`), there is no
need to add it: Rynda finds it by `pg_up`, `mysql_up` or `redis_up` and lists it next to the added ones. Such a database shows whether
it responds, connections, size, replica lag and a 30-day connections chart. There is no response time, the exporter does not measure
it. The entry is view-only and leaves the list together with the exporter. Alerts for these databases are in the same rules file, their
names start with `ExportedDatabase`.

Ready alert rules for Prometheus: [packaging/server/rynda-rules.en.yml](packaging/server/rynda-rules.en.yml).

Rynda finds Prometheus job names itself: servers by `node_exporter` metrics, sites and ports by `blackbox_exporter`, databases by
their exporters.
Alert descriptions come from rule annotations, so you can add to your rules file:

```yaml
annotations:
  summary: "The shop does not accept orders"
  description: "The order queue is stuck"   # what happened, shown in the rule list
  threshold: "> 20 orders"                  # threshold in words
  rynda_service: shop_api                   # whose failure it is: a job name or a site address
```

> [!NOTE]
> For Android notifications, put your own `google-services.json` from the Firebase console into
> `src/Rynda.App.Android/`. Without it the app builds and works, only without push notifications.

## Development

You need the .NET 10 SDK. For Android also the `android` workload (`dotnet workload install android`), Android SDK and
JDK 17.

```sh
dotnet test                                      # tests; API tests need Docker
dotnet run --project src/Rynda.App.Desktop       # desktop window
dotnet run --project src/Rynda.Cli -- --help     # command line
dotnet run --project src/Rynda.Api --urls http://127.0.0.1:5089   # API, check: /rynda/api/health
packaging/build-release.sh                       # release: APK (needs your own signing key), .deb, Windows installer
```

## License

Coursework project (Mobile Application Development, Moscow Polytechnic University, 2026/2027 academic year). The code is
open for study; there is no separate license.

## Author

**Egor Deev**, student of group 241-327 · [GitHub](https://github.com/EDeev) · [Telegram](https://t.me/DeevEgor) · [egor@deev.space](mailto:egor@deev.space)

---

<div align="center">
  <sub>⭐ If you find this project useful, give it a star on GitHub!</sub>
  <p><sub>Made with ❤️ · <a href="https://deev.space">deev.space</a></sub></p>
</div>
