using Microsoft.Extensions.Options;

namespace Rynda.Api.Auth;

public sealed class LoginThrottleOptions
{
    /* Не больше стольких неверных паролей за окно — дальше вход (или смена пароля этим устройством) отвечает 429 */
    public int MaxFailures { get; set; } = 10;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(15);
    /* Пауза после неверного пароля — перебор подряд становится медленным */
    public int FailureDelayMs { get; set; } = 1000;
}

/* Защита от перебора пароля. Два вида счётчиков:
   - "login" — общий на весь вход, а не на адрес: пользователь один, а адрес клиента за обратными прокси всё
     равно 127.0.0.1. Цена — посторонний может временно закрыть вход новым устройствам (уже вошедшие работают по своим
     токенам). Успешный вход счётчик не сбрасывает: иначе «9 неверных — вход владельца — ещё 9» обходил бы предел;
   - "password:<устройство>" — смена пароля, у каждого устройства свой: перебор чужого входа не мешает владельцу сменить
     пароль, а украденный токен не даёт перебирать текущий пароль.
   Неудачи, случившиеся раньше последней смены или сброса пароля (notBefore), не считаются: после
   rynda-api-admin set-temporary-password владелец входит сразу, а не ждёт конца окна.
   Попытка занимает место в счётчике ещё до проверки пароля (TryBegin): пачка параллельных запросов не проскочит.
   Счётчики — в памяти: перезапуск службы их обнуляет; это допустимо, раз хеши считаются по одному и уронить службу
   пачкой входов нельзя. Дополнительно — ограничение частоты в Caddy (#14) */
public sealed class LoginThrottle(IOptions<LoginThrottleOptions> options, TimeProvider time)
{
    sealed class Counter { public readonly Queue<DateTimeOffset> Failures = new(); public int InFlight; }

    readonly Dictionary<string, Counter> counters = [];
    readonly Lock gate = new();

    public LoginThrottleOptions Options => options.Value;

    public const string Login = "login", Pairing = "pairing";
    public static string PasswordChange(Guid device) => $"password:{device}";

    /* Занять попытку; null — попыток не осталось, retryAfter — сколько ждать */
    public Attempt? TryBegin(string key, DateTimeOffset notBefore, out TimeSpan retryAfter)
    {
        lock (gate)
        {
            if (!counters.TryGetValue(key, out var c)) counters[key] = c = new Counter();
            Trim(c, notBefore);
            retryAfter = TimeSpan.Zero;
            if (c.Failures.Count + c.InFlight < options.Value.MaxFailures) { c.InFlight++; return new Attempt(this, c); }
            var wait = c.Failures.Count > 0 ? c.Failures.Peek() + options.Value.Window - time.GetUtcNow() : TimeSpan.FromSeconds(5);
            retryAfter = wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1);
            return null;
        }
    }

    void End(Counter c, bool failed)
    {
        lock (gate)
        {
            c.InFlight--;
            if (failed) c.Failures.Enqueue(time.GetUtcNow());
        }
    }

    void Trim(Counter c, DateTimeOffset notBefore)
    {
        var since = time.GetUtcNow() - options.Value.Window;
        if (notBefore > since) since = notBefore;
        while (c.Failures.Count > 0 && c.Failures.Peek() <= since) c.Failures.Dequeue();
    }

    /* Попытка: Failed() — неверный пароль (идёт в счётчик), иначе при выходе из using — освобождается без следа */
    public sealed class Attempt(LoginThrottle owner, object counter) : IDisposable
    {
        bool done;
        public void Failed() { if (!done) { done = true; owner.End((Counter)counter, failed: true); } }
        public void Dispose() { if (!done) { done = true; owner.End((Counter)counter, failed: false); } }
    }
}
