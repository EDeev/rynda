namespace Rynda.Api.Alerts;

/* Описания правил со страницы /alerts панели. Для новых правил используются summary и PromQL. */
internal static class RuleDescriptions
{
    static readonly IReadOnlyDictionary<string, (string Description, string Threshold)> Entries =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["TargetDown"] = ("Цель мониторинга не отвечает: упал экспортёр или весь узел", "up = 0"),
            ["BlackboxProbeFailed"] = ("Сайт не открывается при проверке снаружи", "probe_success = 0"),
            ["BlackboxSlowProbe"] = ("Сайт отвечает дольше 6 секунд", "> 6 с"),
            ["HttpBadStatus"] = ("Сайт отдаёт ошибку сервера", "HTTP ≥ 500"),
            ["SSLCertExpiringSoon"] = ("TLS-сертификат скоро истекает", "< 10 дней"),
            ["SSLCertExpired"] = ("TLS-сертификат истёк", "≤ 0"),
            ["DiskSpaceLow"] = ("Мало свободного места на /", "< 10 %"),
            ["DiskSpaceCritical"] = ("Почти нет свободного места на /", "< 5 %"),
            ["DiskWillFillIn24h"] = ("По тренду за 6 часов диск заполнится в течение суток", "прогноз < 0"),
            ["MemoryPressure"] = ("Мало свободной памяти", "< 8 %"),
            ["SwapNearlyFull"] = ("Swap почти заполнен", "> 90 %"),
            ["RemnawaveDown"] = ("Не отвечает бэкенд панели VPN (msk:3001)", "up = 0"),
            ["PrometheusConfigReloadFailed"] = ("Prometheus не смог перечитать конфиг", "reload = 0"),
            ["WgEasyDown"] = ("Не отвечают метрики wg-easy на ams", "up = 0"),
            ["ServiceDown"] = ("На dorm остановился systemd-сервис", "active = 0"),
            ["VibeCoderCabinetStale"] = ("Кабинет VibeCoder на dorm не обновлялся больше 3 часов", "> 3 ч"),
            ["CompileHubNoWorkers"] = ("CompileHub: нет живых воркеров — запуск кода не работает", "воркеров = 0"),
            ["CompileHubQueueBacklog"] = ("CompileHub: очередь запусков не разбирается", "> 20 задач"),
            ["CompileHubWorkerPaused"] = ("CompileHub: воркер стоит на паузе из-за температуры dorm", "пауза = 1"),
            ["CompileHubInternalErrors"] = ("CompileHub: много запусков падает с внутренней ошибкой", "> 10 % запусков"),
            ["ForgejoSyncStale"] = ("Зеркалирование репозиториев (forgejo-sync на dorm) давно не проходило", "> 1 ч"),
            ["DormThermalThrottle"] = ("dorm перегревается — включилось ограничение нагрузки", "уровень > 0"),
            ["MospolytechMcpDown"] = ("Не отвечает mospolytech-mcp на dorm — у Дэви нет данных Мосполитеха", "up = 0"),
            ["MospolytechMcpTeacherIndexStale"] = ("Индекс преподавателей mospolytech-mcp давно не обновлялся", "> 2 дней"),
            ["DaviNoHealthyModel"] = ("Дэви: ни одна модель в пуле не отвечает", "живых моделей = 0"),
            ["DaviModelSelectionStale"] = ("Дэви давно не перевыбирал модель для чата", "> 3 ч"),
            ["DaviSlowLLM"] = ("Дэви отвечает медленно: вызовы модели дольше нормы", "медиана выше нормы"),
            ["YDiskBackupStale"] = ("Бэкап Яндекс Диска на dorm давно не проходил успешно", "> 2 суток"),
            ["YDiskBackupFailed"] = ("Бэкап Яндекс Диска на dorm: ошибка, пропуск из-за места или расхождения при сверке", "статус ≠ ok"),
            ["YDiskScanFailed"] = ("Скан Яндекс Диска на панели завершился ошибкой — на /ydisk старые данные", "ошибка > 10 мин"),
            ["YDiskScanStale"] = ("Скан Яндекс Диска на панели давно не проходил", "> 36 ч"),
            ["FinanceBotDown"] = ("Telegram-бот «Финансы» на dorm не отвечает", "> 10 мин"),
            ["VpnEntryDown"] = ("VPN: не работает главная кнопка подписки — «⚡ Основной» или «🔌 Запасной (Wi-Fi)», они есть у всех пользователей (если лежат все кнопки разом — вместо этого VpnAllEntriesDown)", "2 попытки без ответа"),
            ["VpnEntryDownExtra"] = ("VPN: не работает дополнительная кнопка подписки — страны или служебные входы (уровни Extended и Admin)", "2 попытки без ответа"),
            ["VpnAllEntriesDown"] = ("VPN: с dorm не работает ни одна кнопка, хотя интернет на dorm и проверка в порядке — похоже, VPN лёг целиком; причина — last-fail.txt на dorm", "0 кнопок из всех"),
            ["VpnProbeBroken"] = ("Проверка VPN с dorm не может работать — нет интернета на dorm или не запускается её Xray; о самом VPN не говорит", "0 кнопок, проверка сломана"),
            ["VpnProbeStale"] = ("VPN: проверка кнопок на dorm перестала запускаться — состояние VPN неизвестно", "> 20 мин без прогона"),
            ["VpnBotDownloadLinkBroken"] = ("Бот VPN: кнопка скачивания приложения в «Как подключиться» не открывается (файл Throne пропал из релиза или страница магазина недоступна)", "ссылка не открылась"),
            ["VpnBotLinksCheckStale"] = ("Проверка ссылок на скачивание в боте VPN давно не запускалась (vpn-bot-links-check на dorm)", "> 13 ч без прогона"),
            ["VpnSubscriptionUnavailable"] = ("VPN: подписка не скачивается — новые пользователи не подключатся, у старых не обновятся настройки", "не скачалась"),
        };

    internal static (string Description, string Threshold)? Get(string name) =>
        Entries.TryGetValue(name, out var entry) ? entry : null;
}
