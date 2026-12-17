namespace Rynda.Relay;

public sealed class RelayLimits
{
    /* Авария на большой установке - это десятки алертов сразу, но не сотни в час */
    public int PerInstallationHour { get; set; } = 200;
    public int PerInstallationDay { get; set; } = 1000;
    public int PerPhoneHour { get; set; } = 200;
    /* Новых ключей с одного адреса и всего: ключ бесплатный, и без предела его брали бы вместо исчерпанного */
    public int NewPerAddressDay { get; set; } = 10;
    public int NewPerDay { get; set; } = 1000;
}

/* Сколько раз можно за срок, отдельно по каждому имени. Счёт в памяти: перезапуск его обнуляет, для этой защиты хватает */
public sealed class Window(int limit, TimeSpan period, TimeProvider time)
{
    const int MaxNames = 50_000;
    readonly Dictionary<string, (DateTimeOffset Start, int Count)> counts = [];
    readonly Lock gate = new();
    DateTimeOffset cleanedAt;

    /* null - можно; иначе - сколько ждать */
    public TimeSpan? Take(string name)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            /* Отжившее убирается раз в минуту: имена приходят снаружи, и копить их нельзя */
            if (now - cleanedAt >= TimeSpan.FromMinutes(1) || counts.Count >= MaxNames)
            {
                cleanedAt = now;
                foreach (var old in counts.Where(c => now - c.Value.Start >= period).Select(c => c.Key).ToList()) counts.Remove(old);
            }
            var (start, count) = counts.TryGetValue(name, out var known) && now - known.Start < period ? known : (now, 0);
            if (count >= limit || counts.Count >= MaxNames && !counts.ContainsKey(name)) return start + period - now;
            counts[name] = (start, count + 1);
            return null;
        }
    }

    public int Kept { get { lock (gate) return counts.Count; } }

    public int Active
    {
        get
        {
            lock (gate)
            {
                var now = time.GetUtcNow();
                return counts.Count(c => now - c.Value.Start < period);
            }
        }
    }
}
