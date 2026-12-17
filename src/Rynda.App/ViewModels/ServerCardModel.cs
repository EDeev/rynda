using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.App.Controls;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Один сервер для карточки списка и для экрана «Сервер». Живёт между обновлениями и меняется на месте
   (Update): контролы значений плавно идут к новым числам, а не рисуются заново от нуля. */
public sealed partial class ServerCardModel(string id, int index) : ObservableObject
{
    public string Id { get; } = id;
    public string Code => Id.ToUpperInvariant();
    /* Порядковый номер — от него форма «выреза» карточки (c1, c2, c3 по кругу) */
    public int Index { get; } = index;

    [ObservableProperty]
    public partial string Title { get; private set; } = id;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Metrics), nameof(Dead), nameof(CpuCaption))]
    public partial bool Online { get; private set; }

    [ObservableProperty]
    public partial double? Cpu { get; private set; }

    [ObservableProperty]
    public partial double? Ram { get; private set; }

    [ObservableProperty]
    public partial double? Disk { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSwap), nameof(NoSwap))]
    public partial double? Swap { get; private set; }

    [ObservableProperty]
    public partial double? Load1 { get; private set; }

    /* Число ядер — с ним сравнивают нагрузку; null — API его не прислал */
    public int? Cores { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTemp))]
    public partial double? Temp { get; private set; }

    [ObservableProperty]
    public partial string UptimeText { get; private set; } = "—";

    /* Первая проблема словами; null — всё в порядке */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Healthy))]
    public partial string? Problem { get; private set; }

    /* «Показателей нет: сервер не отвечает с 23:27» */
    [ObservableProperty]
    public partial string NoneText { get; private set; } = "";

    /* «Сервер не отвечает с 23:27» / «Нет связи» — для экрана сервера */
    [ObservableProperty]
    public partial string OfflineText { get; private set; } = "";

    /* Состояние: зелёная, жёлтая или красная точка */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWarn), nameof(IsDown), nameof(StateWord))]
    public partial Level State { get; private set; } = Level.Ok;

    public bool Metrics => Online;
    public bool Dead => !Online;
    public bool HasSwap => Swap is not null;
    public bool NoSwap => Swap is null;
    public bool HasTemp => Temp is not null;
    public bool Healthy => Problem is null;
    public bool IsWarn => State == Level.Warn;
    public bool IsDown => State == Level.Bad;
    public string StateWord => State switch { Level.Bad => Tr("не отвечает"), Level.Warn => Tr("есть замечание"), _ => Tr("в сети") };
    /* «Вырез» в одном из углов карточки — по кругу, как c1/c2/c3 макета */
    public CornerRadius Corner => (Index % 3) switch
    {
        0 => new CornerRadius(40, 40, 40, 14),
        1 => new CornerRadius(40, 14, 40, 40),
        _ => new CornerRadius(14, 40, 40, 40),
    };

    public string CpuCaption => Online ? "CPU" : Tr("нет данных");

    public Level CpuLevel => Levels.Cpu(Cpu);
    public Level RamLevel => Levels.Ram(Ram);
    public Level DiskLevel => Levels.Disk(Disk);
    public Level SwapLevel => Levels.Swap(Swap);

    /* Ключи памяти значений: у карточки и у экрана сервера общие, числа продолжаются, а не стартуют с нуля */
    public string Key(string metric) => $"{Id}:{metric}";
    public string KeyCpu => Key("cpu");
    public string KeyRam => Key("ram");
    public string KeyDisk => Key("disk");
    public string KeySwap => Key("swap");
    public string KeyLoad => Key("load1");
    public string KeyTemp => Key("temp");

    public void Update(ServerStatus s, DateTimeOffset now, string? offlineSince)
    {
        Title = s.Title;
        var alive = s.Online && !s.NoData;
        Online = alive;
        // Нет ответа — старые числа не оставляем: показателей нет вовсе
        Cpu = alive ? s.Cpu : null;
        Ram = alive ? s.Ram : null;
        Disk = alive ? s.Disk : null;
        Swap = alive ? s.Swap : null;
        Load1 = alive ? s.Load1 : null;
        Cores = s.Cores;
        Temp = alive ? s.TempC : null;
        UptimeText = alive && s.Uptime(now) is { } up ? ServerText.Uptime(up) : "—";
        var problems = ServerText.Problems(s);
        Problem = problems.Count > 0 ? problems[0] : null;
        State = s.Waiting ? Level.Ok : !alive ? Level.Bad : Problem is not null ? Level.Warn : Level.Ok;
        var since = offlineSince is null ? "" : Tr(" с ") + offlineSince;
        NoneText = s.Waiting ? Tr("Первые данные появятся через минуту") : Tr("Показателей нет: сервер не отвечает") + since;
        OfflineText = alive ? "" : s.Waiting ? Tr("Ждём первых данных") : offlineSince is null ? Tr("Нет связи") : Tr("Сервер не отвечает с ") + offlineSince;
        OnPropertyChanged(nameof(CpuLevel));
        OnPropertyChanged(nameof(RamLevel));
        OnPropertyChanged(nameof(DiskLevel));
        OnPropertyChanged(nameof(SwapLevel));
    }
}
