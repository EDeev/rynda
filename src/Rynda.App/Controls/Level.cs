using Rynda.Core;

namespace Rynda.App.Controls;

/* Уровень показателя: от него зависит цвет кольца, полоски и точки */
public enum Level { None, Ok, Warn, Bad }

/* Пороги уровня. «Плохо» — по Rynda.Core.Thresholds (те же, что у API, CLI и бота), «внимание» — чуть раньше.
   У процессора своего порога в Core нет — берётся общий для макета: 90 % плохо, 78 % внимание */
public static class Levels
{
    const double DefaultBad = 90, DefaultWarn = 78;

    public static Level Of(double? value, double bad = DefaultBad, double warn = DefaultWarn) =>
        value is not { } v ? Level.None : v >= bad ? Level.Bad : v >= warn ? Level.Warn : Level.Ok;

    public static Level Cpu(double? v) => Of(v);
    public static Level Ram(double? v) => Of(v, Thresholds.Ram);
    public static Level Disk(double? v) => Of(v, Thresholds.Disk);
    public static Level Swap(double? v) => Of(v, Thresholds.Swap, 45);
    public static Level Temp(double? v) => Of(v, Thresholds.TempC, 75);

    /* Состояние объекта наблюдения: нет данных — серый, есть проблемы — «плохо» */
    public static Level Of(Target t) => t.Healthy ? Level.Ok : Level.Bad;
}
