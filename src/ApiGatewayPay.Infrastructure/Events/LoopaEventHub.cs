using System.Text.Json;
using System.Threading.Channels;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Infrastructure.Redis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.Events;

public sealed class LoopaEventOptions
{
    public const string Section = "Loopa:Events";

    /// <summary>Cada cuánto se envía un comentario para que proxies y balanceadores no corten una conexión sin eventos.</summary>
    public int KeepAliveSeconds { get; set; } = 20;

    /// <summary>Duración máxima de una conexión. Además se cierra al vencer el access token: la app reconecta con uno nuevo.</summary>
    public int MaxStreamSeconds { get; set; } = 3600;

    public int MaxConnections { get; set; } = 2000;

    public int MaxConnectionsPerSession { get; set; } = 3;

    /// <summary>Eventos en espera por conexión; si la app no los lee a tiempo, se descartan los más viejos.</summary>
    public int BufferSize { get; set; } = 64;
}

/// <summary>
/// Canal de notificaciones en tiempo real hacia las apps (documento técnico §3.1 y Fase 2). Los eventos se publican en Redis
/// Pub/Sub: llegan a la instancia que tiene abierta la conexión de cada app aunque el webhook se haya procesado en otra, y
/// cada instancia los entrega solo a las conexiones del comercio del evento.
/// </summary>
public sealed class LoopaEventHub(IRedisStore redis, IOptionsMonitor<LoopaEventOptions> options, ILogger<LoopaEventHub> logger) : ILoopaEventPublisher
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HashSet<LoopaEventSubscription>> _byCommerce = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, int> _bySession = [];
    private int _connections;
    private Task? _subscribed;

    public async Task PublishAsync(LoopaEvent loopaEvent, CancellationToken ct)
    {
        try
        {
            await redis.PublishAsync(RedisKeys.EventsChannel, JsonSerializer.Serialize(loopaEvent, Json));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo publicar el evento {EventType}", loopaEvent.Type);
        }
    }

    /// <returns>null si se alcanzó el límite de conexiones de la instancia o de la sesión.</returns>
    /// <exception cref="BackendUnavailableException">Redis no responde.</exception>
    public async Task<LoopaEventSubscription?> SubscribeAsync(string commerceId, Guid sessionId)
    {
        try
        {
            await EnsureSubscribedAsync();
        }
        catch (Exception ex) when (ex is not BackendUnavailableException)
        {
            throw new BackendUnavailableException("Redis no disponible (eventos en tiempo real).", ex);
        }

        var o = options.CurrentValue;
        lock (_gate)
        {
            var perSession = _bySession.GetValueOrDefault(sessionId);
            if (_connections >= o.MaxConnections || perSession >= o.MaxConnectionsPerSession) return null;

            var subscription = new LoopaEventSubscription(this, commerceId, sessionId, Channel.CreateBounded<LoopaEvent>(
                new BoundedChannelOptions(o.BufferSize) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true }));
            if (!_byCommerce.TryGetValue(commerceId, out var subscriptions)) _byCommerce[commerceId] = subscriptions = [];
            subscriptions.Add(subscription);
            _bySession[sessionId] = perSession + 1;
            _connections++;
            return subscription;
        }
    }

    internal void Remove(LoopaEventSubscription subscription)
    {
        lock (_gate)
        {
            if (!_byCommerce.TryGetValue(subscription.CommerceId, out var subscriptions) || !subscriptions.Remove(subscription)) return;
            if (subscriptions.Count == 0) _byCommerce.Remove(subscription.CommerceId);
            if (--_bySession[subscription.SessionId] == 0) _bySession.Remove(subscription.SessionId);
            _connections--;
        }
    }

    /// <summary>Una sola suscripción a Redis por instancia; si falló (Redis caído), se reintenta con la siguiente conexión.</summary>
    private Task EnsureSubscribedAsync()
    {
        lock (_gate)
        {
            if (_subscribed is null || _subscribed.IsFaulted || _subscribed.IsCanceled)
                _subscribed = redis.SubscribeAsync(RedisKeys.EventsChannel, Dispatch);
            return _subscribed;
        }
    }

    private void Dispatch(string message)
    {
        LoopaEvent? loopaEvent;
        try
        {
            loopaEvent = JsonSerializer.Deserialize<LoopaEvent>(message, Json);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Evento ilegible en el canal de tiempo real");
            return;
        }
        if (loopaEvent?.CommerceId is null) return;

        LoopaEventSubscription[] targets;
        lock (_gate) targets = _byCommerce.TryGetValue(loopaEvent.CommerceId, out var subscriptions) ? [.. subscriptions] : [];
        foreach (var target in targets) target.Writer.TryWrite(loopaEvent);
    }
}

/// <summary>Conexión de una app al canal en tiempo real: recibe solo los eventos de su comercio. Dispose la libera.</summary>
public sealed class LoopaEventSubscription : IDisposable
{
    private readonly LoopaEventHub _hub;
    private readonly Channel<LoopaEvent> _channel;
    private int _disposed;

    internal LoopaEventSubscription(LoopaEventHub hub, string commerceId, Guid sessionId, Channel<LoopaEvent> channel)
    {
        (_hub, CommerceId, SessionId, _channel) = (hub, commerceId, sessionId, channel);
    }

    public string CommerceId { get; }

    public Guid SessionId { get; }

    public ChannelReader<LoopaEvent> Reader => _channel.Reader;

    internal ChannelWriter<LoopaEvent> Writer => _channel.Writer;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _hub.Remove(this);
        _channel.Writer.TryComplete();
    }
}
