using ApiGatewayPay.Core.Ports.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace ApiGatewayPay.Infrastructure.Redis;

/// <summary>Redis real (StackExchange.Redis). Las transacciones usan WATCH + MULTI/EXEC: requiere Redis sin modo clúster.</summary>
public sealed class RedisServerStore(IConnectionMultiplexer redis) : IRedisStore
{
    private IDatabase Db => redis.GetDatabase();

    public async Task<IReadOnlyDictionary<string, string>?> GetHashAsync(string key)
    {
        var entries = await Db.HashGetAllAsync(key);
        return entries.Length == 0 ? null : entries.ToDictionary(e => e.Name.ToString(), e => e.Value.ToString(), StringComparer.Ordinal);
    }

    public async Task<string?> GetStringAsync(string key) => await Db.StringGetAsync(key) is { IsNull: false } value ? value.ToString() : null;

    public Task<bool> ExistsAsync(string key) => Db.KeyExistsAsync(key);

    public async Task<IReadOnlyList<string>> RangeByScoreAsync(string key, double maxScore, int take) =>
        (await Db.SortedSetRangeByScoreAsync(key, double.NegativeInfinity, maxScore, take: take)).Select(v => v.ToString()).ToList();

    public async Task<bool> CommitAsync(RedisTransaction transaction)
    {
        var tran = Db.CreateTransaction();
        foreach (var condition in transaction.Conditions) tran.AddCondition(ToCondition(condition));
        var writes = transaction.Writes.Select(w => Apply(tran, w)).ToList();
        if (!await tran.ExecuteAsync()) return false; // las escrituras quedan canceladas: no se esperan
        await Task.WhenAll(writes);
        return true;
    }

    public Task PublishAsync(string channel, string message) => redis.GetSubscriber().PublishAsync(RedisChannel.Literal(channel), message);

    public Task SubscribeAsync(string channel, Action<string> handler) =>
        redis.GetSubscriber().SubscribeAsync(RedisChannel.Literal(channel), (_, message) => handler(message.ToString()));

    public Task PingAsync() => Db.PingAsync();

    private static Condition ToCondition(RedisCondition condition) => condition switch
    {
        RedisCondition.KeyExists c => c.Exists ? Condition.KeyExists(c.Key) : Condition.KeyNotExists(c.Key),
        RedisCondition.HashEquals c => c.Equal ? Condition.HashEqual(c.Key, c.Field, c.Value) : Condition.HashNotEqual(c.Key, c.Field, c.Value),
        RedisCondition.HashFieldMissing c => Condition.HashNotExists(c.Key, c.Field),
        RedisCondition.StringEquals c => Condition.StringEqual(c.Key, c.Value),
        _ => throw new ArgumentOutOfRangeException(nameof(condition), condition.GetType().Name),
    };

    private static Task Apply(ITransaction tran, RedisWrite write) => write switch
    {
        RedisWrite.SetString w => tran.StringSetAsync(w.Key, w.Value, w.Ttl is { } ttl ? new Expiration(ttl) : Expiration.Default),
        RedisWrite.SetHash w => tran.HashSetAsync(w.Key, w.Fields.Select(f => new HashEntry(f.Field, f.Value)).ToArray()),
        RedisWrite.Expire w => tran.KeyExpireAsync(w.Key, w.Ttl),
        RedisWrite.Delete w => tran.KeyDeleteAsync(w.Key),
        RedisWrite.SortedSetAdd w => tran.SortedSetAddAsync(w.Key, w.Member, w.Score),
        RedisWrite.SortedSetRemove w => tran.SortedSetRemoveAsync(w.Key, w.Member),
        _ => throw new ArgumentOutOfRangeException(nameof(write), write.GetType().Name),
    };

    /// <summary>
    /// Conexión única para toda la aplicación. Arranca aunque Redis no responda: /ready lo reporta y la conexión se reintenta sola.
    /// </summary>
    internal static IConnectionMultiplexer Connect(RedisOptions options, ISecretProvider secrets)
    {
        var connectionString = string.IsNullOrEmpty(options.ConnectionStringSecretName)
            ? options.ConnectionString
            : secrets.GetAsync(options.ConnectionStringSecretName, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var configuration = ConfigurationOptions.Parse(connectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ClientName ??= "apigatewaypay";
        return ConnectionMultiplexer.Connect(configuration);
    }
}

public sealed class RedisHealthCheck(IRedisStore redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await redis.PingAsync();
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("redis", ex);
        }
    }
}
