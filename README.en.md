# Rynda

[Русский](README.md) · **English**

Rynda shows the state of your own servers, services and websites on desktop and phone, and notifies you when something
stops working.

**Status:** coursework project (2026), finished · release 1.1.0 · [lightearth.ru/rynda](https://lightearth.ru/rynda)

**Coursework report (in Russian):** [Word](docs/coursework/Rynda-coursework.docx) · [PDF](docs/coursework/Rynda-coursework.pdf) · [all coursework materials](docs/coursework/)

![Rynda on a phone](docs/screenshots/phone-main.png)

**Stack:** C# · .NET 10 · Avalonia 12 · LiveCharts2 · CommunityToolkit.Mvvm · ASP.NET Core · Entity Framework Core · PostgreSQL · SQLite · SignalR · Firebase Cloud Messaging

## Features

- Servers: availability, CPU, memory, disk, swap, load, temperature, uptime. Charts for an hour, a day, a week and a
  month.
- Services and websites: current state, 30-day availability by day, downtime intervals, response time, certificate
  expiry.
- A searchable catalog of websites and admin panels.
- Alertmanager alerts: active ones, history, rules and silences for maintenance.
- Incident history with filters and a timeline of each outage. Gaps in monitoring are shown in the timeline.
- Notifications: on Android through Firebase Cloud Messaging, including when the phone is in deep sleep; on desktop as
  system notifications. Categories, switches and quiet hours are set on each device.
- Offline mode: the last received state, with the time it was received.
- `.rynda` snapshots: data and the open screen in one file. A snapshot opens offline in the app (Ctrl+O) and in the
  terminal (`rynda snapshot show`).
- Light and dark themes, interface scaling, hotkeys: 1-6 for sections, R or F5 to refresh, Esc, F1.
- The `rynda` command: the same data in the terminal, `rynda watch`, `rynda snapshot`, JSON output.

The interface is in Russian.

## Quick start

Builds are in [GitHub releases](https://github.com/EDeev/rynda/releases) and on the
[project page](https://lightearth.ru/rynda), with `SHA256SUMS`.

| Platform | File | Install |
| --- | --- | --- |
| Ubuntu, Debian | `rynda_1.1.0_amd64.deb` | `sudo apt install ./rynda_1.1.0_amd64.deb`; adds Rynda to the menu and the `rynda` command |
| Windows 10 and 11 | `rynda-1.1.0-windows-setup.exe` | Installer with shortcuts, uninstall from Apps |
| Android 8 and later | `rynda-1.1.0-android.apk` | Install the APK; updates install over it |

Without your own server, the app opens in demo mode: the «Посмотреть демо» (see demo) button on the sign-in screen.

```sh
rynda login        # sign in to your Rynda server
rynda              # summary: servers, services, certificates, alerts
rynda watch        # refresh the summary every 15 seconds until Ctrl+C
rynda --help       # all commands
```

## Screenshots

![Phone sections: websites, alerts, settings](docs/screenshots/phone-more.png)

![Desktop window: all servers](docs/screenshots/desktop-servers.png)

![Desktop window: one server](docs/screenshots/desktop-server.png)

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
| `tests/Rynda.Tests` | 610 tests on xUnit v3; API tests run against PostgreSQL in Docker |
| `tools/Rynda.Snap` | Headless Avalonia screenshots |
| `packaging/` | Release build: APK, `.deb`, NSIS installer |

More (in Russian):

- [Coursework report source](docs/coursework/report/) by chapter: analysis, design, implementation and testing.
- [API contract](docs/api-design.md).
- [Jupyter notebook](docs/coursework/demo/rynda-demo.ipynb) with `rynda` examples and saved output.
- [Interactive interface mockup](docs/design/karman/) on anonymized data.
- [The «Arc» logo](docs/design/logo/): variants and animation.

## Deployment

The API is a regular ASP.NET Core application that runs as a service behind a reverse proxy with HTTPS. It needs
PostgreSQL, Prometheus and Alertmanager, and a Firebase service account for push notifications. Addresses are set in
`appsettings.json` or with environment variables:

| Variable | Sets |
| --- | --- |
| `ConnectionStrings__Rynda` | PostgreSQL connection string |
| `Prometheus__Url`, `Prometheus__Token` | Prometheus address and token, if it is protected |
| `Alertmanager__Url`, `Alertmanager__Token` | Alertmanager address and token |
| `Firebase__ProjectId`, `Firebase__ServiceAccountFile` | Firebase project and path to the service account file |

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
