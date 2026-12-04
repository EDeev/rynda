# Rynda

Rynda показывает состояние своих серверов, сервисов и сайтов на компьютере и телефоне: графики нагрузки, историю
доступности, сроки сертификатов, оповещения и инциденты. Данные приходят из собственного API поверх Prometheus и
Alertmanager. Рында - судовой колокол, в который бьют тревогу.

Выпуск 1.1.0 от 3 декабря 2026 года: APK для Android 8 и новее, `.deb` для Ubuntu и Debian, установщик для Windows 10
и 11. Скачать можно на [странице проекта](https://lightearth.ru/rynda) или в
[выпусках на GitHub](https://github.com/EDeev/rynda/releases), рядом лежит `SHA256SUMS`. Без своего сервера приложение
открывается в демо-режиме: кнопка «Посмотреть демо» на экране входа.

Rynda сделана как курсовой проект по дисциплине «Разработка мобильных приложений» (2026). Пояснительная записка:
[Word](docs/coursework/Rynda-coursework.docx) и [PDF](docs/coursework/Rynda-coursework.pdf), все материалы курсового
проекта лежат в папке [docs/coursework](docs/coursework/).

![Rynda на телефоне](docs/coursework/figures/screens-phone-1.png)

![Rynda на компьютере](docs/coursework/figures/screens-desktop-server.png)

## Что умеет

- Серверы: доступность, процессор, память, диск, подкачка, нагрузка, температура, время работы. Графики за час, сутки,
  неделю и месяц.
- Сервисы и сайты: текущее состояние, доступность за 30 дней по дням, интервалы простоя, время ответа, сроки
  сертификатов.
- Каталог сайтов и админок с поиском.
- Оповещения Alertmanager: активные, история, правила и заглушки на время работ.
- История инцидентов с фильтрами и хронологией сбоя. Если наблюдение прерывалось, пропуск виден в хронологии.
- Уведомления. На Android они приходят через Firebase Cloud Messaging, в том числе когда телефон в глубоком сне. На
  компьютере это системные уведомления. Категории, переключатели и тихие часы настраиваются на каждом устройстве.
- Работа без сети: приложение показывает последнее полученное состояние и время, когда оно получено.
- Снимок состояния `.rynda`: данные и открытый экран в одном файле. Снимок открывается без сети в приложении (Ctrl+O)
  и в терминале (`rynda snapshot show`).
- Светлая и тёмная тема, масштаб интерфейса, горячие клавиши: 1-6 для разделов, R или F5 для обновления, Esc, F1.
- Команда `rynda` показывает те же данные в терминале. Есть `rynda watch` для наблюдения, `rynda snapshot` для
  снимков и вывод в JSON для скриптов.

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

Стек: C# и .NET 10, Avalonia 12, LiveCharts2, CommunityToolkit.Mvvm, ASP.NET Core, Entity Framework Core, PostgreSQL,
SQLite, SignalR, Firebase Cloud Messaging.

## Сборка

Нужен .NET 10 SDK. Для Android ещё модуль `android` (`dotnet workload install android`), Android SDK и JDK 17.

```sh
dotnet test                                      # тесты; для тестов API нужен Docker
dotnet run --project src/Rynda.App.Desktop       # окно
dotnet run --project src/Rynda.Cli -- --help     # командная строка
dotnet run --project src/Rynda.Api --urls http://127.0.0.1:5089   # API, проверка: /rynda/api/health
packaging/build-release.sh                       # выпуск: APK (нужен свой ключ подписи), .deb, установщик Windows
```

Для уведомлений на Android положите свой `google-services.json` из консоли Firebase в `src/Rynda.App.Android/`. Без
него приложение собирается и работает, только без push-уведомлений.

## Документация

- [Исходный текст записки](docs/coursework/report/) по главам: анализ, проектирование, реализация и тестирование.
- [Блокнот Jupyter](docs/coursework/demo/rynda-demo.ipynb) с примерами команды `rynda` и сохранённым выводом.
- [Интерактивный макет интерфейса](docs/design/karman/) на обезличенных данных.
- [Знак «Дуга»](docs/design/logo/): варианты и анимация.
- [Контракт API](docs/api-design.md).
