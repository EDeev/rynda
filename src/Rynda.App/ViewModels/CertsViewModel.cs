using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Controls;
using Rynda.App.Services;

namespace Rynda.App.ViewModels;

/* Строка сертификата: срок, полоска «осталось из 90 дней» и предупреждение, если меньше 14 дней */
public sealed record CertRow(string Host, string Until, int Days, double Percent, Level Level)
{
    public bool IsWarning => Level == Level.Bad;
    public bool IsSoon => Level == Level.Warn;
    public bool IsFine => Level is not (Level.Bad or Level.Warn);
}

/* Сертификаты: открывается поверх раздела через навигатор (Session.Navigator.Push), «Назад» — Pop */
public sealed partial class CertsViewModel(AppSession session, IRyndaData data) : ScreenViewModel(session, data)
{
    /* Меньше стольких дней — предупреждение (то же, что Thresholds.CertDays) */
    public const int WarnDays = 14;
    /* Срок жизни сертификата, от которого считается полоска */
    public const int FullDays = 90;

    public override string Title => Tr("Сертификаты");

    [ObservableProperty]
    public partial IReadOnlyList<CertRow> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial string NearestDays { get; private set; } = "—";

    [ObservableProperty]
    public partial string NearestHost { get; private set; } = "";

    [ObservableProperty]
    public partial string Count { get; private set; } = "0";

    [ObservableProperty]
    public partial string WarningCount { get; private set; } = "0";

    [ObservableProperty]
    public partial string WarningLabel { get; private set; } = Tr("предупреждений нет");

    [ObservableProperty]
    public partial bool HasWarnings { get; private set; }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        var certs = Unique((await Data.CertsAsync(ct)).Value);
        Rows = certs.Select(c =>
        {
            var warn = c.Warning || c.DaysLeft < WarnDays;
            var level = warn ? Level.Bad : c.DaysLeft < 30 ? Level.Warn : Level.Ok;
            return new CertRow(Labels.Host(c.Url), Tr("до ") + Labels.DateYear(c.ExpiresAt), (int)Math.Round(c.DaysLeft),
                Math.Clamp(c.DaysLeft / FullDays * 100, 2, 100), level);
        }).ToList();
        var warnings = Rows.Count(r => r.IsWarning);
        Count = Rows.Count.ToString();
        WarningCount = warnings.ToString();
        HasWarnings = warnings > 0;
        WarningLabel = warnings > 0 ? Tr("истекают скоро") : Tr("предупреждений нет");
        NearestDays = Rows.Count > 0 ? Rows[0].Days.ToString() : "—";
        NearestHost = Rows.Count > 0 ? Rows[0].Host : "";
    }

    /* Один хост — одна строка: у хоста может быть несколько проверяемых адресов, берём с самым ранним сроком */
    public static List<Rynda.Core.CertInfo> Unique(IEnumerable<Rynda.Core.CertInfo> certs) =>
        certs.GroupBy(c => Labels.Host(c.Url), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(c => c.DaysLeft).First())
            .OrderBy(c => c.DaysLeft).ToList();

    [RelayCommand]
    void Back() => Session.Navigator.Pop();
}
