using System.Net;
using System.Net.Http.Json;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class IncidentsViewModelTests : IDisposable
{
    static readonly Uri Api = new("https://monitor.test/rynda/api/");
    static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
    static readonly IncidentCoverage Coverage = new(Now.AddDays(-30), Now, []);
    readonly string directory = Path.Combine(Path.GetTempPath(), $"rynda-incidents-ui-{Guid.NewGuid():N}");

    [Fact]
    public async Task Most_recent_notification_waits_for_login_and_opens_that_events_incident()
    {
        var paths = new List<string>();
        using var http = MakeHttp(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Response(Detail(7, 42)));
        });
        var vm = Model(http);

        await vm.OpenFromNotificationAsync(40);
        await vm.OpenFromNotificationAsync(42);
        Assert.Empty(paths);
        await vm.ConnectSessionAsync(Tokens());

        Assert.Equal(["/rynda/api/incidents/by-event/42"], paths);
        Assert.Equal(7L, vm.Detail?.Incident.Id);
    }

    [Fact]
    public async Task Late_response_does_not_replace_a_more_recent_card()
    {
        var slow = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = MakeHttp(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/incidents", StringComparison.Ordinal)) return Task.FromResult(Response(
                new IncidentsResponse(Now, Now.AddDays(-7), Now, [], Coverage)));
            if (path.EndsWith("/51", StringComparison.Ordinal))
            {
                waiting.TrySetResult();
                return slow.Task;
            }
            return Task.FromResult(Response(Detail(8, 52)));
        });
        var vm = Model(http);
        await vm.ConnectSessionAsync(Tokens());

        var first = vm.OpenFromNotificationAsync(51);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await vm.OpenFromNotificationAsync(52);
        slow.SetResult(Response(Detail(7, 51)));
        await first;

        Assert.Equal(8L, vm.Detail?.Incident.Id);
    }

    [Fact]
    public async Task Losing_session_clears_the_private_card()
    {
        using var http = MakeHttp(request => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/52", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = JsonContent.Create(new { code = "token_invalid", detail = "Вход отозван." })
            }
            : Response(Detail(7, 51))));
        var vm = Model(http);
        await vm.OpenFromNotificationAsync(51);
        await vm.ConnectSessionAsync(Tokens());
        Assert.Equal(7L, vm.Detail?.Incident.Id);

        await vm.OpenFromNotificationAsync(52);
        Assert.Null(vm.Detail);
        Assert.False(vm.IsAuthorized);
    }

    [Fact]
    public async Task External_logout_prevents_any_further_read_and_hides_the_open_card()
    {
        var requests = 0;
        using var http = MakeHttp(_ =>
        {
            ++requests;
            return Task.FromResult(Response(Detail(7, 51)));
        });
        var tokens = Tokens();
        var vm = Model(http);
        await vm.OpenFromNotificationAsync(51);
        await vm.ConnectSessionAsync(tokens);
        Assert.Equal(7L, vm.Detail?.Incident.Id);

        tokens.Clear();
        await vm.RefreshAsync();

        Assert.Equal(1, requests);
        Assert.Null(vm.Detail);
        Assert.False(vm.IsAuthorized);
    }

    [Fact]
    public async Task Timeline_uses_the_backend_repeat_marker_and_orders_observation_gaps()
    {
        var detail = Detail(7, 51) with
        {
            Timeline =
            [
                new(51, "firing", "Started", null, null, Now.AddHours(-1), Now),
                new(52, "firing", "Related", null, null, Now.AddMinutes(-45), Now),
                new(53, "firing", "Repeated", null, null, Now.AddMinutes(-15), Now, IsRepeat: true)
            ],
            Coverage = Coverage with { Gaps = [new(Now.AddMinutes(-30), Now.AddMinutes(-22), "unavailable")] }
        };
        using var http = MakeHttp(_ => Task.FromResult(Response(detail)));
        var vm = Model(http);
        await vm.OpenFromNotificationAsync(51);
        await vm.ConnectSessionAsync(Tokens());

        Assert.Collection(vm.TimelineLines,
            first => Assert.Contains("Алерт сработал", first.Title),
            related => Assert.Contains("Алерт сработал", related.Title),
            gap => Assert.StartsWith("Нет данных", gap.Title),
            repeated => Assert.Contains("Сбой повторился", repeated.Title));
    }

    [Fact]
    public async Task New_login_and_sign_out_remove_saved_incidents_of_this_api_only()
    {
        Directory.CreateDirectory(directory);
        var suffix = ApiFiles.Suffix(Api);
        var stale = Path.Combine(directory, $"incidents-{new string('a', 24)}-{suffix}.db");
        var otherApi = Path.Combine(directory, $"incidents-{new string('b', 24)}-{ApiFiles.Suffix(new Uri("https://other.test/rynda/api/"))}.db");
        File.WriteAllText(stale, "");
        File.WriteAllText(otherApi, "");
        using var http = MakeHttp(_ => Task.FromResult(Response(new IncidentsResponse(Now, Now.AddDays(-7), Now, [], Coverage))));
        var vm = Model(http);

        await vm.ConnectSessionAsync(Tokens());
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(otherApi));

        File.WriteAllText(stale, "");
        await vm.ConnectSessionAsync(new MemoryTokenStore());
        Assert.False(File.Exists(stale));
        Assert.Empty(Directory.EnumerateFiles(directory, $"incidents-*-{suffix}.db"));
        Assert.True(File.Exists(otherApi));
    }

    IncidentsViewModel Model(HttpClient http) => new(new ClientOptions { ApiBase = Api }, new SettingsStore(directory), http);

    static ITokenStore Tokens()
    {
        var tokens = new MemoryTokenStore();
        tokens.Set("fixture-token");
        return tokens;
    }

    static IncidentDetailResponse Detail(long id, long eventId) =>
        new(Now, new(id, "Проверка", "node", "api", Now.AddHours(-1), null, "open", 3600, 0),
            [new(eventId, "firing", "Check", "warning", null, Now.AddHours(-1), Now.AddHours(-1))], Coverage);

    static HttpClient MakeHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> request) =>
        new(new Handler(request)) { BaseAddress = Api };

    static HttpResponseMessage Response<T>(T value) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
