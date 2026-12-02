# ПРИЛОЖЕНИЕ А
## Листинги ключевых классов

Сервер наследует базовый тип `Target` (см. подраздел 2.3). Вычисление списка проблем делегировано классу `Thresholds`.

```
public sealed record ServerStatus(
    string Id, string Title, bool Online,
    double? Cpu, double? Ram, double? Disk, double? Swap,
    double? Load1, double? TempC, DateTimeOffset? BootTime,
    bool NoData = false, bool HasTempSensor = false,
    bool NeedsTitle = false, string? NotListed = null)
    : Target(Id, Title)
{
    public override IReadOnlyList<string> Problems =>
        Thresholds.ForServer(this);

    public TimeSpan? Uptime(DateTimeOffset now) =>
        BootTime is { } b && now > b ? now - b : null;
}
```

Источник данных возвращает типизированный ответ со временем и происхождением. Переносы строк в листингах сделаны
для печати.

```
public enum DataOrigin { Live, Cache, Snapshot }

public sealed record Fetched<T>(
    T Value, DateTimeOffset At, DataOrigin Origin);

public interface IMetricsSource
{
    Task<Fetched<ServersResponse>> ServersAsync(
        CancellationToken ct = default);
    Task<Fetched<ServicesResponse>> ServicesAsync(
        CancellationToken ct = default);
    Task<Fetched<IReadOnlyList<CertInfo>>> CertsAsync(
        CancellationToken ct = default);
    Task<Fetched<SeriesResponse>> SeriesAsync(
        string server, ChartMetric metric, ChartRange range,
        CancellationToken ct = default);
}
```

# ПРИЛОЖЕНИЕ Б
## Макеты и снимки экранов приложения

Пять концепций интерфейса, из которых выбрана пятая — «Карман» (рисунок [@fig:concepts]). Каждая концепция показана на
окне компьютера и телефоне на настоящих данных инфраструктуры.

![Концепции интерфейса Rynda](../figures/concepts.png){#fig:concepts}

На стенде проверили список инцидентов в Linux (рисунок [@fig:incident-history-linux]) и карточку на Huawei P30 Pro
(рисунок [@fig:incident-card-android]). На обоих снимках показана история отдельного тестового сервиса.

![Список инцидентов в настольном приложении Linux](../figures/incident-history-linux.png){#fig:incident-history-linux}

![Карточка инцидента на Huawei P30 Pro](../figures/incident-card-android.png){#fig:incident-card-android}

Экраны готового приложения показаны на обезличенных демо-данных — тех же, что открывает кнопка «Посмотреть демо». На
телефоне, в тёмной теме: серверы, экран сервера, сервисы и сайты, история (рисунок [@fig:screens-phone-1]); сайты и
админки, оповещения, настройки (рисунок [@fig:screens-phone-2]). На компьютере, в светлой теме: серверы (рисунок
[@fig:screens-desktop-servers]) и экран сервера с графиками (рисунок [@fig:screens-desktop-server]).

![Приложение на телефоне: серверы, сервер, сервисы и сайты, история](../figures/screens-phone-1.png){#fig:screens-phone-1}

![Приложение на телефоне: сайты и админки, оповещения, настройки](../figures/screens-phone-2.png){#fig:screens-phone-2}

![Приложение на компьютере: серверы](../figures/screens-desktop-servers.png){#fig:screens-desktop-servers}

![Приложение на компьютере: экран сервера с графиками](../figures/screens-desktop-server.png){#fig:screens-desktop-server}

# ПРИЛОЖЕНИЕ В
## Методы API

![Схема базы данных API](../figures/database.png){#fig:database}

Реализованные методы API приведены в таблице [@tab:api]. Адреса относительны к `https://panel.deev.su/rynda/api`.
Для `/health` и `/auth/login` токен не требуется. Проверка входа (`/me`), смена пароля и выход доступны с токеном,
выданным по временному паролю. Остальные методы требуют токена после перехода на постоянный пароль.

| Метод и адрес | Назначение |
|---|---|
| GET /health | Проверить работу API |
| POST /auth/login | Войти и получить токен устройства |
| GET /me | Проверить токен и необходимость смены пароля |
| POST /auth/password | Сменить пароль и отозвать остальные устройства |
| POST /auth/logout | Выйти с текущего устройства |
| GET /auth/devices | Просмотреть устройства владельца |
| DELETE /auth/devices/{id} | Отозвать токен устройства |
| GET /servers | Получить состояние всех серверов и число скрытых |
| GET /servers/{name} | Получить показатели одного сервера |
| GET /servers/{name}/series | Получить график за час, сутки, неделю или месяц |
| GET /services | Проверить доступность сервисов и сайтов |
| GET /certs | Просмотреть сроки сертификатов |
| GET /settings/servers | Получить список серверов для редактирования |
| PATCH /settings/servers/{name} | Изменить имя, порядок или признак скрытия |
| DELETE /settings/servers/{name} | Убрать сервер из списка |
Таблица: Основные методы API Rynda {#tab:api}

Методы модуля оповещений вынесены в таблицу [@tab:alert-api]. Они также требуют действующего токена устройства после
перехода на постоянный пароль.

| Метод и адрес | Назначение |
|---|---|
| GET /alerts | Сводка оповещений и мониторинга |
| GET /alerts/history и GET /alerts/rules | История за 1, 7, 30 или 60 дней. Правила и число срабатываний за 30 дней |
| GET и POST /alerts/silences | Просмотреть или создать заглушку |
| POST /alerts/silences/{id}/extend и DELETE /alerts/silences/{id} | Продлить или снять заглушку |
| PUT /devices/current/push и GET /notifications/{id} | Зарегистрировать токен FCM и получить содержимое уведомления |
| /hub (SignalR) | Подключиться для получения событий «Проблема» и «В норме» |
Таблица: Методы модуля оповещений {#tab:alert-api}

Для работы с каталогом предусмотрены отдельные методы (таблица [@tab:catalog-api]). При изменении и удалении
клиент передаёт версию записи. В ответ на запрос изменений сервер возвращает новый курсор и записи, затронутые
после предыдущего чтения, включая удалённые.

| Метод и адрес | Назначение |
|---|---|
| GET /catalog | Получить полный каталог. Параметр `status=true` добавляет состояния ссылок |
| GET /catalog/page | Получить каталог по страницам с общим курсором |
| GET /catalog?since={курсор} | Получить изменения после указанного курсора |
| POST /catalog/groups и POST /catalog/items | Создать группу или ссылку |
| PATCH /catalog/groups/{id} и PATCH /catalog/items/{id} | Изменить группу или ссылку |
| DELETE /catalog/groups/{id} и DELETE /catalog/items/{id} | Удалить группу или ссылку |
Таблица: Методы каталога ссылок {#tab:catalog-api}

Методы истории инцидентов приведены в таблице [@tab:incidents-api]. Для чтения требуется действующий токен устройства.

| Метод и адрес | Назначение |
|---|---|
| GET /incidents | Получить пересекающиеся с заданным периодом инциденты. Фильтры по серверу, сервису и состоянию |
| GET /incidents/{id} | Получить карточку, хронологию и пропуски наблюдения |
| GET /incidents/by-event/{eventId} | Найти карточку по событию из уведомления |
Таблица: Методы истории инцидентов {#tab:incidents-api}

# ПРИЛОЖЕНИЕ Г
## Результаты проверки технологий

[[Полные результаты из spike/README.md и снимки spike/shots: четыре варианта графиков на компьютере, телефон, журналы
фоновой службы и FCM.]]

График LiveCharts2 на телефоне с тёмной темой системы — рисунок [@fig:livecharts-phone].

![График LiveCharts2 на телефоне](../../../spike/shots/phone-1-s.png){#fig:livecharts-phone}

Один и тот же график загрузки процессора за сутки на компьютере: LiveCharts2 (рисунок [@fig:g-livecharts]) и ScottPlot 5
(рисунок [@fig:g-scottplot]).

![LiveCharts2 на Avalonia 12, компьютер](../../../spike/shots/2-a12-livecharts-dev.png){#fig:g-livecharts}

![ScottPlot 5 на Avalonia 12, компьютер](../../../spike/shots/3-a12-scottplot.png){#fig:g-scottplot}

### Проверка FCM на Huawei P30 Pro

В режиме глубокого сна процесс приложения отсутствовал, экран был погашен, а Android перевели в состояние `IDLE` с
имитацией отключения питания. USB оставался подключён для доступа к API на ноутбуке через туннель `adb reverse`.
Каждое тестовое событие, срабатывание и восстановление, запускало новый процесс приложения. В системном канале
низкой важности (Android `IMPORTANCE_LOW`, уровень 2) появилось по одному уведомлению, без звука. Опыт подтверждает,
что приложение получило идентификатор через FCM, запросило содержимое из API и показало уведомление в глубоком сне.
Замер времени доставки в подразделе 2.2 относится к прототипу.

При одновременной доставке одних и тех же событий через SignalR и FCM Android показал по одному уведомлению о проблеме
и восстановлении. Анонимный запрос содержимого вернул HTTP 401, а запрос другого авторизованного устройства — HTTP 404.

# ПРИЛОЖЕНИЕ Д
## Справка по командной строке

```
rynda [команда] [параметры]   Без команды показывает сводку
Параметры:
  --api <адрес>  Задать адрес API
  --json         Вывести данные в JSON
  --help         Показать справку
  --version      Показать версию
Команды:
  watch [--interval <секунды>]   Обновлять сводку до Ctrl+C
  login [--name <имя>]    Войти, указав название устройства
  logout                  Выйти на этом устройстве
  password                Сменить пароль
  servers                 Состояние и показатели всех серверов
  servers list            Список серверов для правки
  servers rename <код> <название>
  servers move <код> <место>
  servers remove <код>    Убрать сервер из списка
  servers restore <код>   Вернуть скрытый сервер
  server <код> [--range 1h|24h|7d|30d]
  services                Доступность сервисов и сайтов
  certs                   Сроки сертификатов сайтов
  catalog [раздел] [поиск]           Каталог ссылок
  catalog --search <строка>          Поиск во всех разделах
  devices                 Устройства, вошедшие в учётную запись
  devices revoke <код>    Отозвать доступ устройства
  alerts [overview]       Сводка оповещений
  alerts history [--days 1|7|30|60]   По умолчанию 30 дней
  alerts rules            Правила и число срабатываний за 30 дней
  incidents [фильтры]      Список. incidents show <id> — карточка
  silence [list]          Действующие и запланированные заглушки
  silence create <цель> --hours <часы> --reason <причина>
  silence extend <id> --hours <часы> --reason <причина>
  silence remove <id>
```

Цель заглушки задаётся как `node:<узел>`, `rule:<правило>`, `instance:<цель>` или `alert`. Для `alert` нужны
`--label alertname=<правило>` и ещё хотя бы одна метка. Идентификатор заглушки выдаёт `rynda silence list`.

При успехе код равен 0. Код 1 означает ошибку команды, 3 — сбой связи, 4 — требуется вход или смена пароля,
5 — сохранённые или неполные данные, 130 — прерывание операции.
