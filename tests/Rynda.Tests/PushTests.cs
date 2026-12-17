using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Client;
using Rynda.Core;
using Rynda.Push;
using Rynda.Relay;

namespace Rynda.Tests;

public sealed class PushEnvelopeTests
{
    static NotificationEvent Message(string body = "Магазин не отвечает") => new(73, "f", "SiteDown", "firing", "web", null, "critical", "Проблема", body, false, DateTimeOffset.UnixEpoch, null);

    [Fact]
    public void Only_the_phone_reads_the_text()
    {
        var key = PushEnvelope.NewKey();
        var closed = PushEnvelope.Seal(key, Message(), RelayApi.MaxSealed);
        Assert.Equal(Message(), PushEnvelope.Open(key, closed));
        Assert.DoesNotContain("SiteDown", Encoding.UTF8.GetString(Convert.FromBase64String(closed)));
        Assert.NotEqual(closed, PushEnvelope.Seal(key, Message(), RelayApi.MaxSealed));
        Assert.Null(PushEnvelope.Open(PushEnvelope.NewKey(), closed));
        var bytes = Convert.FromBase64String(closed);
        bytes[^1] ^= 1;
        Assert.Null(PushEnvelope.Open(key, Convert.ToBase64String(bytes)));
        Assert.Null(PushEnvelope.Open(key, "не base64"));
        Assert.Null(PushEnvelope.Open(key, "AQ=="));
        Assert.Null(PushEnvelope.Open(key, null));
    }

    /* Строка из одних эмодзи: в JSON каждый - 12 байт, а в строке - два знака. Укорачивание обязано закончиться */
    [Fact(Timeout = 10_000)]
    public async Task Text_of_emoji_still_fits()
    {
        await Task.Yield();
        var (key, smile) = (PushEnvelope.NewKey(), string.Concat(Enumerable.Repeat("😀", 240)));
        foreach (var message in new[] { Message(smile), Message(smile) with { AlertName = smile[..192], Server = smile[..128], Service = smile[..192] } })
        {
            var closed = PushEnvelope.Seal(key, message, RelayApi.MaxSealed);
            Assert.True(closed.Length <= RelayApi.MaxSealed);
            var opened = PushEnvelope.Open(key, closed)!;
            Assert.StartsWith("😀😀😀", opened.Body);
            Assert.Equal("critical", opened.Severity);   // иначе ночью телефон промолчал бы
        }
    }

    [Fact]
    public void Long_text_is_cut_not_lost()
    {
        var key = PushEnvelope.NewKey();
        var closed = PushEnvelope.Seal(key, Message(string.Concat(Enumerable.Repeat("😀ё", 3000))), RelayApi.MaxSealed);
        Assert.True(closed.Length <= RelayApi.MaxSealed);
        var opened = PushEnvelope.Open(key, closed)!;
        Assert.StartsWith("😀ё😀", opened.Body);
        Assert.EndsWith("...", opened.Body);
        Assert.DoesNotContain('\uFFFD', opened.Body);
    }
}

/* Firebase понарошку: запоминает, что ему прислали, и отвечает, что велят */
sealed class FakeFirebase : HttpMessageHandler, IFirebaseAccessToken
{
    public List<JsonElement> Sent { get; } = [];
    public Func<HttpResponseMessage> Answer { get; set; } = () => new(HttpStatusCode.OK);
    public Task<string> GetAsync(CancellationToken ct) => Task.FromResult("токен-google");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Sent.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("message").Clone());
        return Answer();
    }

    public static HttpResponseMessage Gone() => new(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":{"details":[{"errorCode":"UNREGISTERED"}]}}""") };
}

sealed class RelayFactory(FakeFirebase firebase, Dictionary<string, string>? settings = null, string? directory = null) : WebApplicationFactory<RelayService>
{
    public string Folder { get; } = directory ?? Directory.CreateTempSubdirectory("rynda-relay-").FullName;
    public TimeSpan Shift;

    sealed class Clock(RelayFactory owner) : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + owner.Shift; }

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        b.UseSetting("Directory", Folder);
        b.UseSetting("Firebase:ProjectId", "rynda-test");
        foreach (var (k, v) in settings ?? []) b.UseSetting(k, v);
        b.ConfigureServices(s =>
        {
            s.AddSingleton<TimeProvider>(new Clock(this));
            s.AddSingleton<IFirebaseAccessToken>(firebase);
            s.AddSingleton(new HttpClient(firebase, disposeHandler: false) { BaseAddress = FcmClient.Address });
        });
    }
}

public sealed class RelayTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<string> Key(HttpClient http) => (await (await http.PostAsync("/v1/installations", null, Ct)).Content.ReadFromJsonAsync(RelayJson.Default.RelayKey, Ct))!.Key;

    static async Task<HttpResponseMessage> Push(HttpClient http, string? key, RelayMessage message)
    {
        using var r = new HttpRequestMessage(HttpMethod.Post, "/v1/push") { Content = JsonContent.Create(message, RelayJson.Default.RelayMessage) };
        if (key is not null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return await http.SendAsync(r, Ct);
    }

    static async Task<string> Code(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync(RelayJson.Default.RelayProblem, Ct))!.Code;

    [Fact]
    public async Task Message_goes_to_firebase_as_is()
    {
        var firebase = new FakeFirebase();
        await using var relay = new RelayFactory(firebase);
        var http = relay.CreateClient();
        var key = await Key(http);
        Assert.Equal(HttpStatusCode.NoContent, (await Push(http, key, new RelayMessage("phone", 900, "c2VjcmV0"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Push(http, key, new RelayMessage("phone", 900, Id: 73))).StatusCode);
        Assert.Equal(("phone", """{"e":"c2VjcmV0"}""", "900s", "high"), (firebase.Sent[0].GetProperty("token").GetString(), firebase.Sent[0].GetProperty("data").GetRawText(),
            firebase.Sent[0].GetProperty("android").GetProperty("ttl").GetString(), firebase.Sent[0].GetProperty("android").GetProperty("priority").GetString()));
        Assert.Equal("""{"id":"73"}""", firebase.Sent[1].GetProperty("data").GetRawText());
        var metrics = await http.GetStringAsync("/metrics", Ct);
        Assert.Contains("rynda_relay_push_total{result=\"delivered\"} 2\n", metrics);
        Assert.Contains("rynda_relay_active_installations 1\n", metrics);
        /* На диске - только секрет подписи */
        Assert.Equal(["relay.secret"], Directory.GetFiles(relay.Folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Keys_are_checked_survive_a_restart_and_can_be_revoked()
    {
        var firebase = new FakeFirebase();
        await using var relay = new RelayFactory(firebase);
        var http = relay.CreateClient();
        var (key, other) = (await Key(http), await Key(http));
        var message = new RelayMessage("phone", 60, "eA==");
        foreach (var bad in new[] { null, "", "rk1_", "rk1_AAAA", key[..^2] + (key[^2] == 'A' ? "BB" : "AA"), new string('x', 5000) })
            Assert.Equal("invalid_key", await Code(await Push(http, bad, message)));
        Assert.Empty(firebase.Sent);

        await using var again = new RelayFactory(firebase, directory: relay.Folder);
        http = again.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await Push(http, key, message)).StatusCode);
        var id = new Keys(relay.Folder, TimeProvider.System).Read(key)!;
        await File.WriteAllTextAsync(Path.Combine(relay.Folder, "blocked.txt"), $"# отозваны\n{id}  # рассылал спам\n", Ct);
        again.Shift = TimeSpan.FromSeconds(11);
        Assert.Equal("blocked", await Code(await Push(http, key, message)));
        Assert.Equal(HttpStatusCode.NoContent, (await Push(http, other, message)).StatusCode);
    }

    [Fact]
    public async Task Limits_hold_and_pass_with_time()
    {
        var firebase = new FakeFirebase();
        await using var relay = new RelayFactory(firebase, new() { ["Limits:PerInstallationHour"] = "2", ["Limits:PerPhoneHour"] = "3", ["Limits:NewPerAddressDay"] = "2" });
        var http = relay.CreateClient();
        var (one, two) = (await Key(http), await Key(http));
        var many = await http.PostAsync("/v1/installations", null, Ct);
        Assert.Equal((HttpStatusCode.TooManyRequests, "limit"), (many.StatusCode, await Code(many)));
        var message = new RelayMessage("phone", 60, "eA==");
        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.NoContent, (await Push(http, one, message)).StatusCode);
        var over = await Push(http, one, message);
        Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
        Assert.InRange(over.Headers.RetryAfter!.Delta!.Value.TotalMinutes, 59, 60);
        Assert.Equal(HttpStatusCode.NoContent, (await Push(http, two, message)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Push(http, two, message)).StatusCode);   // этому телефону уже хватит
        Assert.Equal(3, firebase.Sent.Count);
        relay.Shift = TimeSpan.FromMinutes(61);
        Assert.Equal(HttpStatusCode.NoContent, (await Push(http, one, message)).StatusCode);
    }

    [Fact]
    public void Old_names_are_forgotten()
    {
        var clock = new Movable();
        var window = new Window(1, TimeSpan.FromHours(1), clock);
        for (var i = 0; i < 1000; i++) Assert.Null(window.Take("телефон " + i));
        Assert.Equal(1000, window.Kept);
        clock.Now += TimeSpan.FromMinutes(61);
        Assert.Null(window.Take("новый"));
        Assert.Equal(1, window.Kept);
    }

    sealed class Movable : TimeProvider { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }

    [Fact]
    public async Task Address_is_taken_from_the_end_where_the_proxy_wrote_it()
    {
        await using var relay = new RelayFactory(new FakeFirebase(), new() { ["Limits:NewPerAddressDay"] = "1" });
        var http = relay.CreateClient();
        async Task<HttpStatusCode> New(string forwarded)
        {
            using var r = new HttpRequestMessage(HttpMethod.Post, "/v1/installations");
            r.Headers.Add("X-Forwarded-For", forwarded);
            return (await http.SendAsync(r, Ct)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.Created, await New("203.0.113.5"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await New("1.2.3.4, 203.0.113.5"));
        Assert.Equal(HttpStatusCode.Created, await New("2001:db8:1:2::1"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await New("2001:db8:1:2:ffff::9"));   // та же сеть /64
        Assert.Equal(HttpStatusCode.Created, await New("2001:db8:1:3::1"));
    }

    [Fact]
    public async Task Firebase_answers_are_translated()
    {
        var firebase = new FakeFirebase();
        await using var relay = new RelayFactory(firebase);
        var http = relay.CreateClient();
        var key = await Key(http);
        var message = new RelayMessage("phone", 60, "eA==");
        firebase.Answer = FakeFirebase.Gone;
        Assert.Equal("unregistered", await Code(await Push(http, key, message)));
        firebase.Answer = () => new(HttpStatusCode.ServiceUnavailable);
        Assert.Equal("unavailable", await Code(await Push(http, key, message)));
        firebase.Answer = () => new(HttpStatusCode.BadRequest);
        Assert.Equal("invalid", await Code(await Push(http, key, message)));
        var sent = firebase.Sent.Count;
        foreach (var bad in new RelayMessage[] { new(null, 60, "eA=="), new("phone", 60), new("phone", 60, "eA==", -5), new("phone", -1, "eA=="), new("phone", 60, "<b>"), new("phone", 60, new string('A', 3601)), new("пробел тут", 60, "eA==") })
            Assert.Equal("invalid", await Code(await Push(http, key, bad)));
        Assert.Equal(sent, firebase.Sent.Count);
    }
}

public sealed class ServiceAccountTests
{
    [Fact]
    public async Task Signs_an_assertion_and_keeps_the_token_until_it_is_old()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rsa = RSA.Create(2048);
        var file = Path.Combine(Directory.CreateTempSubdirectory("rynda-sa-").FullName, "sa.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { client_email = "push@test", private_key = rsa.ExportPkcs8PrivateKeyPem() }), ct);
        var calls = new List<string>();
        using var http = new HttpClient(new Handler(body =>
        {
            calls.Add(body);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"t" + calls.Count + "\",\"expires_in\":3600}") };
        }));
        var clock = new Clock();
        var account = new ServiceAccount(file, http, clock);
        Assert.Equal("t1", await account.GetAsync(ct));
        clock.Now = clock.Now.AddMinutes(50);
        Assert.Equal("t1", await account.GetAsync(ct));
        clock.Now = clock.Now.AddMinutes(6);
        Assert.Equal("t2", await account.GetAsync(ct));

        var parts = Uri.UnescapeDataString(calls[0].Split("assertion=")[1]).Split('.');
        byte[] Raw(string s) => System.Buffers.Text.Base64Url.DecodeFromChars(s);
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Raw(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var claims = JsonDocument.Parse(Raw(parts[1])).RootElement;
        Assert.Equal(("push@test", ServiceAccount.TokenUrl, 3600L), (claims.GetProperty("iss").GetString(), claims.GetProperty("aud").GetString(), claims.GetProperty("exp").GetInt64() - claims.GetProperty("iat").GetInt64()));
    }

    sealed class Clock : TimeProvider { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
    sealed class Handler(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => answer(await r.Content!.ReadAsStringAsync(ct));
    }
}

/* Весь путь: сервер Rynda, посредник, Firebase понарошку, телефон */
public sealed class PushRouteTests
{
    const string Perm = "постоянный-пароль-2", Push = "/rynda/api/settings/push";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class Switch : HttpMessageHandler
    {
        public HttpMessageHandler? To;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            To is null ? throw new HttpRequestException("нет связи") : new HttpMessageInvoker(To, false).SendAsync(r, ct);
    }

    static async Task<T> Read<T>(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(Ct));
        return (await r.Content.ReadFromJsonAsync<T>(ApiClient.Json, Ct))!;
    }

    static async Task<(ApiFactory Api, HttpClient Phone)> Start(Switch relay, Dictionary<string, string>? more = null, Action<IServiceCollection>? services = null)
    {
        var api = await ApiFactory.StartAsync(new(more ?? []) { ["Relay:Url"] = "http://relay.test" }, s =>
        {
            s.AddHttpClient("rynda-relay").ConfigurePrimaryHttpMessageHandler(() => relay);
            services?.Invoke(s);
        }, empty: true);
        await api.SetPasswordAsync(Perm, temporary: false);
        var login = await Read<LoginResponse>(await api.Anonymous().PostAsJsonAsync("/rynda/api/auth/login", new { password = Perm, deviceName = "телефон", platform = "android" }, Ct));
        var phone = api.Anonymous();
        phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        return (api, phone);
    }

    static Task<HttpResponseMessage> Subscribe(HttpClient phone, byte[]? key) =>
        phone.PutAsJsonAsync("/rynda/api/devices/current/push", new PushRegistrationRequest("phone-token", Key: key is null ? null : Convert.ToBase64String(key)), Ct);

    static async Task<string?> Test(HttpClient phone) => (await Read<PushTestResult>(await phone.PostAsync(Push + "/test", null, Ct))).Problem;

    [Fact]
    public async Task Relay_is_switched_on_tested_and_gets_a_new_key_when_the_old_one_dies()
    {
        var firebase = new FakeFirebase();
        await using var first = new RelayFactory(firebase);
        var wire = new Switch();
        var (api, phone) = await Start(wire);
        await using var lease = api;
        Assert.Equal(new PushInfo("off", null, false), await Read<PushInfo>(await phone.GetAsync(Push, Ct)));

        /* Посредник не отвечает - не включаем и говорим об этом */
        var refused = await phone.PutAsJsonAsync(Push, new PushModeRequest(true), Ct);
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        Assert.Contains("не отвечает", await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal("off", (await Read<PushInfo>(await phone.GetAsync(Push, Ct))).Mode);

        wire.To = first.Server.CreateHandler();
        Assert.Equal("relay", (await Read<PushInfo>(await phone.PutAsJsonAsync(Push, new PushModeRequest(true), Ct))).Mode);
        Assert.Contains("не подписан", await Test(phone));
        Assert.Equal(HttpStatusCode.BadRequest, (await phone.PutAsJsonAsync("/rynda/api/devices/current/push", new PushRegistrationRequest("phone-token", Key: "eA=="), Ct)).StatusCode);

        var key = PushEnvelope.NewKey();
        (await Subscribe(phone, key)).EnsureSuccessStatusCode();
        Assert.Null(await Test(phone));
        var data = Assert.Single(firebase.Sent).GetProperty("data");
        Assert.Equal(["e", "id"], data.EnumerateObject().Select(x => x.Name));
        var message = PushEnvelope.Open(key, data.GetProperty("e").GetString())!;
        Assert.True(message.IsTest);
        Assert.Contains("сломается", message.Body);

        /* Посредника переставили, секрет новый: сервер сам берёт новый ключ */
        await using var second = new RelayFactory(firebase);
        wire.To = second.Server.CreateHandler();
        Assert.Null(await Test(phone));
        Assert.Equal(2, firebase.Sent.Count);

        firebase.Answer = () => new(HttpStatusCode.InternalServerError);
        Assert.Contains("503", await Test(phone));
        Assert.Contains("503", (await Read<PushInfo>(await phone.GetAsync(Push, Ct))).Problem);
        firebase.Answer = () => new(HttpStatusCode.OK);
        Assert.Null(await Test(phone));
        Assert.Equal(new PushInfo("relay", null, true), await Read<PushInfo>(await phone.GetAsync(Push, Ct)));

        Assert.Equal("off", (await Read<PushInfo>(await phone.PutAsJsonAsync(Push, new PushModeRequest(false), Ct))).Mode);
        Assert.Contains("выключены", await Test(phone));
    }

    /* Свой Firebase главнее: сервис Rynda не участвует, номер события - для приложений старше 2.0 */
    [Fact]
    public async Task Own_firebase_goes_directly()
    {
        var firebase = new FakeFirebase();
        var (api, phone) = await Start(new Switch(), new() { ["Firebase:ServiceAccountFile"] = "/x/sa.json", ["Firebase:ProjectId"] = "rynda-test" }, s =>
        {
            s.AddSingleton<IFirebaseAccessToken>(firebase);
            s.AddHttpClient("firebase-messaging").ConfigurePrimaryHttpMessageHandler(() => firebase);
        });
        await using var lease = api;
        Assert.Equal("direct", (await Read<PushInfo>(await phone.GetAsync(Push, Ct))).Mode);
        Assert.Equal(HttpStatusCode.Conflict, (await phone.PutAsJsonAsync(Push, new PushModeRequest(true), Ct)).StatusCode);
        (await Subscribe(phone, null)).EnsureSuccessStatusCode();
        Assert.Contains("Обновите", await Test(phone));
        var key = PushEnvelope.NewKey();
        (await Subscribe(phone, key)).EnsureSuccessStatusCode();
        Assert.Null(await Test(phone));
        var data = Assert.Single(firebase.Sent).GetProperty("data");
        Assert.True(long.Parse(data.GetProperty("id").GetString()!) > 0);
        Assert.NotNull(PushEnvelope.Open(key, data.GetProperty("e").GetString()));
    }
}
