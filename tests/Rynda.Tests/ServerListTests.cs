using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Data;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Tests;

/* Список серверов — одно место для правки (GET/PATCH /settings/servers) и автодобавление новых из мониторинга */
public class ServerListTests
{
    const string Perm = "постоянный-пароль-2";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static async Task<(ApiFactory Api, HttpClient Http, FakePrometheus Prom)> Start()
    {
        var prom = new FakePrometheus();
        var api = await ApiFactory.StartAsync(new(), s => s.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => prom));
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        return (api, http, prom);
    }

    static async Task<ServerListResponse> List(HttpClient http) =>
        (await http.GetFromJsonAsync<ServerListResponse>("/rynda/api/settings/servers", Json, Ct))!;

    static async Task<IReadOnlyList<ServerStatus>> Servers(HttpClient http) =>
        (await http.GetFromJsonAsync<ServersResponse>("/rynda/api/servers", Json, Ct))!.Servers;

    static Task<HttpResponseMessage> Patch(HttpClient http, string name, object body) =>
        http.PatchAsJsonAsync($"/rynda/api/settings/servers/{name}", body, Ct);

    [Fact]
    public async Task List_has_seeded_servers_in_order_and_monitoring_state()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        var l = await List(http);
        Assert.Equal(["spb", "ams", "prg", "msk", "dorm"], l.Servers.Select(s => s.Name));
        Assert.Equal([1, 2, 3, 4, 5], l.Servers.Select(s => s.Position));
        Assert.All(l.Servers, s => Assert.True(s.InMonitoring));
        Assert.All(l.Servers, s => Assert.False(s.NeedsTitle || s.Hidden));
    }

    /* Сервер есть в мониторинге, а в списке нет — сам добавляется в конец и просит название */
    [Fact]
    public async Task New_server_from_monitoring_is_added_and_asks_for_title()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Override[PromQueries.Up] = FakePrometheus.UpWith("vps9");
        var servers = await Servers(http);
        var added = servers[^1];
        Assert.Equal(("vps9", "vps9", true), (added.Id, added.Title, added.NeedsTitle));

        var l = await List(http);
        var entry = l.Servers.Single(s => s.Name == "vps9");
        Assert.Equal((6, true, true), (entry.Position, entry.NeedsTitle, entry.InMonitoring));

        /* Название задано — подсказка пропадает, в /servers новое название сразу, без ожидания кеша */
        Assert.Equal(HttpStatusCode.OK, (await Patch(http, "vps9", new { title = "  Новый VPS  " })).StatusCode);
        added = (await Servers(http)).Single(s => s.Id == "vps9");
        Assert.Equal(("Новый VPS", false), (added.Title, added.NeedsTitle));
    }

    /* Ошибка в метках мониторинга не заваливает список: за раз — не больше 5, имя не по формату — не добавляется */
    [Fact]
    public async Task Auto_add_is_limited_and_skips_bad_names()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Override[PromQueries.Up] = FakePrometheus.UpWith([.. Enumerable.Range(1, 8).Select(i => $"n{i}"), "10.0.0.1:9100"]);
        await Servers(http);
        var l = await List(http);
        Assert.Equal(["n1", "n2", "n3", "n4", "n5"], l.Servers.Skip(5).Select(s => s.Name));
        Assert.DoesNotContain(l.Servers, s => s.Name.Contains(':'));
        /* Сервер с плохим именем виден — пропадать молча он не должен — и с объяснением, почему его нельзя назвать */
        var bad = (await Servers(http)).Single(s => s.Id == "10.0.0.1:9100");
        Assert.Contains("метку", bad.NotListed);
        Assert.Equal("добавится в список при следующем опросе", (await Servers(http)).Single(s => s.Id == "n6").NotListed);

        /* Следующий опрос (кеш сброшен правкой) добавляет остальных */
        await Patch(http, "spb", new { title = "Питер" });
        await Servers(http);
        Assert.Equal(13, (await List(http)).Servers.Count);
    }

    /* Список полон (50, скрытые тоже считаются) — новый не добавляется, но об этом сказано; удалили лишний — добавился */
    [Fact]
    public async Task Full_list_says_so_and_frees_after_remove()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.Servers.AddRange(Enumerable.Range(1, 45).Select(i => new Server { Name = $"old{i}", Title = $"old{i}", Sort = 10 + i, Hidden = true }));
            await db.SaveChangesAsync(Ct);
        }
        prom.Override[PromQueries.Up] = FakePrometheus.UpWith("fresh");
        var fresh = (await Servers(http)).Single(s => s.Id == "fresh");
        Assert.Contains("уже 50", fresh.NotListed);
        Assert.Equal(45, (await http.GetFromJsonAsync<ServersResponse>("/rynda/api/servers", Json, Ct))!.Hidden);

        /* old1 мониторинг не видит — remove удаляет запись совсем, место освобождается */
        var r = await http.DeleteAsync("/rynda/api/settings/servers/old1", Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.DoesNotContain((await r.Content.ReadFromJsonAsync<ServerListResponse>(Json, Ct))!.Servers, s => s.Name == "old1");
        fresh = (await Servers(http)).Single(s => s.Id == "fresh");
        Assert.Null(fresh.NotListed);
        Assert.True(fresh.NeedsTitle);
    }

    static async Task<ServerListResponse> Delete(HttpClient http, string name)
    {
        var r = await http.DeleteAsync($"/rynda/api/settings/servers/{name}", Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<ServerListResponse>(Json, Ct))!;
    }

    /* Убрать: мониторинг не видит — удалить запись; видит — скрыть (иначе вернулся бы сам); не ответил — скрыть */
    [Fact]
    public async Task Remove_deletes_or_hides()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        Assert.True((await Delete(http, "ams")).Servers.Single(s => s.Name == "ams").Hidden);

        prom.Override[PromQueries.Up] = FakePrometheus.Vector(("spb", "1"), ("ams", "1"), ("msk", "1"), ("dorm", "1"));
        var l = await Delete(http, "prg");
        Assert.DoesNotContain(l.Servers, s => s.Name == "prg");
        Assert.Equal(Enumerable.Range(1, 4), l.Servers.Select(s => s.Position));

        /* Сейчас мониторинг сервера не видит (Prometheus перезапустился, опросил ещё не всех), но за последний час
           видел — скрыть, а не удалить с названием и местом */
        prom.Override[PromQueries.Up] = FakePrometheus.Vector(("spb", "1"), ("ams", "1"));
        prom.Override[PromQueries.SeenRecently] = FakePrometheus.UpWith();
        var msk0 = (await Delete(http, "msk")).Servers.Single(s => s.Name == "msk");
        Assert.Equal((true, "Москва", false), (msk0.Hidden, msk0.Title, msk0.InMonitoring));
        Assert.Equal(HttpStatusCode.OK, (await Patch(http, "msk", new { hidden = false })).StatusCode);
        prom.Override.Remove(PromQueries.SeenRecently);

        /* Мгновенный ответ жив, а история за час пуста или запрос к ней упал — «неизвестно»: скрыть */
        prom.Override[PromQueries.Up] = FakePrometheus.Vector(("spb", "1"), ("ams", "1"));
        prom.Override[PromQueries.SeenRecently] = FakePrometheus.Vector();
        Assert.True((await Delete(http, "msk")).Servers.Single(s => s.Name == "msk").Hidden);
        await Patch(http, "msk", new { hidden = false });
        prom.Override[PromQueries.SeenRecently] = """{"status":"error","errorType":"timeout","error":"query timed out"}""";
        Assert.True((await Delete(http, "msk")).Servers.Single(s => s.Name == "msk").Hidden);
        await Patch(http, "msk", new { hidden = false });
        prom.Override.Remove(PromQueries.SeenRecently);
        /* Решение «удалить» — именно по часовой истории */
        Assert.Contains(prom.Queries, q => q == PromQueries.SeenRecently);

        /* Prometheus работает меньше часа (переустановлен без истории, простоял дольше часа) — история неполна:
           сервера нет в ней, но удалять нельзя — скрыть */
        prom.Override[PromQueries.Up] = FakePrometheus.Vector(("spb", "1"), ("ams", "1"));
        prom.Override[PromQueries.PrometheusUptime] = """{"status":"success","data":{"resultType":"vector","result":[{"metric":{},"value":[1794394422,"120"]}]}}""";
        var ams1 = (await Delete(http, "msk")).Servers.Single(s => s.Name == "msk");
        Assert.Equal((true, "Москва"), (ams1.Hidden, ams1.Title));
        await Patch(http, "msk", new { hidden = false });
        prom.Override.Remove(PromQueries.PrometheusUptime);

        /* Prometheus ответил, но пусто (только перезапустился) — это «неизвестно»: скрыть, а не удалить с названием */
        prom.Override[PromQueries.Up] = FakePrometheus.Vector();
        var dorm = (await Delete(http, "dorm")).Servers.Single(s => s.Name == "dorm");
        Assert.Equal((true, "Домашний сервер"), (dorm.Hidden, dorm.Title));

        prom.Down = true;
        Assert.True((await Delete(http, "msk")).Servers.Single(s => s.Name == "msk").Hidden);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync("/rynda/api/settings/servers/nope", Ct)).StatusCode);
    }

    /* Скрытый сервер не отдаёт ни карточку, ни графики */
    [Fact]
    public async Task Hidden_server_has_no_card_or_series()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        await Patch(http, "ams", new { hidden = true });
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/rynda/api/servers/ams", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/rynda/api/servers/ams/series", Ct)).StatusCode);
    }

    /* С временным паролем список не виден и не правится (политика «вход и постоянный пароль») */
    [Fact]
    public async Task Temporary_password_cannot_see_or_edit_list()
    {
        var prom = new FakePrometheus();
        await using var api = await ApiFactory.StartAsync(new(), s => s.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => prom));
        await api.SetPasswordAsync("временный-пароль-1", temporary: true);
        var (http, _) = await api.LoginAsync("временный-пароль-1");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/rynda/api/settings/servers", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Patch(http, "spb", new { title = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.DeleteAsync("/rynda/api/settings/servers/spb", Ct)).StatusCode);
    }

    /* «Нужно название» снимается только названием, а не перестановкой или скрытием */
    [Fact]
    public async Task Needs_title_survives_move_and_hide()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Override[PromQueries.Up] = FakePrometheus.UpWith("vps9");
        await Servers(http);
        await Patch(http, "vps9", new { position = 1 });
        await Patch(http, "vps9", new { hidden = true });
        await Patch(http, "vps9", new { hidden = false });
        var e = (await List(http)).Servers[0];
        Assert.Equal(("vps9", true), (e.Name, e.NeedsTitle));
        /* Ровно 60 знаков — можно; на место N (последнее) — можно */
        Assert.Equal(HttpStatusCode.OK, (await Patch(http, "vps9", new { title = new string('я', 60), position = 6 })).StatusCode);
        var last = (await List(http)).Servers[^1];
        Assert.Equal(("vps9", 6, false), (last.Name, last.Position, last.NeedsTitle));
    }

    /* Окно графика — от API (целые секунды), точки — внутри него */
    [Fact]
    public async Task Series_carry_window()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        var r = (await http.GetFromJsonAsync<SeriesResponse>("/rynda/api/servers/dorm/series?metric=cpu&range=1h", Json, Ct))!;
        Assert.Equal(TimeSpan.FromHours(1), r.To - r.From);
        Assert.Equal(0, r.To!.Value.Millisecond);
        Assert.Equal(4, r.Points.Count);
        Assert.All(r.Points, p => Assert.InRange(p.At, r.From!.Value, r.To.Value));
    }

    [Fact]
    public async Task Move_hide_and_restore()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        Assert.Equal(HttpStatusCode.OK, (await Patch(http, "dorm", new { position = 1 })).StatusCode);
        Assert.Equal(["dorm", "spb", "ams", "prg", "msk"], (await Servers(http)).Select(s => s.Id));
        /* Место больше длины — в конец */
        await Patch(http, "dorm", new { position = 99 });
        Assert.Equal("dorm", (await List(http)).Servers[^1].Name);

        /* Скрытый не показывается и не возвращается сам, хотя мониторинг его видит */
        await Patch(http, "ams", new { hidden = true });
        Assert.DoesNotContain(await Servers(http), s => s.Id == "ams");
        var services = await http.GetFromJsonAsync<ServicesResponse>("/rynda/api/services", Json, Ct);
        Assert.DoesNotContain(services!.Services, s => s.Server == "ams");
        var ams = (await List(http)).Servers.Single(s => s.Name == "ams");
        Assert.Equal((true, true), (ams.Hidden, ams.InMonitoring));

        await Patch(http, "ams", new { hidden = false });
        Assert.Contains(await Servers(http), s => s.Id == "ams");
        Assert.Equal([1, 2, 3, 4, 5], (await List(http)).Servers.Select(s => s.Position));
    }

    [Fact]
    public async Task Edit_validates_input()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        Assert.Equal(HttpStatusCode.BadRequest, (await Patch(http, "spb", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Patch(http, "spb", new { title = "   " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Patch(http, "spb", new { title = new string('я', 61) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Patch(http, "spb", new { title = "СПб\u202Eтест" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Patch(http, "spb", new { title = "СПб\nтест" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Patch(http, "spb", new { title = "СПб\u2028тест" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Patch(http, "spb", new { position = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Patch(http, "nope", new { title = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Patch(http, Uri.EscapeDataString("spb'; drop table servers;--"), new { title = "x" })).StatusCode);
        Assert.Equal("Санкт-Петербург", (await List(http)).Servers[0].Title);

        /* Без входа — нельзя */
        var anon = api.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PatchAsJsonAsync("/rynda/api/settings/servers/spb", new { title = "x" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/rynda/api/settings/servers", Ct)).StatusCode);
    }

    /* Prometheus лежит — список для правки всё равно есть, «в мониторинге» — неизвестно */
    [Fact]
    public async Task List_works_without_prometheus()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Down = true;
        var l = await List(http);
        Assert.Equal(5, l.Servers.Count);
        Assert.All(l.Servers, s => Assert.Null(s.InMonitoring));
        Assert.Equal(HttpStatusCode.OK, (await Patch(http, "spb", new { title = "Питер" })).StatusCode);
    }
}
