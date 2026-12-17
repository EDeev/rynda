namespace Rynda.Core;

/* Модель наблюдения — общая для API, приложения и CLI (#11, #18–#22). Объект наблюдения (Target) — сервер, сервис
   или сайт: у всех есть имя, понятное человеку название и «в порядке ли он» с причинами, если нет. Поведение
   «в порядке ли» каждый тип определяет сам (Problems) — экран списка и уведомления работают с Target, не разбирая тип. */
public abstract record Target(string Id, string Title)
{
    /* Что не так — словами для человека; пусто — всё в порядке */
    public abstract IReadOnlyList<string> Problems { get; }
    public bool Healthy => Problems.Count == 0;
}

/* Сервер: имя — метка server в Prometheus. Показатели — проценты (CPU, память, диск
   корня, swap), нагрузка за минуту, температура (°C), время загрузки. null — Prometheus этот показатель не прислал
   (у swap и температуры это штатно: нет файла подкачки, нет датчика). NoData — сервер известен, но в мониторинге его нет
   совсем (цель убрали, Prometheus только перезапустился) — это не «всё хорошо», а повод проверить. NeedsTitle — сервер
   появился в мониторинге сам и добавлен в список автоматически: названия ещё нет (показывается имя). NotListed — сервер
   есть в мониторинге, но в список (а значит, и в правку) не попал — почему, словами; о нём нужно сказать, а не молчать.
   Cores — число ядер процессора: с ним сравнивают нагрузку (Load1). Waiting — сервер добавили только что, первых
   данных ещё нет: это не сбой */
public sealed record ServerStatus(
    string Id, string Title, bool Online,
    double? Cpu, double? Ram, double? Disk, double? Swap, double? Load1, double? TempC, DateTimeOffset? BootTime,
    bool NoData = false, bool HasTempSensor = false, bool NeedsTitle = false, string? NotListed = null, int? Cores = null,
    bool Waiting = false)
    : Target(Id, Title)
{
    public override IReadOnlyList<string> Problems => Thresholds.ForServer(this);

    public TimeSpan? Uptime(DateTimeOffset now) => BootTime is { } b && now > b ? now - b : null;
}

/* Код сервера — метка server в мониторинге: строчные латинские буквы, цифры, _ и -, до 32 знаков. Одна проверка для
   API (подставляется в PromQL только после неё — инъекции не будет) и клиентов (у кода не по формату графиков нет) */
public static class ServerCodes
{
    public const int MaxLength = 64;

    /* Точка допустима внутри (192.168.1.10, web.example.org), но не с краю и не две подряд: код попадает в имена файлов */
    public static bool IsValid(string? code) =>
        code is { Length: >= 1 and <= MaxLength } && code.All(c => IsPlain(c) || c == '.')
        && code[0] != '.' && code[^1] != '.' && !code.Contains("..", StringComparison.Ordinal);

    static bool IsPlain(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-';

    /* Код из адреса или имени узла: "Web-1.example.org:9100" - web-1.example.org. null - не получился */
    public static string? From(string raw)
    {
        var host = raw.Trim().ToLowerInvariant();
        var scheme = host.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) host = host[(scheme + 3)..];
        host = host.Split('/')[0];
        if (host.StartsWith('[')) host = host[1..].Split(']')[0];
        else if (host.Count(c => c == ':') == 1) host = host.Split(':')[0];
        var code = string.Concat(host.Select(c => IsPlain(c) || c == '.' ? c : '-')).Trim('.', '-');
        /* Не влезает - конец заменяется отпечатком: у двух длинных имён с одним началом коды останутся разными */
        if (code.Length > MaxLength)
            code = code[..(MaxLength - 9)].TrimEnd('.', '-') + "-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(code)))[..8];
        return IsValid(code) ? code : null;
    }
}

/* Сервис — цель Prometheus или проверка SSH: отвечает ли. Адрес цели (IP:порт) наружу не отдаётся — в интерфейсе он не
   нужен, а карта адресов парка — лишнее знание для того, кто завладел токеном устройства */
public sealed record ServiceStatus(string Id, string Title, string Job, string? Server, bool? Up)
    : Target(Id, Title)
{
    /* Up = null — проверки нет (упал экспортёр проверок): это не «всё хорошо» */
    public override IReadOnlyList<string> Problems => Up switch { true => [], false => [Tr("не отвечает")], null => [Tr("нет данных проверки")] };
}

/* Сайт — проверка blackbox: открывается ли (null — проверки нет: упал сам экспортёр), за сколько, когда кончается
   TLS-сертификат */
public sealed record SiteStatus(string Id, string Title, bool? Up, double? ResponseMs, DateTimeOffset? CertExpiresAt)
    : Target(Id, Title)
{
    public override IReadOnlyList<string> Problems => Thresholds.ForSite(this, DateTimeOffset.UtcNow);

    public double? CertDaysLeft(DateTimeOffset now) => CertExpiresAt is { } e ? (e - now).TotalDays : null;

    /* Предупреждение о сертификате — одно правило и для списка сайтов, и для /certs (без округления на границе) */
    public static bool CertWarning(DateTimeOffset expiresAt, DateTimeOffset now) => (expiresAt - now).TotalDays < Thresholds.CertDays;
}

/* Пороги — те же, что у бота AlertBot (handlers.py render_servers, render_certs): приложение и бот не должны
   расходиться в том, что считать «плохо». Меняются здесь — и для окна, и для телефона, и для CLI, и для API */
public static class Thresholds
{
    public const double Disk = 85, Ram = 90, Swap = 60, TempC = 85;
    public const int CertDays = 14;

    /* Обязательные показатели для сервера, который отвечает. */
    public static IReadOnlyList<string> MissingServerMetrics(ServerStatus s)
    {
        var missing = new List<string>();
        if (s.Cpu is null) missing.Add("CPU");
        if (s.Ram is null) missing.Add(Tr("память"));
        if (s.Disk is null) missing.Add(Tr("диск"));
        /* Если датчик известен, отсутствие температуры может означать сбой мониторинга. */
        if (s.HasTempSensor && s.TempC is null) missing.Add(Tr("температура"));
        return missing;
    }

    public static IReadOnlyList<string> ForServer(ServerStatus s)
    {
        if (s.Waiting) return [];   // только что добавили, первых данных ещё нет
        if (s.NoData) return [Tr("нет данных мониторинга")];
        if (!s.Online) return [Tr("не отвечает")];
        var p = new List<string>();
        /* Не пришёл обязательный показатель — тоже проблема: иначе сломанный запрос выглядел бы как «всё хорошо» */
        var missing = MissingServerMetrics(s);
        if (missing.Count > 0) p.Add(Tr("нет данных: ") + string.Join(", ", missing));
        if (s.Disk >= Disk) p.Add(Tr($"диск {s.Disk:0}%"));
        if (s.Ram >= Ram) p.Add(Tr($"память {s.Ram:0}%"));
        if (s.Swap >= Swap) p.Add($"swap {s.Swap:0}%");
        if (s.TempC >= TempC) p.Add(Tr($"температура {s.TempC:0}°C"));
        return p;
    }

    public static IReadOnlyList<string> ForSite(SiteStatus s, DateTimeOffset now)
    {
        var p = new List<string>();
        if (s.Up is null) p.Add(Tr("нет данных проверки"));
        else if (s.Up == false) p.Add(Tr("не открывается"));
        if (s.CertExpiresAt is { } e && SiteStatus.CertWarning(e, now) && s.CertDaysLeft(now) is { } d)
            p.Add(d <= 0 ? Tr("сертификат истёк") : Tr($"сертификат кончится через {Math.Max(1, (int)Math.Floor(d))} дн."));
        return p;
    }
}

/* Периоды графиков и шаг точек: точек — около 300 на любом периоде (телефону хватает, Prometheus не нагружен) */
public enum ChartRange { Hour, Day, Week, Month }

public enum ChartMetric { Cpu, Ram, Disk, Load }

public static class Charts
{
    public static TimeSpan Length(ChartRange r) => r switch
    {
        ChartRange.Hour => TimeSpan.FromHours(1),
        ChartRange.Day => TimeSpan.FromDays(1),
        ChartRange.Week => TimeSpan.FromDays(7),
        _ => TimeSpan.FromDays(30),
    };

    public static TimeSpan Step(ChartRange r) => r switch
    {
        ChartRange.Hour => TimeSpan.FromSeconds(15),
        ChartRange.Day => TimeSpan.FromMinutes(5),
        ChartRange.Week => TimeSpan.FromMinutes(30),
        _ => TimeSpan.FromHours(2),
    };

    /* «1h», «24h», «7d», «30d» — как в адресе API */
    public static bool TryParse(string? s, out ChartRange r)
    {
        (var ok, r) = s switch
        {
            "1h" => (true, ChartRange.Hour), "24h" => (true, ChartRange.Day),
            "7d" => (true, ChartRange.Week), "30d" => (true, ChartRange.Month), _ => (false, default),
        };
        return ok;
    }

    public static bool TryParse(string? s, out ChartMetric m)
    {
        (var ok, m) = s switch
        {
            "cpu" => (true, ChartMetric.Cpu), "ram" => (true, ChartMetric.Ram),
            "disk" => (true, ChartMetric.Disk), "load" => (true, ChartMetric.Load), _ => (false, default),
        };
        return ok;
    }
}

public sealed record ChartPoint(DateTimeOffset At, double Value);
