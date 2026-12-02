using Microsoft.EntityFrameworkCore;

namespace Rynda.Api.Data;

/* База rynda на dorm (#9) — схема из docs/api-design.md §4. Хранит только своё: метрики живут в Prometheus.
   Имена в базе — snake_case (UseSnakeCaseNamingConvention): так их удобно читать в psql и Metabase, как у соседних баз.
   Время — timestamptz (DateTimeOffset в UTC). Удаления в каталоге — мягкие (deleted_at), история алертов — навсегда. */
public sealed class RyndaDb(DbContextOptions<RyndaDb> options) : DbContext(options)
{
    public DbSet<Server> Servers => Set<Server>();
    public DbSet<CatalogGroup> CatalogGroups => Set<CatalogGroup>();
    public DbSet<CatalogItem> CatalogItems => Set<CatalogItem>();
    public DbSet<CatalogClock> CatalogClock => Set<CatalogClock>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();
    public DbSet<AlertPollState> AlertPollStates => Set<AlertPollState>();
    public DbSet<ObservedAlert> ObservedAlerts => Set<ObservedAlert>();
    public DbSet<AlertNotificationDelivery> AlertNotificationDeliveries => Set<AlertNotificationDelivery>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<IncidentEvent> IncidentEvents => Set<IncidentEvent>();
    public DbSet<IncidentOccurrence> IncidentOccurrences => Set<IncidentOccurrence>();
    public DbSet<IncidentProjectionState> IncidentProjectionStates => Set<IncidentProjectionState>();
    public DbSet<DataGap> DataGaps => Set<DataGap>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<AuthSecret> AuthSecrets => Set<AuthSecret>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Server>(e =>
        {
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasMaxLength(32);
            e.Property(x => x.Title).HasMaxLength(100);
            /* Начальные пять серверов записывает миграция SeedServers; в модели их нет (HasData убран): список
               правится через API, и будущая миграция не должна ни вставлять их заново, ни возвращать старые названия
               и порядок поверх правок владельца */
        });

        b.Entity<CatalogGroup>(e =>
        {
            e.Property(x => x.Code).HasMaxLength(48);
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Title).HasMaxLength(100);
            e.Property(x => x.Version).IsConcurrencyToken().ValueGeneratedOnAddOrUpdate();
            e.Property(x => x.UpdatedAt).ValueGeneratedOnAddOrUpdate();
            e.Property(x => x.ChangeSeq).ValueGeneratedOnAddOrUpdate();
            e.HasIndex(x => x.ChangeSeq);
        });

        b.Entity<CatalogItem>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(100);
            e.Property(x => x.Url).HasMaxLength(2000);
            e.Property(x => x.Note).HasMaxLength(4000);
            e.Property(x => x.CheckKind).HasMaxLength(8);
            e.Property(x => x.CheckTarget).HasMaxLength(2000);
            e.Property(x => x.Version).IsConcurrencyToken().ValueGeneratedOnAddOrUpdate();
            e.Property(x => x.UpdatedAt).ValueGeneratedOnAddOrUpdate();
            e.Property(x => x.ChangeSeq).ValueGeneratedOnAddOrUpdate();
            e.HasIndex(x => x.ChangeSeq);
            /* Группы удаляются мягко. На физическое удаление группы с кнопками стоит запрет. */
            e.HasOne<CatalogGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<CatalogClock>(e =>
        {
            e.ToTable("catalog_clock", t => t.HasCheckConstraint("ck_catalog_clock_singleton", "id = 1"));
            e.Property(x => x.Id).ValueGeneratedNever();
        });

        b.Entity<AlertEvent>(e =>
        {
            e.Property(x => x.Labels).HasColumnType("jsonb");
            e.ToTable(t => t.HasCheckConstraint("ck_alert_events_status", "status IN ('firing', 'resolved')"));
            /* одно «Проблема» или «В норме» — одна строка, сколько бы раз Alertmanager его ни показал */
            e.HasIndex(x => new { x.Fingerprint, x.StartsAt, x.Status }).IsUnique();
            e.HasIndex(x => x.ReceivedAt);
        });

        b.Entity<AlertPollState>().Property(x => x.Id).ValueGeneratedNever();

        b.Entity<ObservedAlert>(e =>
        {
            e.HasKey(x => x.Fingerprint);
            e.HasOne(x => x.AlertEvent).WithMany().HasForeignKey(x => x.AlertEventId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AlertNotificationDelivery>(e =>
        {
            e.HasOne(x => x.AlertEvent).WithMany().HasForeignKey(x => x.AlertEventId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.NextAttemptAt, x.Id });
        });

        b.Entity<Incident>(e =>
        {
            e.HasIndex(x => x.StartedAt);
            e.HasIndex(x => new { x.Key, x.ResolvedAt }).HasFilter("merged_into_id IS NULL");
            e.HasOne<Incident>().WithMany().HasForeignKey(x => x.MergedIntoId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<IncidentEvent>(e =>
        {
            e.HasKey(x => new { x.IncidentId, x.AlertEventId });
            e.HasIndex(x => x.AlertEventId).IsUnique();   // событие — в одном инциденте
            /* История — навсегда (решение владельца): удаление инцидента не должно молча стирать его связи */
            e.HasOne(x => x.Incident).WithMany().HasForeignKey(x => x.IncidentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AlertEvent>().WithMany().HasForeignKey(x => x.AlertEventId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<IncidentOccurrence>(e =>
        {
            e.HasKey(x => x.SourceEventId);
            e.Property(x => x.SourceEventId).ValueGeneratedNever();
            e.Property(x => x.IsRepeat).HasDefaultValue(false);
            e.HasIndex(x => new { x.TargetHost, x.StartedAt });
            e.HasOne(x => x.Incident).WithMany().HasForeignKey(x => x.IncidentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AlertEvent>().WithMany().HasForeignKey(x => x.SourceEventId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<IncidentProjectionState>().Property(x => x.Id).ValueGeneratedNever();

        b.Entity<Device>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Platform).HasMaxLength(30);
            e.Property(x => x.Push).HasColumnType("jsonb");
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.InstallationId);
            /* Один телефон — одна действующая подписка: иначе алерт приходил бы дважды */
            e.HasIndex(x => x.FcmToken).IsUnique().HasFilter("revoked_at IS NULL AND fcm_token IS NOT NULL")
                .HasDatabaseName("ux_devices_active_fcm_token");
        });

        b.Entity<DataGap>(e => e.ToTable(t => t.HasCheckConstraint("ck_data_gaps_period", "started_at <= ended_at")));

        /* Секреты входа — отдельно от общих настроек: GET/PATCH /settings (#23) их не видят и не трогают */
        b.Entity<AuthSecret>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Value).HasColumnType("jsonb");
        });

        b.Entity<Setting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Value).HasColumnType("jsonb");
            e.Property(x => x.Version).IsConcurrencyToken();
        });
    }
}

/* Сервер парка: имя — как метка server в Prometheus (spb, ams, prg, dorm, msk). Таблица — единственное место, где
   задаются названия, порядок и скрытые серверы (правка — PATCH /settings/servers/{name}, rynda servers …). Сервер,
   которого нет в таблице, но есть в мониторинге, добавляется сам — в конец списка, с NeedsTitle до первого названия */
public sealed class Server
{
    public required string Name { get; set; }
    public required string Title { get; set; }
    public int Sort { get; set; }
    public bool Hidden { get; set; }
    public bool NeedsTitle { get; set; }
}

/* Одна строка (id = 1) сериализует правки обеих таблиц и хранит последний курсор. */
public sealed class CatalogClock
{
    public int Id { get; set; }
    public long Cursor { get; set; }
}

public sealed class CatalogGroup
{
    public Guid Id { get; set; }
    public required string Code { get; set; }
    public required string Title { get; set; }
    public int Sort { get; set; }
    public long Version { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public long ChangeSeq { get; set; }
    public byte[]? CreateFingerprint { get; set; }
}

/* Кнопка каталога: админка, провайдер, сервис (#12) */
public sealed class CatalogItem
{
    public Guid Id { get; set; }
    public Guid? GroupId { get; set; }
    public required string Title { get; set; }
    public required string Url { get; set; }
    public string? Note { get; set; }
    public string[] Tags { get; set; } = [];
    public string? CheckKind { get; set; }
    public string? CheckTarget { get; set; }
    public int Sort { get; set; }
    public long Version { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public long ChangeSeq { get; set; }
    public byte[]? CreateFingerprint { get; set; }
}

/* Одно событие Alertmanager: «Проблема» (firing) или «В норме» (resolved) (#13) */
public sealed class AlertEvent
{
    public long Id { get; set; }
    public required string Fingerprint { get; set; }
    public required string AlertName { get; set; }
    public string? Server { get; set; }
    public string? Service { get; set; }
    public string? Severity { get; set; }
    public string? Summary { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public string Labels { get; set; } = "{}";
}

/* Отметка последнего полного опроса и источник этого снимка, включая пустой начальный снимок. */
public sealed class AlertPollState
{
    public int Id { get; set; }
    public DateTimeOffset FirstSuccessfulAt { get; set; }
    public DateTimeOffset LastSuccessfulAt { get; set; }
    public DateTimeOffset AlertmanagerStartedAt { get; set; }
}

/* Факт присутствия в Alertmanager переживает перезапуск Rynda. Заглушенный алерт остаётся открытым. */
public sealed class ObservedAlert
{
    public required string Fingerprint { get; set; }
    public long AlertEventId { get; set; }
    public required AlertEvent AlertEvent { get; set; }
    public DateTimeOffset SourceStartsAt { get; set; }
    public bool FiringConsidered { get; set; }
    public bool NotifyResolution { get; set; }
    public DateTimeOffset? FirstMissingAt { get; set; }
    public string? PrometheusRuleKey { get; set; }
    public string? PrometheusLabelKey { get; set; }
    public DateTimeOffset? PrometheusActiveAt { get; set; }
    public DateTimeOffset? PrometheusStartedAt { get; set; }
    public DateTimeOffset? LastObservedAt { get; set; }
    public DateTimeOffset? AlertmanagerStartedAt { get; set; }
    public DateTimeOffset? UnknownSince { get; set; }
}

/* Записывается в транзакции с событием. Без DeviceId это доставка в SignalR. */
public sealed class AlertNotificationDelivery
{
    public long Id { get; set; }
    public long AlertEventId { get; set; }
    public required AlertEvent AlertEvent { get; set; }
    public Guid? DeviceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public bool Delivered { get; set; }
}

/* Инцидент — связанные события одного сбоя (#37) */
public sealed class Incident
{
    public long Id { get; set; }
    public required string Key { get; set; }
    public required string Title { get; set; }
    public string? Server { get; set; }
    public string? Service { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public long? MergedIntoId { get; set; }
    public int Flaps { get; set; }
}

public sealed class IncidentEvent
{
    public long IncidentId { get; set; }
    public Incident Incident { get; set; } = null!;
    public long AlertEventId { get; set; }
}

/* Подтверждённые границы одного срабатывания. Ссылка в IncidentEvents хранится для каждого исходного события. */
public sealed class IncidentOccurrence
{
    public long SourceEventId { get; set; }
    public long IncidentId { get; set; }
    public Incident Incident { get; set; } = null!;
    public string? TargetHost { get; set; }
    public IncidentSignal Signal { get; set; }
    public bool IsRepeat { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset SeenThrough { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
}

public enum IncidentSignal { Independent, NodeExporter, SshProbe, DirectTarget }

public sealed class IncidentProjectionState
{
    public int Id { get; set; }
    public long LastEventId { get; set; }
}

/* Когда API не работал (dorm лежал): в истории и сводке — «данных нет», а не «всё хорошо» */
public sealed class DataGap
{
    public long Id { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public required string Reason { get; set; }
}

/* Устройство владельца со своим токеном входа: в базе — только SHA-256 токена */
public sealed class Device
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string Platform { get; set; }
    public required byte[] TokenHash { get; set; }
    /* Постоянный идентификатор установки приложения (создаётся при первом запуске): повторный вход той же установки
       заменяет прежнюю запись, а два разных устройства с одинаковым названием друг друга не выкидывают */
    public Guid? InstallationId { get; set; }
    public string? FcmToken { get; set; }
    public string? Push { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/* Общие настройки владельца: тема, тихие часы, день сводки (#23) */
public sealed class Setting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public long Version { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/* Секрет входа: хеш пароля (ключ password) — только для входа, наружу не отдаётся никогда */
public sealed class AuthSecret
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
