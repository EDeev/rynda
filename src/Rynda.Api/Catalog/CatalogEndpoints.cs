using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Api.Catalog;

internal static class CatalogEndpoints
{
    /* Даже при шести байтах JSON на символ 48 кнопок со всеми заполненными полями
       занимают меньше 3 МиБ вместе с группами. У клиента предел 4 МиБ на ответ. */
    const int PageSize = 48;

    readonly record struct PageRequest(int Offset, long? Cursor);
    internal static void Map(RouteGroupBuilder api)
    {
        var catalog = api.MapGroup("/catalog");
        catalog.MapGet("", ReadAsync).Produces<CatalogResponse>();
        catalog.MapGet("/page", ReadPageAsync).Produces<CatalogPage>();
        catalog.MapPost("/groups", CreateGroupAsync).Produces<CatalogGroupEntry>(201).Produces<CatalogGroupEntry>();
        catalog.MapPatch("/groups/{id:guid}", EditGroupAsync).Produces<CatalogGroupEntry>();
        catalog.MapDelete("/groups/{id:guid}", DeleteGroupAsync).Produces<CatalogGroupEntry>();
        catalog.MapPost("/items", CreateItemAsync).Produces<CatalogItemEntry>(201).Produces<CatalogItemEntry>();
        catalog.MapPatch("/items/{id:guid}", EditItemAsync).Produces<CatalogItemEntry>();
        catalog.MapDelete("/items/{id:guid}", DeleteItemAsync).Produces<CatalogItemEntry>();
    }

    static Task<IResult> ReadAsync(long? since, bool? status, RyndaDb db, CatalogStatusService checks, CancellationToken ct) =>
        ReadSnapshotAsync(since, null, status is true, db, checks, ct);

    static Task<IResult> ReadPageAsync(int? offset, long? cursor, bool? status, RyndaDb db, CatalogStatusService checks,
        CancellationToken ct)
    {
        if (offset is < 0 or > (int.MaxValue - PageSize) || cursor is < 0 || (offset is > 0 && cursor is null))
            return Task.FromResult(Problems.BadRequest(Tr("Для следующей страницы укажите offset из nextOffset и курсор первой страницы.")));

        return ReadSnapshotAsync(null, new PageRequest(offset ?? 0, cursor), status is true, db, checks, ct);
    }

    static async Task<IResult> ReadSnapshotAsync(long? since, PageRequest? page, bool status, RyndaDb db,
        CatalogStatusService checks, CancellationToken ct)
    {
        if (since is < 0) return Problems.BadRequest(Tr("Курсор каталога должен быть неотрицательным."));
        /* Счётчик, группы и кнопки должны читаться из одного снимка, даже если между SELECT сохранилась правка. */
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var cursor = await db.CatalogClock.Select(clock => clock.Cursor).SingleAsync(ct);
        if (since > cursor) return Problems.BadRequest(Tr("Курсор новее каталога. Запросите каталог целиком, без since."));
        if (page?.Cursor is { } expected && expected != cursor)
            return Problems.Of(409, "catalog_changed", Tr("Каталог изменился"), Tr("Запросите каталог снова с первой страницы."));

        var groups = db.CatalogGroups.AsNoTracking();
        var items = db.CatalogItems.AsNoTracking();
        if (since is { } previous)
        {
            groups = groups.Where(row => row.ChangeSeq > previous);
            items = items.Where(row => row.ChangeSeq > previous);
        }
        else
        {
            groups = groups.Where(row => row.DeletedAt == null);
            items = items.Where(row => row.DeletedAt == null);
        }

        groups = groups.OrderBy(row => row.Sort).ThenBy(row => row.Id);
        items = items.OrderBy(row => row.Sort).ThenBy(row => row.Id);
        if (page is { } request)
        {
            groups = groups.Skip(request.Offset).Take(PageSize + 1);
            items = items.Skip(request.Offset).Take(PageSize + 1);
        }

        var groupRows = await groups.ToListAsync(ct);
        var itemRows = await items.ToListAsync(ct);
        await tx.CommitAsync(ct);

        int? nextOffset = null;
        if (page is { } readPage && (groupRows.Count > PageSize || itemRows.Count > PageSize))
        {
            nextOffset = readPage.Offset + PageSize;
            if (groupRows.Count > PageSize) groupRows.RemoveAt(PageSize);
            if (itemRows.Count > PageSize) itemRows.RemoveAt(PageSize);
        }

        IReadOnlyDictionary<Guid, CatalogStatus>? statuses = null;
        if (status && since is null)
            statuses = await checks.ReadAsync(itemRows.Where(row => row.CheckKind is not null)
                .Select(row => (row.Id, row.Url, row.CheckKind, row.CheckTarget)), ct);
        var groupEntries = groupRows.Select(GroupEntry).ToArray();
        var itemEntries = itemRows.Select(row => ItemEntry(row,
            row.CheckKind is null ? null : statuses?.GetValueOrDefault(row.Id, CatalogStatus.Unknown))).ToArray();
        return page is null
            ? Results.Ok(new CatalogResponse(cursor, groupEntries, itemEntries))
            : Results.Ok(new CatalogPage(cursor, nextOffset, groupEntries, itemEntries));
    }

    static async Task<IResult> CreateGroupAsync(NewCatalogGroup body, RyndaDb db, CancellationToken ct)
    {
        var title = body.Title?.Trim();
        if (!CatalogInputs.IsLabel(title, 100)) return InvalidTitle();
        if (!CatalogInputs.IsCode(body.Code))
            return Problems.BadRequest(Tr("Код группы — до 48 символов: строчные латинские буквы и цифры, через дефис."));
        if (body.Sort < 0 || body.Id == Guid.Empty)
            return Problems.BadRequest(Tr("Укажите неотрицательный порядок и непустой UUID."));

        var id = body.Id ?? Guid.NewGuid();
        var fingerprint = Fingerprint(new { body.Code, Title = title, body.Sort });
        await using var tx = await BeginWriteAsync(db, ct);
        var existing = await db.CatalogGroups.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
            return ReplayMatches(existing.CreateFingerprint, fingerprint)
                ? Results.Ok(GroupEntry(existing))
                : Conflict(GroupEntry(existing));

        var sameCode = await db.CatalogGroups.SingleOrDefaultAsync(row => row.Code == body.Code, ct);
        if (sameCode is not null)
            return Conflict(GroupEntry(sameCode), "catalog_group_code_taken", Tr("Код группы уже занят."),
                Tr("Выберите другой код. Коды удалённых групп сохраняются."));

        var row = new CatalogGroup { Id = id, Code = body.Code!, Title = title!, Sort = body.Sort, CreateFingerprint = fingerprint };
        db.CatalogGroups.Add(row);
        await SaveAsync(db, tx, ct);
        return Results.Created($"/rynda/api/catalog/groups/{id}", GroupEntry(row));
    }

    static async Task<IResult> EditGroupAsync(Guid id, EditCatalogGroup body, RyndaDb db, CancellationToken ct)
    {
        if (body.Version < 1) return InvalidVersion();
        if ((body.Title, body.Sort) is (null, null)) return Problems.BadRequest(Tr("Укажите title или sort."));
        var title = body.Title?.Trim();
        if (body.Title is not null && !CatalogInputs.IsLabel(title, 100)) return InvalidTitle();
        if (body.Sort < 0) return InvalidSort();

        await using var tx = await BeginWriteAsync(db, ct);
        var row = await db.CatalogGroups.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (row is null) return GroupNotFound();
        if (row.Version != body.Version || row.DeletedAt is not null) return Conflict(GroupEntry(row));
        if (title is not null) row.Title = title;
        if (body.Sort is { } sort) row.Sort = sort;
        await SaveAsync(db, tx, ct);
        return Results.Ok(GroupEntry(row));
    }

    static async Task<IResult> DeleteGroupAsync(Guid id, long? version, RyndaDb db, TimeProvider clock, CancellationToken ct)
    {
        if (version is null or < 1) return InvalidVersion();
        await using var tx = await BeginWriteAsync(db, ct);
        var row = await db.CatalogGroups.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (row is null) return GroupNotFound();
        if (row.Version != version || row.DeletedAt is not null) return Conflict(GroupEntry(row));
        if (await db.CatalogItems.AnyAsync(item => item.GroupId == id && item.DeletedAt == null, ct))
            return Conflict(GroupEntry(row), "catalog_group_not_empty", Tr("В группе остались кнопки."),
                Tr("Переместите или удалите кнопки, затем удалите группу."));

        row.DeletedAt = clock.GetUtcNow();
        await SaveAsync(db, tx, ct);
        return Results.Ok(GroupEntry(row));
    }

    static async Task<IResult> CreateItemAsync(NewCatalogItem body, RyndaDb db, CancellationToken ct)
    {
        var title = body.Title?.Trim();
        if (!CatalogInputs.IsLabel(title, 100)) return InvalidTitle();
        if (!CatalogInputs.IsUrl(body.Url)) return InvalidUrl();
        if (!CatalogInputs.IsNote(body.Note)) return InvalidNote();
        var tags = CatalogInputs.NormalizeTags(body.Tags ?? []);
        if (tags is null) return InvalidTags();
        if (body.Sort < 0 || body.Id == Guid.Empty)
            return Problems.BadRequest(Tr("Укажите неотрицательный порядок и непустой UUID."));

        var check = CatalogInputs.NormalizeCheck(body.Url!, body.Check);
        if (!CatalogInputs.IsCheckAllowed(body.Url!, check)) return InvalidCheck();
        var id = body.Id ?? Guid.NewGuid();
        var fingerprint = Fingerprint(new { body.GroupId, Title = title, body.Url, body.Note, Tags = tags, body.Sort, Check = check });
        await using var tx = await BeginWriteAsync(db, ct);
        var existing = await db.CatalogItems.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
            return ReplayMatches(existing.CreateFingerprint, fingerprint)
                ? Results.Ok(ItemEntry(existing))
                : Conflict(ItemEntry(existing));
        if (!await IsActiveGroupAsync(db, body.GroupId, ct)) return GroupNotFound();

        var row = new CatalogItem
        {
            Id = id, GroupId = body.GroupId, Title = title!, Url = body.Url!, Note = body.Note, Tags = tags,
            Sort = body.Sort, CheckKind = check?.Kind, CheckTarget = check?.Target, CreateFingerprint = fingerprint,
        };
        db.CatalogItems.Add(row);
        await SaveAsync(db, tx, ct);
        return Results.Created($"/rynda/api/catalog/items/{id}", ItemEntry(row));
    }

    static async Task<IResult> EditItemAsync(Guid id, EditCatalogItem body, RyndaDb db, CancellationToken ct)
    {
        if (body.Version < 1) return InvalidVersion();
        if ((body.Title, body.Url, body.Tags, body.Sort) is (null, null, null, null)
            && (body.GroupId.ValueKind, body.Note.ValueKind, body.Check.ValueKind) ==
                (JsonValueKind.Undefined, JsonValueKind.Undefined, JsonValueKind.Undefined))
            return Problems.BadRequest(Tr("Укажите, какие поля кнопки поменять."));
        var title = body.Title?.Trim();
        if (body.Title is not null && !CatalogInputs.IsLabel(title, 100)) return InvalidTitle();
        if (body.Url is not null && !CatalogInputs.IsUrl(body.Url)) return InvalidUrl();
        var tags = body.Tags is null ? null : CatalogInputs.NormalizeTags(body.Tags);
        if (body.Tags is not null && tags is null) return InvalidTags();
        if (body.Sort < 0) return InvalidSort();

        Guid? groupId;
        string? note;
        CatalogCheck? requestedCheck;
        try
        {
            groupId = ReadNullable<Guid?>(body.GroupId);
            note = ReadNullable<string>(body.Note);
            requestedCheck = ReadNullable<CatalogCheck>(body.Check);
        }
        catch (JsonException)
        {
            return Problems.BadRequest(Tr("Поле groupId принимает UUID, note — строку, check — объект с полями kind и target. Значение null очищает поле."));
        }
        if (!CatalogInputs.IsNote(note)) return InvalidNote();

        await using var tx = await BeginWriteAsync(db, ct);
        var row = await db.CatalogItems.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (row is null) return ItemNotFound();
        if (row.Managed) return Watches.WatchException.Managed().Result;
        if (row.Version != body.Version || row.DeletedAt is not null) return Conflict(ItemEntry(row));
        if (body.GroupId.ValueKind != JsonValueKind.Undefined)
        {
            if (!await IsActiveGroupAsync(db, groupId, ct)) return GroupNotFound();
            row.GroupId = groupId;
        }

        var url = body.Url ?? row.Url;
        if (body.Check.ValueKind != JsonValueKind.Undefined)
        {
            var check = CatalogInputs.NormalizeCheck(url, requestedCheck);
            if (!CatalogInputs.IsCheckAllowed(url, check)) return InvalidCheck();
            (row.CheckKind, row.CheckTarget) = (check?.Kind, check?.Target);
        }
        else if (body.Url is not null && !CatalogInputs.IsCheckAllowed(url, CheckOf(row)))
        {
            (row.CheckKind, row.CheckTarget) = (null, null);
        }

        row.Url = url;
        if (title is not null) row.Title = title;
        if (body.Note.ValueKind != JsonValueKind.Undefined) row.Note = note;
        if (tags is not null) row.Tags = tags;
        if (body.Sort is { } sort) row.Sort = sort;
        await SaveAsync(db, tx, ct);
        return Results.Ok(ItemEntry(row));
    }

    static async Task<IResult> DeleteItemAsync(Guid id, long? version, RyndaDb db, TimeProvider clock, CancellationToken ct)
    {
        if (version is null or < 1) return InvalidVersion();
        await using var tx = await BeginWriteAsync(db, ct);
        var row = await db.CatalogItems.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (row is null) return ItemNotFound();
        if (row.Managed) return Watches.WatchException.Managed().Result;
        if (row.Version != version || row.DeletedAt is not null) return Conflict(ItemEntry(row));

        row.DeletedAt = clock.GetUtcNow();
        await SaveAsync(db, tx, ct);
        return Results.Ok(ItemEntry(row));
    }

    static async Task<IDbContextTransaction> BeginWriteAsync(RyndaDb db, CancellationToken ct)
    {
        var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            /* Блокировка берётся до проверки версии и состояния группы. После ожидания SELECT видит свежий снимок. */
            await db.Database.ExecuteSqlRawAsync("SELECT id FROM catalog_clock WHERE id = 1 FOR UPDATE", ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    static async Task SaveAsync(RyndaDb db, IDbContextTransaction tx, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    static Task<bool> IsActiveGroupAsync(RyndaDb db, Guid? groupId, CancellationToken ct) => groupId is null
        ? Task.FromResult(true)
        : db.CatalogGroups.AnyAsync(row => row.Id == groupId && row.DeletedAt == null, ct);

    static T? ReadNullable<T>(JsonElement value) => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        ? default
        : value.Deserialize<T>(CatalogInputs.JsonOptions);

    static byte[] Fingerprint<T>(T value) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, CatalogInputs.JsonOptions));
    static bool ReplayMatches(byte[]? original, byte[] fingerprint) => original is not null && original.AsSpan().SequenceEqual(fingerprint);

    static CatalogGroupEntry GroupEntry(CatalogGroup row) =>
        new(row.Id, row.Code, row.Title, row.Sort, row.Version, row.UpdatedAt, row.DeletedAt);

    static CatalogItemEntry ItemEntry(CatalogItem row, CatalogStatus? status = null) =>
        new(row.Id, row.GroupId, row.Title, row.Url, row.Note, row.Tags, row.Sort, CheckOf(row),
            row.Version, row.UpdatedAt, row.DeletedAt, status, row.Managed);

    static CatalogCheck? CheckOf(CatalogItem row) => row.CheckKind is { } kind ? new(kind, row.CheckTarget) : null;

    static IResult Conflict<T>(T current, string code = "conflict", string? title = null, string? detail = null) =>
        Results.Problem(statusCode: 409, title: title ?? Tr("Конфликт правок"),
            detail: detail ?? Tr("Запись изменилась, была удалена или уже создана с таким UUID. Проверьте актуальные данные."), extensions:
            new Dictionary<string, object?> { ["code"] = code, ["current"] = current });

    static IResult GroupNotFound() => Problems.Of(404, "catalog_group_not_found", Tr("Группа не найдена"), Tr("Укажите существующую группу."));
    static IResult ItemNotFound() => Problems.Of(404, "catalog_item_not_found", Tr("Кнопка не найдена"), Tr("Укажите существующую кнопку."));
    static IResult InvalidTitle() => Problems.BadRequest(Tr("Название — от 1 до 100 знаков, без управляющих и невидимых символов."));
    static IResult InvalidSort() => Problems.BadRequest(Tr("Порядок — неотрицательное целое."));
    static IResult InvalidVersion() => Problems.BadRequest(Tr("Укажите текущую версию записи (целое число от 1)."));
    static IResult InvalidUrl() => Problems.BadRequest(Tr("Нужна абсолютная ссылка HTTP или HTTPS, без логина и пароля."));
    static IResult InvalidNote() => Problems.BadRequest(Tr("Заметка — до 4000 знаков, без управляющих символов кроме переноса строки и табуляции."));
    static IResult InvalidTags() => Problems.BadRequest(Tr("Допускается до 20 непустых тегов, каждый до 50 знаков без управляющих и невидимых символов."));
    static IResult InvalidCheck() => Problems.BadRequest(Tr("Укажите цель blackbox (ссылку HTTP(S)), разрешённую проверку для этой ссылки или null."));
}
