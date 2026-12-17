using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Снимок состояния (.rynda) для окна: собрать из текущих данных и открыть из файла. Формат и сборка — в Rynda.Client,
   здесь только переходник от IRyndaData */
public static class SnapshotFiles
{
    static Func<CancellationToken, Task<(Fetched<T> Data, string? Reason)>> Part<T>(Func<CancellationToken, Task<Reply<T>>> load) =>
        async ct =>
        {
            var r = await load(ct);
            return (r.Data, r.OfflineReason);
        };

    public static SnapshotSources Sources(IRyndaData data) => new(
        Part(ct => data.ServersAsync(ct)),
        Part(ct => data.AlertsAsync(ct)),
        Part(ct => data.ServicesAsync(ct)),
        Part(ct => data.CertsAsync(ct)),
        Part(ct => data.CatalogAsync(ct)),
        Part(ct => data.AlertHistoryAsync(SnapshotCollector.HistoryDays, ct)),
        Part(ct => data.AlertRulesAsync(ct)),
        Part(ct => data.IncidentsAsync(null, ct)),
        async (server, metric, range, ct) => (await data.SeriesAsync(server, metric, range, ct)).Data)
    {
        Watches = Part(ct => data.WatchesAsync(ct)),
        WatchSeries = async (id, metric, range, ct) => (await data.WatchSeriesAsync(id, metric, range, ct)).Data,
    };

    /* Собрать данные и записать архив в поток. section — «servers»…«settings», server — открытый сервер или null */
    /* Возвращает перечень того, что не вошло в снимок («история инцидентов, графики web»), или пустую строку */
    public static async Task<string> SaveAsync(IRyndaData data, Stream output, string section, string? server, ChartRange range,
        TimeProvider? time = null, CancellationToken ct = default)
    {
        var builder = await SnapshotCollector.CollectAsync(Sources(data), section, server, range,
            $"{AppInfo.Name} {AppInfo.Version}", (time ?? TimeProvider.System).GetUtcNow(), ct);
        builder.Write(output);
        return SnapshotArchive.MissingText(builder.Missing);
    }

    /* Открыть снимок: источник данных поверх файла, без сети */
    public static FixtureRyndaData Open(SnapshotContents contents) => FixtureRyndaData.FromSnapshot(name => contents.Entry(name), contents.Manifest.Missing);

    public static string SectionName(Section section) => section.ToString().ToLowerInvariant();

    public static Section ParseSection(string name) =>
        Enum.TryParse<Section>(name, ignoreCase: true, out var s) ? s : Section.Servers;
}
