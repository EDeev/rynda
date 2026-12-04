# Rynda

**Русский** · [English](README.en.md)

Rynda показывает состояние своих серверов, сервисов и сайтов на компьютере и телефоне и присылает уведомление, когда
что-то перестало работать.

**Статус:** учебный проект (курсовой проект, 2026), завершён · выпуск 1.1.0 · [lightearth.ru/rynda](https://lightearth.ru/rynda)

**Пояснительная записка:** [Word](docs/coursework/Rynda-coursework.docx) · [PDF](docs/coursework/Rynda-coursework.pdf) · [все материалы курсового проекта](docs/coursework/)

![Rynda на телефоне](docs/screenshots/phone-main.png)

**Стек:** C# · .NET 10 · Avalonia 12 · LiveCharts2 · CommunityToolkit.Mvvm · ASP.NET Core · Entity Framework Core · PostgreSQL · SQLite · SignalR · Firebase Cloud Messaging

## Возможности

- Серверы: доступность, процессор, память, диск, подкачка, нагрузка, температура, время работы. Графики за час, сутки,
  неделю и месяц.
- Сервисы и сайты: текущее состояние, доступность за 30 дней по дням, интервалы простоя, время ответа, сроки
  сертификатов.
- Каталог сайтов и админок с поиском.
- Оповещения Alertmanager: активные, история, правила и заглушки на время работ.
- История инцидентов с фильтрами и хронологией сбоя. Если наблюдение прерывалось, пропуск виден в хронологии.
- Уведомления: на Android через Firebase Cloud Messaging, в том числе в глубоком сне телефона, на компьютере
  системные. Категории, переключатели и тихие часы настраиваются на каждом устройстве.
- Работа без сети: последнее полученное состояние с временем, когда оно получено.
- Снимок состояния `.rynda`: данные и открытый экран в одном файле, открывается без сети в приложении (Ctrl+O) и в
  терминале (`rynda snapshot show`).
- Светлая и тёмная тема, масштаб интерфейса, горячие клавиши: 1-6 для разделов, R или F5 для обновления, Esc, F1.
- Команда `rynda`: те же данные в терминале, наблюдение `rynda watch`, снимки `rynda snapshot`, вывод в JSON.

## Быстрый старт

Готовые сборки лежат в [выпусках на GitHub](https://github.com/EDeev/rynda/releases) и на
[странице проекта](https://lightearth.ru/rynda), рядом `SHA256SUMS`.

| Платформа | Файл | Установка |
| --- | --- | --- |
| Ubuntu, Debian | `rynda_1.1.0_amd64.deb` | `sudo apt install ./rynda_1.1.0_amd64.deb`, в меню появится Rynda, в терминале команда `rynda` |
| Windows 10 и 11 | `rynda-1.1.0-windows-setup.exe` | Установщик с ярлыками, удаляется через «Приложения» |
| Android 8 и новее | `rynda-1.1.0-android.apk` | Установка APK, обновления ставятся поверх |

Без своего сервера приложение открывается в демо-режиме: кнопка «Посмотреть демо» на экране входа.

```sh
rynda login        # вход на свой сервер Rynda
rynda              # сводка: серверы, сервисы, сертификаты, алерты
rynda watch        # обновлять сводку раз в 15 секунд до Ctrl+C
rynda --help       # все команды
```

## Скриншоты

![Разделы телефона: сайты, алерты, настройки](docs/screenshots/phone-more.png)

![Окно на компьютере: все серверы](docs/screenshots/desktop-servers.png)

![Окно на компьютере: один сервер](docs/screenshots/desktop-server.png)

## Как устроено

```text
 Окно (Linux, Windows)   Android   rynda (CLI)
          \                 |          /
           └──── HTTPS: собственный API (ASP.NET Core) ────┐
                      │            │            │          │
                 Prometheus   Alertmanager  PostgreSQL    FCM
```

Клиенты обращаются только к собственному API. API берёт показатели из Prometheus и оповещения из Alertmanager, хранит
каталог, события и инциденты в PostgreSQL и рассылает уведомления. Модель и правила вынесены в общие библиотеки,
поэтому сервер и клиенты считают пороги и сводки одним кодом.

| Проект | Что в нём |
| --- | --- |
| `src/Rynda.Core` | Модель и правила: пороги, сводки, инциденты. Без интерфейса и сети |
| `src/Rynda.Client` | Клиент API, кеш, работа без сети, настройки, политика уведомлений |
| `src/Rynda.Api` | API: мониторинг, оповещения, уведомления, каталог, инциденты |
| `src/Rynda.App` | Общий интерфейс на Avalonia, его запускают `Rynda.App.Desktop` и `Rynda.App.Android` |
| `src/Rynda.Cli` | Команда `rynda` |
| `tests/Rynda.Tests` | 610 тестов на xUnit v3, тесты API идут на PostgreSQL в Docker |
| `tools/Rynda.Snap` | Снимки экранов без окна (headless Avalonia) |
| `packaging/` | Сборка выпуска: APK, `.deb`, установщик NSIS |

Подробнее:

- [Исходный текст записки](docs/coursework/report/) по главам: анализ, проектирование, реализация и тестирование.
- [Контракт API](docs/api-design.md).
- [Блокнот Jupyter](docs/coursework/demo/rynda-demo.ipynb) с примерами команды `rynda` и сохранённым выводом.
- [Интерактивный макет интерфейса](docs/design/karman/) на обезличенных данных.
- [Знак «Дуга»](docs/design/logo/): варианты и анимация.

## Развёртывание

API собирается как обычное приложение ASP.NET Core и работает службой за обратным прокси с HTTPS. Ему нужны
PostgreSQL, Prometheus и Alertmanager, для push-уведомлений ещё сервисный аккаунт Firebase. Адреса задаются в
`appsettings.json` или переменными окружения:

| Переменная | Что задаёт |
| --- | --- |
| `ConnectionStrings__Rynda` | Строка подключения к PostgreSQL |
| `Prometheus__Url`, `Prometheus__Token` | Адрес Prometheus и токен, если он закрыт |
| `Alertmanager__Url`, `Alertmanager__Token` | Адрес Alertmanager и токен |
| `Firebase__ProjectId`, `Firebase__ServiceAccountFile` | Проект Firebase и путь к файлу сервисного аккаунта |

> [!NOTE]
> Для уведомлений на Android положите свой `google-services.json` из консоли Firebase в `src/Rynda.App.Android/`.
> Без него приложение собирается и работает, только без push-уведомлений.

## Разработка

Нужен .NET 10 SDK. Для Android ещё модуль `android` (`dotnet workload install android`), Android SDK и JDK 17.

```sh
dotnet test                                      # тесты; для тестов API нужен Docker
dotnet run --project src/Rynda.App.Desktop       # окно
dotnet run --project src/Rynda.Cli -- --help     # командная строка
dotnet run --project src/Rynda.Api --urls http://127.0.0.1:5089   # API, проверка: /rynda/api/health
packaging/build-release.sh                       # выпуск: APK (нужен свой ключ подписи), .deb, установщик Windows
```

## Лицензия

Учебный проект («Разработка мобильных приложений», Московский Политех, 2026/2027 учебный год). Код доступен для
изучения, отдельной лицензии нет.

## Автор

**Деев Егор Викторович**, студент группы 241-327 · [GitHub](https://github.com/EDeev) · [Telegram](https://t.me/DeevEgor) · [egor@deev.space](mailto:egor@deev.space)

---

<div align="center">
  <sub>⭐ Если проект оказался полезным, поставьте звёздочку на GitHub!</sub>
  <p><sub>Сделано с ❤️ · <a href="https://deev.space">deev.space</a></sub></p>
</div>
