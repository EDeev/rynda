namespace Rynda.Client;

/* Одно живое подключение (история + поток уведомлений) на вход. Restart при каждом новом входе отменяет прежнее
   подключение и дожидается его конца, прежде чем начать новое: параллельных потоков не бывает, а после отказа
   в доступе (поток завершился) новый вход поднимает уведомления без перезапуска окна */
public sealed class SessionConnector(Func<CancellationToken, Task> run) : IDisposable
{
    readonly object gate = new();
    CancellationTokenSource? current;
    Task last = Task.CompletedTask;
    bool disposed;

    public void Restart()
    {
        lock (gate)
        {
            if (disposed) return;
            current?.Cancel();
            var previous = last;
            var cts = current = new CancellationTokenSource();
            last = Task.Run(async () =>
            {
                try { await previous; } catch { /* прежнее подключение закончено или упало — новому не мешает */ }
                if (cts.IsCancellationRequested) return;
                try { await run(cts.Token); }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            });
        }
    }

    /* Для проверок: когда закончится последнее запущенное подключение */
    public Task Completion { get { lock (gate) return last; } }

    public void Stop()
    {
        lock (gate) { current?.Cancel(); current = null; }
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; current?.Cancel(); current = null; }
    }
}
