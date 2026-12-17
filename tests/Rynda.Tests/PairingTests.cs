using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Auth;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Cli;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class ConnectCodeTests
{
    [Fact]
    public void Text_survives_typing_by_hand()
    {
        var code = new ConnectCode("192.168.1.5:8790", "4K7M92X0", "0123456789ABCDEF");
        Assert.Equal("192.168.1.5:8790#4K7M-92X0-0123-4567-89AB-CDEF", code.Text);
        Assert.Equal(code, ConnectCode.Parse(code.Link));
        Assert.Equal(code, ConnectCode.Parse(" 192.168.1.5:8790 # 4k7m 92xo  oi23-4567-89ab-cdef\n"));
        Assert.Equal(new ConnectCode("rynda.example.org", "4K7M92X0", null), ConnectCode.Parse("rynda.example.org#4K7M-92X0"));
        Assert.Null(ConnectCode.Parse("rynda.example.org"));
        Assert.Null(ConnectCode.Parse(null));
    }

    [Theory]
    [InlineData("#4K7M-92X0")]
    [InlineData("rynda.example.org#4K7M")]
    [InlineData("rynda.example.org#4K7M-92X0-0123")]
    [InlineData("rynda.example.org#4K7M-92U0")]
    public void Broken_code_is_explained(string text) => Assert.Contains("мастера", Assert.Throws<ArgumentException>(() => ConnectCode.Parse(text)).Message);

    /* Отпечаток - первые 80 бит SHA-256 открытого ключа, тем же алфавитом */
    [Fact]
    public void Pin_is_the_beginning_of_the_key_hash()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        X509Certificate2 Issue(string name) => new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        using var one = Issue("a");
        using var two = Issue("b");
        var pin = ConnectCode.PinOf(one);
        Assert.Equal(pin, ConnectCode.PinOf(two));   // сертификат другой, ключ тот же
        var bits = string.Concat(SHA256.HashData(key.ExportSubjectPublicKeyInfo()).Take(10).Select(b => Convert.ToString(b, 2).PadLeft(8, '0')));
        Assert.Equal(bits, string.Concat(pin.Select(c => Convert.ToString("0123456789ABCDEFGHJKMNPQRSTVWXYZ".IndexOf(c), 2).PadLeft(5, '0'))));
    }
}

/* Код из мастера: одноразовый, на 15 минут, первое устройство придумывает пароль */
public sealed class PairingApiTests
{
    sealed class MovableClock : TimeProvider
    {
        TimeSpan shift;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + shift;
        public void Advance(TimeSpan by) => shift += by;
    }

    const string Perm = "постоянный-пароль-2";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<string> NewCode(ApiFactory api)
    {
        using var scope = api.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PairingCodes>().NewAsync(Ct);
    }

    static Task<HttpResponseMessage> Pair(ApiFactory api, string? code, string? password = null, string name = "телефон") =>
        api.Anonymous().PostAsJsonAsync("/rynda/api/auth/pair", new PairRequest(code, password, name, "test"), Ct);

    static async Task<string?> Code(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<ProblemResponse>(ApiClient.Json, Ct))!.Code;

    [Fact]
    public async Task First_device_sets_the_password_and_the_next_one_needs_only_a_code()
    {
        await using var api = await ApiFactory.StartAsync([], empty: true);
        Assert.Equal("wrong_code", await Code(await Pair(api, "00000000", Perm)));   // кода ещё не выдавали

        var code = await NewCode(api);
        var check = await api.Anonymous().PostAsJsonAsync("/rynda/api/auth/pair/check", new PairCheckRequest(code.ToLowerInvariant()), Ct);
        Assert.Equal(new PairInfo(AppInfo.Version, true), await check.Content.ReadFromJsonAsync<PairInfo>(Ct));
        Assert.Equal("weak_password", await Code(await Pair(api, code, "короткий")));   // код при этом не сгорел
        var first = await Pair(api, code, Perm);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.False((await first.Content.ReadFromJsonAsync<LoginResponse>(Ct))!.MustChangePassword);
        Assert.Equal("wrong_code", await Code(await Pair(api, code, Perm)));   // одноразовый
        var (http, _) = await api.LoginAsync(Perm);

        var next = await NewCode(api);
        check = await api.Anonymous().PostAsJsonAsync("/rynda/api/auth/pair/check", new PairCheckRequest(next), Ct);
        Assert.False((await check.Content.ReadFromJsonAsync<PairInfo>(Ct))!.NeedsPassword);
        Assert.Equal(HttpStatusCode.OK, (await Pair(api, next, name: "ноутбук")).StatusCode);
        Assert.Equal(["ноутбук", "телефон", "тест"], (await http.GetFromJsonAsync<List<DeviceInfo>>("/rynda/api/auth/devices", ApiClient.Json, Ct))!.Select(d => d.Name).Order());
    }

    [Fact]
    public async Task Code_expires_is_replaced_and_is_not_guessed()
    {
        var clock = new MovableClock();
        await using var api = await ApiFactory.StartAsync(new() { ["Auth:Throttle:MaxFailures"] = "3", ["Auth:Throttle:FailureDelayMs"] = "0" },
            s => s.AddSingleton<TimeProvider>(clock), empty: true);
        var old = await NewCode(api);
        var code = await NewCode(api);
        Assert.Equal("wrong_code", await Code(await Pair(api, old, Perm)));
        clock.Advance(PairingCodes.Lifetime);
        Assert.Equal("wrong_code", await Code(await Pair(api, code, Perm)));

        code = await NewCode(api);
        for (var i = 0; i < 3; i++) Assert.Equal("wrong_code", await Code(await Pair(api, "00000000", Perm)));
        Assert.Equal("too_many_attempts", await Code(await Pair(api, code, Perm)));   // и верный не проходит
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await Pair(api, await NewCode(api), Perm)).StatusCode);   // новый код - новый счёт
    }

    /* Один код с двух устройств сразу: войдёт одно */
    [Fact]
    public async Task Code_works_once_even_in_a_race()
    {
        await using var api = await ApiFactory.StartAsync([], empty: true);
        var code = await NewCode(api);
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Pair(api, code, Perm, $"№ {i}")));
        Assert.Single(answers, r => r.StatusCode == HttpStatusCode.OK);
    }
}

/* Сервер без домена: сертификат свой, верим только по отпечатку из кода */
public sealed class PinnedServerTests : IAsyncLifetime
{
    const string Code = "4K7M92X0";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    readonly string directory = Directory.CreateTempSubdirectory("rynda-pin-").FullName;
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    WebApplication app = null!;
    string address = null!, pin = null!;
    bool needsPassword = true;
    PairRequest? paired;

    public async ValueTask InitializeAsync()
    {
        using var issued = new CertificateRequest("CN=rynda", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certificate = X509CertificateLoader.LoadPkcs12(issued.Export(X509ContentType.Pkcs12), null);
        pin = ConnectCode.PinOf(certificate);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        app = builder.Build();
        app.MapGet("/rynda/api/health", () => Results.Ok(new { status = "ok" }));
        app.MapPost("/rynda/api/auth/pair/check", (PairCheckRequest r) => r.Code == Code ? Results.Ok(new PairInfo("2.0.0", needsPassword)) : Results.Json(new { code = "wrong_code", detail = "Код не подошёл" }, statusCode: 401));
        app.MapPost("/rynda/api/auth/pair", (PairRequest r) => { paired = r; return new LoginResponse("токен-1", Guid.NewGuid(), false); });
        await app.StartAsync(Ct);
        address = new Uri(app.Urls.Single()).Authority;
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        key.Dispose();
        Directory.Delete(directory, true);
    }

    string Text(string? own = null) => new ConnectCode(address, Code, own ?? pin).Text;

    [Fact]
    public async Task Only_the_right_key_is_trusted()
    {
        Assert.Contains("rynda-setup code", (await Assert.ThrowsAsync<ApiUnavailableException>(() => ServerAddress.FindAsync("https://" + address, ct: Ct))).Message);
        Assert.Contains("отпечаток не совпал", (await Assert.ThrowsAsync<ApiUnavailableException>(() => ServerAddress.FindAsync("https://" + Text(new string('0', 16)), ct: Ct))).Message);
        var found = await ServerAddress.FindAsync(Text(), ct: Ct);
        Assert.Equal((pin, Code, new PairInfo("2.0.0", true)), (found.Pin, found.Code, found.Pairing));
        using var http = ApiClient.CreateHttp(found.Options);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("health", Ct)).StatusCode);
        Assert.Contains("не подошёл", (await Assert.ThrowsAsync<ApiException>(() => ServerAddress.FindAsync($"https://{address}#0000-0000-" + pin, ct: Ct))).Message);
    }

    [Fact]
    public async Task Window_connects_by_a_code()
    {
        var store = new SettingsStore(directory);
        var account = new ApiAccount(new ApiClient(new HttpClient(), new MemoryTokenStore()), new MemoryTokenStore(), store);
        using var session = new AppSession(FixtureRyndaData.Demo(), account, store, post: a => a());
        var changed = 0;
        session.ServerChanged += (_, _) => changed++;
        var login = new LoginViewModel(account, session, new ClientOptions()) { Address = "https://" + Text() };
        await login.SubmitCommand.ExecuteAsync(null);
        Assert.True(login.IsNew, login.Error);
        Assert.Equal(("Сервер найден", address, "Ещё раз"), (login.Title, login.Server, login.SecondLabel));
        (login.Password, login.NewPassword) = ("длинный-пароль-1", "длинный-пароль-2");
        await login.SubmitCommand.ExecuteAsync(null);
        Assert.Equal(("Пароли не совпадают.", 0), (login.Error, changed));
        login.NewPassword = login.Password;
        await login.SubmitCommand.ExecuteAsync(null);
        Assert.Equal((1, "длинный-пароль-1", "desktop"), (changed, paired!.Password, paired.Platform));
        var saved = store.Load().Settings.ToClientOptions();
        Assert.Equal(pin, saved.Pin);
        Assert.Equal("токен-1", new DesktopTokenStore(directory, saved.ApiBase).Get());
    }

    [Fact]
    public async Task Command_line_connects_by_a_code()
    {
        needsPassword = false;
        var (o, e) = (new StringWriter(), new StringWriter());
        var env = new CliEnvironment { DataDirectory = directory, ReadSecret = _ => throw new InvalidOperationException("пароль не нужен") };
        Assert.Equal(CliApp.Ok, await CliApp.RunAsync(["login", "https://" + Text(), "--name", "терминал"], o, e, env));
        Assert.Equal(("терминал", null, "cli"), (paired!.DeviceName, paired.Password, paired.Platform));
        Assert.Contains(address, o.ToString());
        Assert.Equal(pin, new SettingsStore(directory).Load().Settings.ApiPin);
    }
}
