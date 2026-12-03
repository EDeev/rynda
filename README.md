# Rynda

Кроссплатформенное приложение для наблюдения за собственной серверной инфраструктурой: серверы, сервисы и сайты,
графики, история доступности, сертификаты, оповещения и инциденты — в одном окне на компьютере и телефоне.
Название — «рында», судовой колокол, которым подают сигнал тревоги.

**Скачать:** [страница проекта](https://lightearth.ru/rynda) · [выпуски на GitHub](https://github.com/EDeev/rynda/releases)
— Android (APK), Linux (`.deb`), Windows (установщик). Без своего сервера приложение можно посмотреть в демо-режиме:
кнопка «Посмотреть демо» на экране входа.

![Rynda на телефоне](docs/coursework/figures/screens-phone-1.png)

![Rynda на компьютере](docs/coursework/figures/screens-desktop-server.png)

## Возможности

- серверы: доступность, процессор, память, диск, подкачка, нагрузка, температура, время работы; графики за час, сутки,
  неделю и месяц;
- сервисы и сайты: текущее состояние, доступность за 30 дней по дням, интервалы простоя, время ответа, сертификаты;
- каталог сайтов и админок с поиском;
- оповещения Alertmanager: что горит сейчас, история, правила, заглушки на время работ;
- история инцидентов с фильтрами и хронологией сбоя; пропуски наблюдения показываются честно;
- уведомления: на Android — через Firebase Cloud Messaging, в том числе в режиме глубокого сна; на компьютере —
  системные; категории, переключатели и тихие часы применяются на устройстве;
- работа без сети: последнее известное состояние с указанием, когда оно получено;
- снимок состояния `.rynda`: данные и открытый экран в одном файле — открывается без сети в приложении (Ctrl+O) и в
  терминале (`rynda snapshot show`);
- светлая и тёмная тема, масштаб интерфейса, горячие клавиши (1–6, R/F5, Esc, F1);
- командная строка `rynda`: те же данные в терминале, `rynda watch`, `rynda snapshot`, вывод в JSON.

## Как устроено

```
 Окно (Linux, Windows)   Android   rynda (CLI)
          \                 |          /
           └──── HTTPS: собственный API (ASP.NET Core) ────┐
                      │            │            │          │
                 Prometheus   Alertmanager  PostgreSQL    FCM
```

Клиенты обращаются только к собственному API. API берёт показатели из Prometheus и оповещения из Alertmanager, хранит
каталог, события и инциденты в PostgreSQL и рассылает уведомления. Логика и модель вынесены в библиотеки классов и
одинаковы по обе стороны сети.

| Проект | Что |
|---|---|
| `src/Rynda.Core` | модель и правила: пороги, сводки, инциденты — без интерфейса и сети |
| `src/Rynda.Client` | клиент API, кеш, работа без сети, настройки, политика уведомлений |
| `src/Rynda.Api` | API: мониторинг, оповещения, уведомления, каталог, инциденты |
| `src/Rynda.App` | общий интерфейс на Avalonia; запускают `Rynda.App.Desktop` и `Rynda.App.Android` (Android 8+) |
| `src/Rynda.Cli` | команда `rynda` |
| `tests/Rynda.Tests` | тесты (xUnit v3), тесты API — на PostgreSQL в Docker |
| `tools/Rynda.Snap` | снимки экранов без окна (headless Avalonia) |
| `packaging/` | сборка выпуска: APK, `.deb`, установщик NSIS |

Стек: C# / .NET 10, Avalonia 12, LiveCharts2, CommunityToolkit.Mvvm, ASP.NET Core, Entity Framework Core,
PostgreSQL, SQLite, SignalR, Firebase Cloud Messaging.

## Сборка

Нужно: .NET 10 SDK; для Android — модуль `android` (`dotnet workload install android`), Android SDK и JDK 17.

```sh
dotnet test                                      # тесты (для тестов API нужен Docker)
dotnet run --project src/Rynda.App.Desktop       # окно
dotnet run --project src/Rynda.Cli -- --help     # командная строка
dotnet run --project src/Rynda.Api --urls http://127.0.0.1:5089   # API: /rynda/api/health
packaging/build-release.sh                       # выпуск: APK (нужен свой ключ подписи), .deb, установщик Windows
```

Для уведомлений на Android положите свой `google-services.json` из консоли Firebase в `src/Rynda.App.Android/`;
без него приложение собирается и работает, но без push-уведомлений.

## Документация

- [пояснительная записка курсового проекта](docs/coursework/report/) — анализ, проектирование, реализация и тестирование;
- [блокнот Jupyter](docs/coursework/demo/rynda-demo.ipynb) — демонстрация командной строки с сохранённым выводом;
- [макет интерфейса](docs/design/karman/) — интерактивный, на обезличенных данных;
- [знак «Дуга»](docs/design/logo/) — варианты и анимация;
- [контракт API](docs/api-design.md).

Rynda — курсовой проект по дисциплине «Разработка мобильных приложений» (2026).
