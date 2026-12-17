using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Rynda.Core;

namespace Rynda.Client;

/* Что не так со снимком: файл не архив, нет манифеста, формат новее, данные повреждены — словами для человека */
public sealed class SnapshotException(string message, Exception? inner = null) : Exception(message, inner);

/* Чего не хватает в снимке: часть не загрузилась при сборке (part — «incidents», «series:web:disk»; reason — почему) */
public sealed record SnapshotMissing(string Part, string Reason);

/* Описание снимка (manifest.json): что за файл, когда сделан и что было открыто в приложении; Missing — что не вошло */
public sealed record SnapshotManifest(int Format, DateTimeOffset CreatedAt, string App, string Section, string? Server, string Range,
    IReadOnlyList<SnapshotMissing>? Missing = null);

/* Прочитанный снимок: манифест и тексты JSON-файлов без расширения (summary, services, server-web…) */
public sealed class SnapshotContents(SnapshotManifest manifest, IReadOnlyDictionary<string, string> entries)
{
    public SnapshotManifest Manifest { get; } = manifest;
    public IReadOnlyDictionary<string, string> Entries { get; } = entries;

    public string? Entry(string name) => Entries.GetValueOrDefault(name);
}

/* Файл снимка .rynda — ZIP-архив: manifest.json и JSON-файлы данных в том же виде, что в docs/design/karman/data
   (каждый ответ API в обёртке {origin, at, offlineReason, data}). Открывается без сети: данные читает FixtureRyndaData.
   Один формат для окна, телефона и командной строки */
public static class SnapshotArchive
{
    public const string Extension = ".rynda";
    public const int FormatVersion = 1;
    public const string ManifestName = "manifest.json";

    public static readonly IReadOnlyList<string> Sections = ["servers", "services", "sites", "bases", "alerts", "history", "settings"];
    public static readonly IReadOnlyList<string> Ranges = ["1h", "24h", "7d", "30d"];

    /* Пределы чтения: снимок — сотни килобайт, а чужой файл может оказаться «бомбой». Файл - на каждый сервер и по два на базу,
       а записей у Rynda бывает до 500 */
    const int MaxEntries = 2000;
    const int MaxEntryBytes = 16 * 1024 * 1024;
    const int MaxTotalBytes = 64 * 1024 * 1024;

    static readonly JsonSerializerOptions Json = new(ApiClient.Json)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /* Данные снимка проверяются так же строго, как ответы живого API: пропущенное обязательное поле — ошибка файла */
    static readonly JsonSerializerOptions Strict = new(ApiClient.Json)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    static readonly string[] MetricNames = ["cpu", "ram", "disk", "load"];

    /* Записать файл целиком и только потом поставить на место: сорвалась запись (диск полон, носитель вынули) — прежний файл
       цел. Временный файл — рядом, под уникальным именем и только новый (CreateNew: чужую ссылку или файл не затрёт) */
    public static void WriteFileAtomic(string path, Action<Stream> write)
    {
        var full = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            /* Снимок — это данные серверов и каталог админок: файл только для владельца (0600), а если файл уже был —
               с его правами, не шире. UnixCreateMode задаёт права при создании, окна доступа с чужими правами нет */
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temp, options))
            {
                if (!OperatingSystem.IsWindows() && File.Exists(full)) File.SetUnixFileMode(temp, File.GetUnixFileMode(full));
                write(output);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /* «история инцидентов, графики web» — для предупреждения «Снимок сохранён без: …» */
    public static string MissingText(IReadOnlyList<SnapshotMissing>? missing)
    {
        if (missing is not { Count: > 0 }) return "";
        var parts = new List<string>();
        foreach (var m in missing)
        {
            var text = m.Part switch
            {
                "services" => Tr("сервисы и сайты"), "certs" => Tr("сертификаты"), "catalog" => Tr("каталог"),
                "alerts-history" => Tr("история алертов"), "alerts-rules" => Tr("правила алертов"), "incidents" => Tr("история инцидентов"),
                "watches" => Tr("базы"), var p when p.StartsWith("watch:", StringComparison.Ordinal) => Tr("графики базы ") + p["watch:".Length..],
                var p when p.StartsWith("series:", StringComparison.Ordinal) => Tr("графики ") + p.Split(':')[1],
                var p => p,
            };
            if (!parts.Contains(text)) parts.Add(text);
        }
        return string.Join(", ", parts);
    }

    public static void Write(Stream output, SnapshotManifest manifest, IReadOnlyDictionary<string, string> entries)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Add(zip, ManifestName, JsonSerializer.Serialize(manifest, Json));
        foreach (var (name, text) in entries) Add(zip, name + ".json", text);
    }

    static void Add(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(new UTF8Encoding(false).GetBytes(text));
    }

    public static SnapshotContents Read(Stream input)
    {
        ZipArchive zip;
        try { zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true); }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException)
        {
            throw new SnapshotException(Tr("Файл не похож на снимок Rynda: это не архив .rynda или он повреждён."), e);
        }
        using (zip)
        {
            if (zip.Entries.Count > MaxEntries) throw new SnapshotException(Tr("Файл не похож на снимок Rynda: в нём слишком много файлов."));
            var texts = new Dictionary<string, string>();
            long total = 0;
            try
            {
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith('/') || !entry.FullName.EndsWith(".json", StringComparison.Ordinal)) continue;
                    var name = entry.FullName[..^".json".Length];
                    if (!ValidName(name) && name != "manifest") continue;
                    if (texts.ContainsKey(name)) throw new SnapshotException(Tr($"Снимок повреждён: «{entry.FullName}» встречается дважды."));
                    using var stream = entry.Open();
                    var text = ReadBounded(stream, ref total);
                    try { JsonDocument.Parse(text).Dispose(); }
                    catch (JsonException e) { throw new SnapshotException(Tr($"Снимок повреждён: «{entry.FullName}» — не JSON."), e); }
                    texts[name] = text;
                }
            }
            catch (InvalidDataException e) { throw new SnapshotException(Tr("Снимок повреждён: архив не читается до конца."), e); }
            catch (IOException e) { throw new SnapshotException(Tr("Снимок повреждён: архив не читается до конца."), e); }

            if (!texts.Remove("manifest", out var manifestText))
                throw new SnapshotException(Tr("Файл не похож на снимок Rynda: в архиве нет manifest.json."));
            var manifest = ParseManifest(manifestText);
            ValidateSummary(texts.GetValueOrDefault("summary"));
            ValidateTyped(texts);
            return new SnapshotContents(manifest, texts);
        }
    }

    /* Имя файла данных: summary, services, server-web… — только строчные латиница, цифры, «_» и «-» */
    static bool ValidName(string name) =>
        name.StartsWith("server-", StringComparison.Ordinal) ? ServerCodes.IsValid(name["server-".Length..]) : ServerCodes.IsValid(name);

    static string ReadBounded(Stream stream, ref long total)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Write(chunk, 0, n);
            total += n;
            if (buffer.Length > MaxEntryBytes || total > MaxTotalBytes)
                throw new SnapshotException(Tr("Файл не похож на снимок Rynda: данные в нём слишком велики."));
        }
        try { return new UTF8Encoding(false, true).GetString(buffer.ToArray()); }
        catch (DecoderFallbackException e) { throw new SnapshotException(Tr("Снимок повреждён: файл в архиве не в кодировке UTF-8."), e); }
    }

    static SnapshotManifest ParseManifest(string text)
    {
        SnapshotManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<SnapshotManifest>(text, Json); }
        catch (JsonException e) { throw new SnapshotException(Tr("Снимок повреждён: manifest.json не читается."), e); }
        if (manifest is null) throw new SnapshotException(Tr("Снимок повреждён: manifest.json пуст."));
        if (manifest.Format > FormatVersion)
            throw new SnapshotException(Tr($"Снимок сделан более новой версией Rynda (формат {manifest.Format}). Обновите приложение."));
        if (manifest.Format != FormatVersion)
            throw new SnapshotException(Tr($"Неизвестный формат снимка: {manifest.Format}."));
        if (!Sections.Contains(manifest.Section)) throw new SnapshotException(Tr($"Снимок повреждён: неизвестный раздел «{manifest.Section}»."));
        if (!Ranges.Contains(manifest.Range)) throw new SnapshotException(Tr($"Снимок повреждён: неизвестный период «{manifest.Range}»."));
        if (manifest.Missing is { } missing && missing.Any(m => m is null || m.Part is null || m.Reason is null))
            throw new SnapshotException(Tr("Снимок повреждён: неверный перечень недостающего в манифесте."));
        if (manifest.Server is not null && !ServerCodes.IsValid(manifest.Server))
            throw new SnapshotException(Tr("Снимок повреждён: неверный код сервера в манифесте."));
        return manifest;
    }

    /* Без сводки (серверы и алерты) приложению нечего показать: лучше сказать сразу, чем упасть на экране */
    static void ValidateSummary(string? text)
    {
        if (text is null) throw new SnapshotException(Tr("Снимок неполный: в нём нет summary.json."));
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var ok = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("at", out _)
            && Dig(root, "servers", "data", "servers") is { ValueKind: JsonValueKind.Array }
            && Dig(root, "servers", "at") is not null
            && Dig(root, "alerts", "data") is { ValueKind: JsonValueKind.Object }
            && Dig(root, "alerts", "at") is not null;
        if (!ok) throw new SnapshotException(Tr("Снимок повреждён: в summary.json нет серверов или алертов."));
    }

    static JsonElement? Dig(JsonElement e, params string[] names)
    {
        foreach (var name in names)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e)) return null;
        }
        return e;
    }

    /* Каждый файл разбирается в те же типы, что ответы API: битая структура — SnapshotException сейчас, а не вылет на экране */
    static void ValidateTyped(Dictionary<string, string> texts)
    {
        foreach (var (name, text) in texts)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                switch (name)
                {
                    case "summary":
                        Reply<ServersResponse>(Dig(root, "servers")!.Value, MonitoringResponseValidation.IsComplete);
                        Reply<AlertsResponse>(Dig(root, "alerts")!.Value, MonitoringResponseValidation.IsComplete);
                        _ = root.GetProperty("at").GetDateTimeOffset();
                        break;
                    case "services": Reply<ServicesResponse>(root, MonitoringResponseValidation.IsComplete); break;
                    case "certs": Reply<IReadOnlyList<CertInfo>>(root, MonitoringResponseValidation.IsComplete); break;
                    case "catalog": Reply<CatalogResponse>(root, c => Present(c.Groups) && Present(c.Items) && c.Items.All(i => Present(i.Tags))); break;
                    case "alerts-history": Reply<AlertHistoryResponse>(root, h => Present(h.Events)); break;
                    case "alerts-rules": Reply<AlertRulesResponse>(root, r => Present(r.Rules)); break;
                    case "incidents": Reply<IncidentsResponse>(root, i => Present(i.Incidents)); break;
                    case "watches": Reply<WatchesResponse>(root, w => Present(w.Items) && w.Items.All(i => i.Title.Length > 0 && i.Target.Length > 0)); break;
                    case var n when n.StartsWith("watch-", StringComparison.Ordinal): Reply<SeriesResponse>(root, x => Present(x.Points)); break;
                    case var n when n.StartsWith("server-", StringComparison.Ordinal): ServerFile(root); break;
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException
                                          or NullReferenceException or ArgumentException)
            {
                throw new SnapshotException(Tr($"Снимок повреждён: «{name}.json» не соответствует формату данных Rynda."), e);
            }
        }
    }

    static bool Present<T>(IReadOnlyList<T>? values) => MonitoringResponseValidation.Present(values);

    /* check — полнота данных (в том числе пустые элементы внутри списков, которые разбор допускает) */
    static void Reply<T>(JsonElement reply, Func<T, bool> check)
    {
        _ = reply.GetProperty("at").GetDateTimeOffset();
        if (reply.GetProperty("data").Deserialize<T>(Strict) is not { } value || !check(value)) throw new JsonException(Tr("неполные данные"));
    }

    static void ServerFile(JsonElement reply)
    {
        _ = reply.GetProperty("at").GetDateTimeOffset();
        var data = reply.GetProperty("data");
        _ = data.GetProperty("range").GetString() ?? throw new JsonException(Tr("нет периода"));
        var series = data.GetProperty("series");
        foreach (var metric in MetricNames)
        {
            var one = series.GetProperty(metric);
            if (one.GetProperty("points").Deserialize<List<ChartPoint>>(Strict) is not { } points || !Present(points)) throw new JsonException(Tr("нет точек"));
            _ = one.GetProperty("at").GetDateTimeOffset();
            _ = one.GetProperty("from").GetDateTimeOffset();
            _ = one.GetProperty("to").GetDateTimeOffset();
        }
    }
}
