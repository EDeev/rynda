using Rynda.Client;

namespace Rynda.App.Services;

/* Ответ источника данных: значение, когда оно получено (At) и откуда (Origin: живое или из кеша на устройстве).
   OfflineReason — почему связи нет, словами для человека; у живого ответа его нет. Экран показывает «данные от …»,
   если IsLive = false. */
public sealed record Reply<T>(Fetched<T> Data, string? OfflineReason = null)
{
    public T Value => Data.Value;
    public DateTimeOffset At => Data.At;
    public DataOrigin Origin => Data.Origin;
    public bool IsLive => Data.Origin == DataOrigin.Live;

    public Reply(T value, DateTimeOffset at, DataOrigin origin = DataOrigin.Live, string? offlineReason = null)
        : this(new Fetched<T>(value, at, origin), offlineReason) { }
}
