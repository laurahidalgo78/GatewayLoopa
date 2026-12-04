using System.Globalization;

namespace ApiGatewayPay.Infrastructure.Redis;

public sealed class RedisOptions
{
    public const string Section = "Redis";

    /// <summary>Redis (obligatorio en producción) | InMemory (solo desarrollo y pruebas: el estado se pierde al reiniciar).</summary>
    public string Provider { get; set; } = "Redis";

    /// <summary>Solo desarrollo. En producción use ConnectionStringSecretName: la cadena lleva la contraseña.</summary>
    public string ConnectionString { get; set; } = "localhost:6379";

    public string ConnectionStringSecretName { get; set; } = "";

    /// <summary>Días que se conservan las Idempotency-Key de las ventas, los webhooks recibidos y los trabajos terminados.</summary>
    public int RetentionDays { get; set; } = 7;
}

/// <summary>
/// Las pocas operaciones de Redis que usa el gateway para su estado técnico (documento técnico §3.1: refresh tokens,
/// idempotencia y colas de webhooks en Redis). Implementaciones: <see cref="RedisServerStore"/> (Redis real) e
/// <see cref="InMemoryRedisStore"/> (desarrollo y pruebas), con la misma semántica.
/// </summary>
public interface IRedisStore
{
    /// <returns>null si la clave no existe o expiró.</returns>
    Task<IReadOnlyDictionary<string, string>?> GetHashAsync(string key);

    Task<string?> GetStringAsync(string key);

    Task<bool> ExistsAsync(string key);

    /// <summary>Miembros del sorted set con puntaje menor o igual a <paramref name="maxScore"/>, de menor a mayor.</summary>
    Task<IReadOnlyList<string>> RangeByScoreAsync(string key, double maxScore, int take);

    /// <summary>Aplica todas las escrituras de forma atómica, solo si se cumplen todas las condiciones (WATCH + MULTI/EXEC).</summary>
    /// <returns>false si alguna condición no se cumplió: no se escribió nada.</returns>
    Task<bool> CommitAsync(RedisTransaction transaction);

    /// <summary>Pub/Sub: llega a los suscriptores de todas las instancias conectadas en ese momento (sin persistencia).</summary>
    Task PublishAsync(string channel, string message);

    /// <summary>Suscripción por toda la vida de la aplicación; se restablece sola si se cae la conexión.</summary>
    Task SubscribeAsync(string channel, Action<string> handler);

    Task PingAsync();
}

/// <summary>Escrituras atómicas con condiciones (concurrencia optimista), como las transacciones de StackExchange.Redis.</summary>
public sealed class RedisTransaction
{
    internal List<RedisCondition> Conditions { get; } = [];
    internal List<RedisWrite> Writes { get; } = [];

    public bool IsEmpty => Writes.Count == 0;

    public RedisTransaction WhenExists(string key) => When(new RedisCondition.KeyExists(key, true));

    public RedisTransaction WhenMissing(string key) => When(new RedisCondition.KeyExists(key, false));

    /// <summary>El campo existe y vale <paramref name="value"/>.</summary>
    public RedisTransaction WhenHashEquals(string key, string field, string value) => When(new RedisCondition.HashEquals(key, field, value, true));

    /// <summary>El campo no existe o vale otra cosa.</summary>
    public RedisTransaction WhenHashNotEquals(string key, string field, string value) => When(new RedisCondition.HashEquals(key, field, value, false));

    public RedisTransaction WhenHashFieldMissing(string key, string field) => When(new RedisCondition.HashFieldMissing(key, field));

    public RedisTransaction WhenStringEquals(string key, string value) => When(new RedisCondition.StringEquals(key, value));

    /// <summary>Reemplaza el valor y su vencimiento (sin <paramref name="ttl"/>, no vence).</summary>
    public RedisTransaction SetString(string key, string value, TimeSpan? ttl = null) =>
        Write(new RedisWrite.SetString(key, value, ttl is { } t ? AtLeastOneSecond(t) : null));

    /// <summary>Escribe esos campos y conserva los demás y el vencimiento de la clave.</summary>
    public RedisTransaction SetHash(string key, params (string Field, string Value)[] fields) => Write(new RedisWrite.SetHash(key, fields));

    /// <summary>Vencimiento relativo, calculado con el reloj del gateway (no depende del reloj del servidor Redis).</summary>
    public RedisTransaction Expire(string key, TimeSpan ttl) => Write(new RedisWrite.Expire(key, AtLeastOneSecond(ttl)));

    public RedisTransaction Delete(string key) => Write(new RedisWrite.Delete(key));

    public RedisTransaction AddToSortedSet(string key, string member, double score) => Write(new RedisWrite.SortedSetAdd(key, member, score));

    public RedisTransaction RemoveFromSortedSet(string key, string member) => Write(new RedisWrite.SortedSetRemove(key, member));

    private RedisTransaction When(RedisCondition condition)
    {
        Conditions.Add(condition);
        return this;
    }

    private RedisTransaction Write(RedisWrite write)
    {
        Writes.Add(write);
        return this;
    }

    /// <summary>En Redis, un vencimiento cero o negativo borra la clave en el acto.</summary>
    private static TimeSpan AtLeastOneSecond(TimeSpan ttl) => ttl < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : ttl;
}

internal abstract record RedisCondition(string Key)
{
    internal sealed record KeyExists(string Key, bool Exists) : RedisCondition(Key);

    internal sealed record HashEquals(string Key, string Field, string Value, bool Equal) : RedisCondition(Key);

    internal sealed record HashFieldMissing(string Key, string Field) : RedisCondition(Key);

    internal sealed record StringEquals(string Key, string Value) : RedisCondition(Key);
}

internal abstract record RedisWrite(string Key)
{
    internal sealed record SetString(string Key, string Value, TimeSpan? Ttl) : RedisWrite(Key);

    internal sealed record SetHash(string Key, (string Field, string Value)[] Fields) : RedisWrite(Key);

    internal sealed record Expire(string Key, TimeSpan Ttl) : RedisWrite(Key);

    internal sealed record Delete(string Key) : RedisWrite(Key);

    internal sealed record SortedSetAdd(string Key, string Member, double Score) : RedisWrite(Key);

    internal sealed record SortedSetRemove(string Key, string Member) : RedisWrite(Key);
}

/// <summary>Nombres de las claves. Los ids de comercio no llevan ':' (se validan al iniciar sesión), así que no se confunden.</summary>
internal static class RedisKeys
{
    private const string Prefix = "agp:";
    public const string ReadyJobs = Prefix + "jobs:ready";
    public const string DeadJobs = Prefix + "jobs:dead";
    public const string EventsChannel = Prefix + "events";

    public static string Session(Guid id) => $"{Prefix}session:{id:N}";
    public static string RefreshToken(string hash) => $"{Prefix}refresh:{hash}";
    public static string RefreshFamily(Guid familyId) => $"{Prefix}refresh-family:{familyId:N}";
    public static string SaleRequest(string commerceId, string idempotencyKey) => $"{Prefix}sale-request:{commerceId}:{idempotencyKey}";
    public static string Invoice(string commerceId, string saleId) => $"{Prefix}invoice:{commerceId}:{saleId}";
    public static string InvoiceSequence(string commerceId, string prefix) => $"{Prefix}invoice-seq:{commerceId}:{prefix}";
    public static string WebhookNonce(string provider, string nonce) => $"{Prefix}webhook-nonce:{provider}:{nonce}";
    public static string WebhookEvent(string provider, string eventId) => $"{Prefix}webhook-event:{provider}:{eventId}";
    public static string WebhookInbox(Guid id) => $"{Prefix}webhook:{id:N}";
    public static string Job(Guid id) => $"{Prefix}job:{id:N}";
}

/// <summary>Formato de los valores: fechas UTC ISO 8601 (legibles con redis-cli) y números invariantes.</summary>
internal static class RedisFormat
{
    public static string Date(DateTime value) =>
        (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToString("O", CultureInfo.InvariantCulture);

    public static DateTime ParseDate(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static long ParseNumber(string value) => long.Parse(value, CultureInfo.InvariantCulture);

    /// <summary>Milisegundos Unix: puntaje de los sorted sets de la cola.</summary>
    public static long Millis(DateTime value) => (long)(value - DateTime.UnixEpoch).TotalMilliseconds;

    /// <summary>Los campos opcionales se guardan vacíos.</summary>
    public static string? Optional(IReadOnlyDictionary<string, string> hash, string field) =>
        hash.TryGetValue(field, out var value) && value.Length > 0 ? value : null;
}
