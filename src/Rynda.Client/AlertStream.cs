using System.Net;
using Microsoft.AspNetCore.SignalR.Client;
using Rynda.Core;

namespace Rynda.Client;

public enum AlertStreamState { Connected, Reconnecting, SignInRequired }

public sealed class AlertStream(ClientOptions options, ITokenStore tokens)
{
    public async Task ListenAsync(Func<NotificationEvent, Task> receive, Action<AlertStreamState> status,
        CancellationToken cancellationToken)
    {
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(options.ApiBase, "hub"), connection =>
            {
                connection.AccessTokenProvider = () => Task.FromResult(tokens.Get());
                connection.HttpMessageHandlerFactory = _ => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5)
                };
            })
            .WithAutomaticReconnect()
            .Build();
        var recent = new Queue<long>();
        var seen = new HashSet<long>();
        using var subscription = hub.On<NotificationEvent>("alert", async message =>
        {
            if (message.Id <= 0 || !seen.Add(message.Id)) return;
            recent.Enqueue(message.Id);
            if (recent.Count > 256) seen.Remove(recent.Dequeue());
            await receive(message);
        });
        hub.Reconnecting += _ =>
        {
            status(AlertStreamState.Reconnecting);
            return Task.CompletedTask;
        };
        hub.Reconnected += _ =>
        {
            status(AlertStreamState.Connected);
            return Task.CompletedTask;
        };
        while (!cancellationToken.IsCancellationRequested && tokens.Get() is not null)
        {
            var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task OnClosed(Exception? error)
            {
                closed.TrySetResult(error);
                return Task.CompletedTask;
            }

            hub.Closed += OnClosed;
            try
            {
                await hub.StartAsync(cancellationToken);
                status(AlertStreamState.Connected);
                var error = await closed.Task.WaitAsync(cancellationToken);
                if (IsSignInRequired(error)) break;
            }
            catch (HttpRequestException e) when (IsSignInRequired(e)) { break; }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or
                InvalidOperationException or TimeoutException or OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested) return;
            }
            finally { hub.Closed -= OnClosed; }
            status(AlertStreamState.Reconnecting);
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
        }
        if (!cancellationToken.IsCancellationRequested) status(AlertStreamState.SignInRequired);
    }

    static bool IsSignInRequired(Exception? error) =>
        error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };
}
