using System.Globalization;
using Rynda.Core;

namespace Rynda.Client;

public enum NotificationCategory { Unknown, ServerDown, SiteDown, Certificate, DiskMemory, Slow }

public enum NotificationDecision { Show, ShowSilently, Drop }

/* Какие уведомления показывать на устройстве (настройки экрана «Уведомления» и «Тихие часы»). Один расчёт на все
   узлы: фон Android (FCM), открытое приложение Android и окно на ноутбуке. Категория берётся из имени правила
   (AlertName в сообщении), поэтому API менять не нужно и старые сообщения работают так же. Восстановление
   («resolved») несёт то же имя правила и потому следует категории своей проблемы */
public static class NotificationPolicy
{
    public static NotificationCategory CategoryOf(string? alertName)
    {
        if (string.IsNullOrWhiteSpace(alertName)) return NotificationCategory.Unknown;
        var n = alertName.Trim();
        if (n.Contains("Slow", StringComparison.OrdinalIgnoreCase)) return NotificationCategory.Slow;
        if (n.Contains("Cert", StringComparison.OrdinalIgnoreCase)) return NotificationCategory.Certificate;
        if (n.StartsWith("Disk", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Memory", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Swap", StringComparison.OrdinalIgnoreCase)) return NotificationCategory.DiskMemory;
        if (n is "TargetDown" or "HostDown" or "NodeDown") return NotificationCategory.ServerDown;
        if (n is "BlackboxProbeFailed" or "HttpBadStatus" || n.EndsWith("Down", StringComparison.Ordinal)
            || n.EndsWith("DownExtra", StringComparison.Ordinal)) return NotificationCategory.SiteDown;
        return NotificationCategory.Unknown;
    }

    /* Тихие часы: при QuietEnabled в окне «с — по» (может переходить через полночь; начало входит, конец нет)
       критичное приходит тихо, остальное — тихо при QuietSilent, иначе не показывается. Решение сервера «тихо»
       (message.Silent) сохраняется. Незнакомая категория показывается всегда (тихие часы при этом действуют) */
    /* Время тихих часов по умолчанию — то же, что показывает экран настроек, пока его не меняли */
    public const string DefaultQuietFrom = "23:00";
    public const string DefaultQuietTo = "07:00";

    public static NotificationDecision Decide(NotificationEvent message, AppSettings settings, DateTime localTime) =>
        Decide(message.AlertName, message.Severity, message.Silent, settings, localTime);

    public static NotificationDecision Decide(string? alertName, string? severity, bool serverSilent, AppSettings settings,
        DateTime localTime)
    {
        var enabled = CategoryOf(alertName) switch
        {
            NotificationCategory.ServerDown => settings.NotifyDown ?? true,
            NotificationCategory.SiteDown => settings.NotifySite ?? true,
            NotificationCategory.Certificate => settings.NotifyCert ?? true,
            NotificationCategory.DiskMemory => settings.NotifyDisk ?? true,
            NotificationCategory.Slow => settings.NotifySlow ?? false,
            _ => true
        };
        if (!enabled) return NotificationDecision.Drop;

        if (settings.QuietEnabled == true && InQuietHours(settings.QuietFrom ?? DefaultQuietFrom, settings.QuietTo ?? DefaultQuietTo, localTime))
        {
            var critical = string.Equals(severity, "critical", StringComparison.OrdinalIgnoreCase);
            return critical || settings.QuietSilent == true ? NotificationDecision.ShowSilently : NotificationDecision.Drop;
        }
        return serverSilent ? NotificationDecision.ShowSilently : NotificationDecision.Show;
    }

    /* Неверное или пустое время — тихие часы не действуют (лучше показать лишнее, чем пропустить) */
    public static bool InQuietHours(string? from, string? to, DateTime localTime)
    {
        if (!TimeOnly.TryParseExact(from, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !TimeOnly.TryParseExact(to, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            || start == end) return false;
        var now = TimeOnly.FromDateTime(localTime);
        return start < end ? now >= start && now < end : now >= start || now < end;
    }
}
