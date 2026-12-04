using System.Globalization;

namespace ApiGatewayPay.Infrastructure.Redis;

/// <summary>
/// Redis simulado en memoria, con la misma semántica que <see cref="RedisServerStore"/> (vencimientos, condiciones y
/// atomicidad). Solo desarrollo y pruebas: el estado se pierde al reiniciar y no se comparte entre instancias, por eso
/// EnvironmentGuard lo prohíbe en producción.
/// </summary>
public sealed class InMemoryRedisStore(TimeProvider time) : IRedisStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly List<(string Channel, Action<string> Handler)> _subscribers = [];

    public Task<IReadOnlyDictionary<string, string>?> GetHashAsync(string key)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(Get<Dictionary<string, string>>(key) is { } hash
                ? new Dictionary<string, string>(hash, StringComparer.Ordinal)
                : null);
    }

    public Task<string?> GetStringAsync(string key)
    {
        lock (_gate) return Task.FromResult(Get<string>(key));
    }

    public Task<bool> ExistsAsync(string key)
    {
        lock (_gate) return Task.FromResult(Get<object>(key) is not null);
    }

    public Task<IReadOnlyList<string>> RangeByScoreAsync(string key, double maxScore, int take)
    {
        lock (_gate)
        {
            IReadOnlyList<string> members = Get<Dictionary<string, double>>(key) is { } set
                ? set.Where(m => m.Value <= maxScore).OrderBy(m => m.Value).ThenBy(m => m.Key, StringComparer.Ordinal).Take(take).Select(m => m.Key).ToList()
                : [];
            return Task.FromResult(members);
        }
    }

    public Task<bool> CommitAsync(RedisTransaction transaction)
    {
        lock (_gate)
        {
            if (!transaction.Conditions.All(Holds)) return Task.FromResult(false);
            foreach (var write in transaction.Writes) Apply(write);
            return Task.FromResult(true);
        }
    }

    public Task PublishAsync(string channel, string message)
    {
        List<Action<string>> handlers;
        lock (_gate) handlers = _subscribers.Where(s => s.Channel == channel).Select(s => s.Handler).ToList();
        foreach (var handler in handlers) handler(message);
        return Task.CompletedTask;
    }

    public Task SubscribeAsync(string channel, Action<string> handler)
    {
        lock (_gate) _subscribers.Add((channel, handler));
        return Task.CompletedTask;
    }

    public Task PingAsync() => Task.CompletedTask;

    private bool Holds(RedisCondition condition) => condition switch
    {
        RedisCondition.KeyExists c => (Get<object>(c.Key) is not null) == c.Exists,
        RedisCondition.HashEquals c => HashFieldEquals(c.Key, c.Field, c.Value) == c.Equal,
        RedisCondition.HashFieldMissing c => Get<Dictionary<string, string>>(c.Key)?.ContainsKey(c.Field) != true,
        RedisCondition.StringEquals c => Get<string>(c.Key) == c.Value,
        _ => throw new ArgumentOutOfRangeException(nameof(condition), condition.GetType().Name),
    };

    private bool HashFieldEquals(string key, string field, string value) =>
        Get<Dictionary<string, string>>(key) is { } hash && hash.TryGetValue(field, out var current) && current == value;

    private void Apply(RedisWrite write)
    {
        switch (write)
        {
            case RedisWrite.SetString w:
                _entries[w.Key] = new Entry(w.Value) { ExpiresAt = w.Ttl is { } ttl ? time.GetUtcNow() + ttl : null };
                break;
            case RedisWrite.SetHash w:
                var hash = GetOrAdd(w.Key, () => new Dictionary<string, string>(StringComparer.Ordinal));
                foreach (var (field, value) in w.Fields) hash[field] = value;
                break;
            case RedisWrite.Expire w:
                if (Get<object>(w.Key) is not null) _entries[w.Key].ExpiresAt = time.GetUtcNow() + w.Ttl;
                break;
            case RedisWrite.Delete w:
                _entries.Remove(w.Key);
                break;
            case RedisWrite.SortedSetAdd w:
                GetOrAdd(w.Key, () => new Dictionary<string, double>(StringComparer.Ordinal))[w.Member] = w.Score;
                break;
            case RedisWrite.SortedSetRemove w:
                // Como en Redis, una colección vacía deja de existir.
                if (Get<Dictionary<string, double>>(w.Key) is { } set && set.Remove(w.Member) && set.Count == 0) _entries.Remove(w.Key);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write.GetType().Name);
        }
    }

    private T? Get<T>(string key) where T : class
    {
        if (!_entries.TryGetValue(key, out var entry)) return null;
        if (entry.ExpiresAt <= time.GetUtcNow())
        {
            _entries.Remove(key);
            return null;
        }
        return entry.Value as T ?? throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"WRONGTYPE: {key} no es {typeof(T).Name}."));
    }

    private T GetOrAdd<T>(string key, Func<T> create) where T : class
    {
        if (Get<T>(key) is { } existing) return existing;
        var value = create();
        _entries[key] = new Entry(value);
        return value;
    }

    private sealed class Entry(object value)
    {
        public object Value { get; } = value;
        public DateTimeOffset? ExpiresAt { get; set; }
    }
}
