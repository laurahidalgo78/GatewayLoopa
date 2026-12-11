using System.Globalization;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Messaging;
using ApiGatewayPay.Core.Ports.Persistence;
using ApiGatewayPay.Infrastructure.Messaging;
using ApiGatewayPay.Infrastructure.Redis;
using ApiGatewayPay.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace ApiGatewayPay.Tests.Unit;

/// <summary>
/// Las pruebas de Redis corren siempre contra <see cref="InMemoryRedisStore"/> y, si la variable AGP_TEST_REDIS tiene una
/// cadena de conexión (en CI, el servicio redis del workflow), también contra un Redis real: así se comprueba que el modo
/// memoria de desarrollo se comporta igual que producción.
/// </summary>
public static class RedisBackends
{
    public const string Memory = "memoria";
    public const string Server = "redis";
    private static readonly string? ConnectionString = Environment.GetEnvironmentVariable("AGP_TEST_REDIS");
    private static readonly Lazy<IConnectionMultiplexer> Connection = new(() => ConnectionMultiplexer.Connect(ConnectionString!));

    public static TheoryData<string> All
    {
        get
        {
            var backends = new TheoryData<string> { Memory };
            if (!string.IsNullOrWhiteSpace(ConnectionString)) backends.Add(Server);
            return backends;
        }
    }

    /// <param name="time">Solo lo usa el modo memoria; Redis real vence las claves con su propio reloj.</param>
    public static IRedisStore Create(string backend, TimeProvider? time = null) =>
        backend == Server ? new RedisServerStore(Connection.Value) : new InMemoryRedisStore(time ?? TimeProvider.System);

    /// <summary>Ids únicos: en un Redis real siguen las claves de corridas anteriores.</summary>
    public static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";
}

public sealed class RedisStoreTests
{
    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task A_transaction_writes_everything_only_when_every_condition_holds(string backend)
    {
        var redis = RedisBackends.Create(backend);
        var (key, other) = (RedisBackends.NewId("agp:test"), RedisBackends.NewId("agp:test"));

        Assert.True(await redis.CommitAsync(new RedisTransaction().WhenMissing(key).SetHash(key, ("estado", "nuevo"), ("version", "1"))));
        Assert.False(await redis.CommitAsync(new RedisTransaction().WhenMissing(key).SetHash(key, ("estado", "pisado"))));
        Assert.False(await redis.CommitAsync(new RedisTransaction().WhenHashEquals(key, "version", "2").SetHash(key, ("estado", "pisado"))));
        Assert.True(await redis.CommitAsync(new RedisTransaction()
            .WhenExists(key).WhenHashEquals(key, "version", "1").WhenHashNotEquals(key, "estado", "cerrado").WhenHashFieldMissing(key, "usado")
            .SetHash(key, ("version", "2"))));

        // Una condición fallida no deja escrituras a medias, aunque toquen otras claves.
        Assert.False(await redis.CommitAsync(new RedisTransaction().WhenStringEquals(other, "x").SetString(other, "y").Delete(key)));
        Assert.Null(await redis.GetStringAsync(other));
        var hash = await redis.GetHashAsync(key);
        Assert.Equal(("nuevo", "2"), (hash!["estado"], hash["version"]));
    }

    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task Concurrent_commits_on_the_same_condition_have_a_single_winner(string backend)
    {
        var redis = RedisBackends.Create(backend);
        var key = RedisBackends.NewId("agp:test");

        var wins = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(() => redis.CommitAsync(new RedisTransaction().WhenMissing(key).SetString(key, i.ToString(CultureInfo.InvariantCulture))))));

        Assert.Single(wins, won => won);
    }

    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task Sorted_sets_return_the_due_members_in_order(string backend)
    {
        var redis = RedisBackends.Create(backend);
        var key = RedisBackends.NewId("agp:test");
        await redis.CommitAsync(new RedisTransaction().AddToSortedSet(key, "c", 30).AddToSortedSet(key, "a", 10).AddToSortedSet(key, "b", 20).AddToSortedSet(key, "d", 40));

        Assert.Equal(new[] { "a", "b" }, await redis.RangeByScoreAsync(key, 25, 10));
        Assert.Equal(new[] { "a" }, await redis.RangeByScoreAsync(key, 25, 1));
        await redis.CommitAsync(new RedisTransaction().RemoveFromSortedSet(key, "a").AddToSortedSet(key, "d", 5));
        Assert.Equal(new[] { "d", "b", "c" }, await redis.RangeByScoreAsync(key, 30, 10));
    }

    [Fact]
    public async Task Keys_expire_with_the_gateway_clock_and_updating_a_hash_keeps_its_expiration()
    {
        var time = new FakeTime(DateTimeOffset.Parse("2026-12-02T12:00:00Z", CultureInfo.InvariantCulture));
        var redis = new InMemoryRedisStore(time);
        await redis.CommitAsync(new RedisTransaction()
            .SetString("nonce", "1", TimeSpan.FromMinutes(10))
            .SetHash("sesion", ("version", "1")).Expire("sesion", TimeSpan.FromMinutes(5))
            .SetString("contador", "7"));

        time.Advance(TimeSpan.FromMinutes(4));
        await redis.CommitAsync(new RedisTransaction().SetHash("sesion", ("version", "2")));
        time.Advance(TimeSpan.FromMinutes(2));

        Assert.Null(await redis.GetHashAsync("sesion"));
        Assert.Equal("1", await redis.GetStringAsync("nonce"));
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.False(await redis.ExistsAsync("nonce"));
        Assert.Equal("7", await redis.GetStringAsync("contador")); // sin vencimiento
    }
}

public sealed class RedisLoopaSessionStoreTests
{
    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task A_session_keeps_its_credential_until_it_expires_and_only_one_renewal_wins(string backend)
    {
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var store = new RedisLoopaSessionStore(RedisBackends.Create(backend, time), time);
        var session = new LoopaSession(Guid.NewGuid(), "u-1", "acc-1", null, time.GetUtcNow().UtcDateTime.AddHours(1));
        await store.CreateAsync(session, "cifrado-v1", default);

        Assert.Equal(session, await store.GetActiveAsync(session.Id, default));
        Assert.Equal(new LoopaBackendCredential("cifrado-v1", 1), await store.GetCredentialAsync(session.Id, default));
        Assert.True(await store.TryUpdateCredentialAsync(session.Id, 1, "cifrado-v2", default));
        Assert.False(await store.TryUpdateCredentialAsync(session.Id, 1, "cifrado-otro", default)); // otra renovación ya ganó
        Assert.Equal(new LoopaBackendCredential("cifrado-v2", 2), await store.GetCredentialAsync(session.Id, default));

        time.Advance(TimeSpan.FromHours(2));
        Assert.Null(await store.GetActiveAsync(session.Id, default));
        Assert.Null(await store.GetCredentialAsync(session.Id, default));
    }

    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task Revoking_a_session_discards_its_credential(string backend)
    {
        var store = new RedisLoopaSessionStore(RedisBackends.Create(backend), TimeProvider.System);
        var session = new LoopaSession(Guid.NewGuid(), "u-1", "acc-1", "sg-1", DateTime.UtcNow.AddHours(1));
        await store.CreateAsync(session, "cifrado", default);

        await store.RevokeAsync(session.Id, default);

        Assert.Null(await store.GetActiveAsync(session.Id, default));
        Assert.False(await store.TryUpdateCredentialAsync(session.Id, 1, "cifrado-v2", default)); // no revive la sesión
        Assert.Null(await store.GetActiveAsync(session.Id, default));
    }
}

public sealed class RedisLoopaSaleRequestStoreTests
{
    private static readonly SaleResult Result =
        new("venta-1", "VTA-1", SaleStatus.Paid, SalePaymentMethod.Cash, new SaleTotals(2500000, 0, 0, 0, 2500000), null, 500000);

    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task A_key_is_reserved_once_and_released_only_while_unfinished(string backend)
    {
        var store = new RedisLoopaSaleRequestStore(RedisBackends.Create(backend), Options.Create(new RedisOptions()), TimeProvider.System);
        var commerce = RedisBackends.NewId("acc");

        Assert.Null(await store.TryBeginAsync(commerce, "clave-1", "hash-a", default));
        var inProgress = await store.TryBeginAsync(commerce, "clave-1", "hash-a", default);
        Assert.Equal((SaleRequestStatus.Processing, "hash-a"), (inProgress!.Status, inProgress.RequestHash));

        await store.ReleaseAsync(commerce, "clave-1", default);
        Assert.Null(await store.TryBeginAsync(commerce, "clave-1", "hash-a", default)); // liberada: el cliente puede reintentar

        await store.CompleteAsync(commerce, "clave-1", Result, default);
        await store.ReleaseAsync(commerce, "clave-1", default); // una venta registrada no se libera
        var completed = await store.TryBeginAsync(commerce, "clave-1", "hash-a", default);
        Assert.Equal((SaleRequestStatus.Completed, "venta-1", Result), (completed!.Status, completed.SaleId, completed.Result));
    }

    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task Only_one_request_takes_over_an_abandoned_reservation(string backend)
    {
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var store = new RedisLoopaSaleRequestStore(RedisBackends.Create(backend, time), Options.Create(new RedisOptions()), time);
        var commerce = RedisBackends.NewId("acc");
        await store.TryBeginAsync(commerce, "clave-1", "hash-a", default);

        Assert.False(await store.TryTakeOverAsync(commerce, "clave-1", time.GetUtcNow().UtcDateTime.AddMinutes(-2), default)); // aún en curso
        time.Advance(TimeSpan.FromMinutes(5));
        var cutoff = time.GetUtcNow().UtcDateTime.AddMinutes(-2);
        var takes = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => store.TryTakeOverAsync(commerce, "clave-1", cutoff, default))));

        Assert.Single(takes, taken => taken);
    }
}

public sealed class RefreshTokenServiceTests
{
    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task Tokens_rotate_and_reusing_one_revokes_the_whole_session(string backend)
    {
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var alerts = new RecordingAlerts();
        var service = new RefreshTokenService(RedisBackends.Create(backend, time), alerts, time);
        var grant = new SessionGrant("u-1", "acc-1", "ventas:write", "pwd", "urn:agp:loa:pwd", time.GetUtcNow().UtcDateTime);
        var sessionId = Guid.NewGuid();
        var first = await service.IssueAsync(grant, TimeSpan.FromMinutes(60), sessionId, time.GetUtcNow().UtcDateTime.AddHours(12), default);

        var rotated = await service.RotateAsync(first, TimeSpan.FromMinutes(60), default);
        Assert.Equal((grant, sessionId), (rotated!.Value.Grant, rotated.Value.FamilyId));

        Assert.Null(await service.RotateAsync(first, TimeSpan.FromMinutes(60), default)); // reutilizado: indicio de robo
        Assert.Single(alerts.Sent, a => a.Code == "refresh_token_reuse");
        Assert.Null(await service.RotateAsync(rotated.Value.NewToken, TimeSpan.FromMinutes(60), default)); // la sesión quedó revocada
    }

    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task An_expired_token_is_rejected_and_logout_closes_the_session(string backend)
    {
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var service = new RefreshTokenService(RedisBackends.Create(backend, time), new RecordingAlerts(), time);
        var grant = new SessionGrant("u-1", "acc-1", "ventas:write", "pwd", "urn:agp:loa:pwd", time.GetUtcNow().UtcDateTime);
        var sessionId = Guid.NewGuid();
        var expiring = await service.IssueAsync(grant, TimeSpan.FromMinutes(60), sessionId, time.GetUtcNow().UtcDateTime.AddHours(12), default);
        time.Advance(TimeSpan.FromMinutes(61));
        Assert.Null(await service.RotateAsync(expiring, TimeSpan.FromMinutes(60), default));

        var token = await service.IssueAsync(grant, TimeSpan.FromMinutes(60), sessionId, time.GetUtcNow().UtcDateTime.AddHours(12), default);
        Assert.Equal(sessionId, await service.RevokeAsync(token, default));
        Assert.Null(await service.RotateAsync(token, TimeSpan.FromMinutes(60), default));
    }
}

public sealed class RedisWebhookInboxTests
{
    [Theory, MemberData(nameof(RedisBackends.All), MemberType = typeof(RedisBackends))]
    public async Task An_event_and_its_job_are_saved_together_once(string backend)
    {
        var redis = RedisBackends.Create(backend);
        var options = Options.Create(new RedisOptions());
        var eventId = RedisBackends.NewId("charge.succeeded:tr");

        async Task<Guid> ReceiveAsync()
        {
            var unitOfWork = new RedisUnitOfWork(redis);
            var item = new WebhookInboxItem(Guid.CreateVersion7(), "openpay", eventId, "charge.succeeded", "ch_1", DateTime.UtcNow);
            new RedisWebhookInbox(redis, unitOfWork, options, TimeProvider.System).Add(item);
            new RedisJobQueue(unitOfWork, TimeProvider.System).Enqueue(JobTypes.ProcessLoopaPaymentWebhook, new WebhookJob(item.Id));
            await unitOfWork.SaveChangesAsync(default);
            return item.Id;
        }

        var id = await ReceiveAsync();
        await Assert.ThrowsAsync<DuplicateKeyException>(ReceiveAsync); // el mismo evento recibido otra vez a la vez

        var inbox = new RedisWebhookInbox(redis, new RedisUnitOfWork(redis), options, TimeProvider.System);
        Assert.True(await inbox.ExistsAsync("openpay", eventId, default));
        Assert.Equal("ch_1", (await inbox.GetAsync(id, default))!.Reference);
        var nonce = RedisBackends.NewId("nonce");
        Assert.True(await inbox.TryRegisterNonceAsync("openpay", nonce, DateTime.UtcNow.AddMinutes(10), default));
        Assert.False(await inbox.TryRegisterNonceAsync("openpay", nonce, DateTime.UtcNow.AddMinutes(10), default)); // replay
    }
}

/// <summary>Solo en memoria: la cola usa claves fijas que, en un Redis real compartido, verían trabajos de otras corridas.</summary>
public sealed class JobWorkerTests
{
    private readonly FakeTime _time = new(DateTimeOffset.Parse("2026-12-02T12:00:00Z", CultureInfo.InvariantCulture));
    private readonly InMemoryRedisStore _redis;
    private readonly CountingHandler _handler = new();

    public JobWorkerTests() => _redis = new InMemoryRedisStore(_time);

    [Fact]
    public async Task A_job_is_processed_once_and_leaves_the_queue()
    {
        await EnqueueAsync();
        var worker = Worker();

        Assert.Equal(1, await worker.ProcessBatchAsync(default));
        Assert.Equal(0, await worker.ProcessBatchAsync(default));
        Assert.Equal(1, _handler.Calls);
        Assert.Empty(await _redis.RangeByScoreAsync(RedisKeys.ReadyJobs, double.MaxValue, 10));
    }

    [Fact]
    public async Task A_failing_job_is_retried_later_and_ends_in_the_dead_letter()
    {
        _handler.Outcome = JobResult.Retry(TimeSpan.FromMinutes(1), "backend_caido");
        await EnqueueAsync();
        var worker = Worker(maxAttempts: 2);

        Assert.Equal(1, await worker.ProcessBatchAsync(default));
        Assert.Equal(0, await worker.ProcessBatchAsync(default)); // espera su turno
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await worker.ProcessBatchAsync(default));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await worker.ProcessBatchAsync(default));

        Assert.Equal(2, _handler.Calls);
        Assert.Single(await _redis.RangeByScoreAsync(RedisKeys.DeadJobs, double.MaxValue, 10));
    }

    [Fact]
    public async Task A_job_of_a_dead_instance_is_retaken_only_when_its_lease_expires()
    {
        using var dying = new CancellationTokenSource();
        _handler.DieOnFirstCall = dying;
        await EnqueueAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker().ProcessBatchAsync(dying.Token));
        var other = Worker();
        Assert.Equal(0, await other.ProcessBatchAsync(default)); // sigue arrendado a la instancia caída
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(1, await other.ProcessBatchAsync(default));
        Assert.Equal(2, _handler.Calls);
    }

    private JobWorker Worker(int maxAttempts = 3)
    {
        var services = new ServiceCollection().AddSingleton<IJobHandler>(_handler).BuildServiceProvider();
        return new JobWorker(_redis, services.GetRequiredService<IServiceScopeFactory>(),
            new StaticMonitor<QueueOptions>(new QueueOptions { MaxAttempts = maxAttempts, LeaseSeconds = 60 }), Options.Create(new RedisOptions()), _time,
            NullLogger<JobWorker>.Instance);
    }

    private async Task EnqueueAsync()
    {
        var unitOfWork = new RedisUnitOfWork(_redis);
        new RedisJobQueue(unitOfWork, _time).Enqueue(CountingHandler.Type, new WebhookJob(Guid.NewGuid()));
        await unitOfWork.SaveChangesAsync(default);
    }

    private sealed class CountingHandler : IJobHandler
    {
        public const string Type = "prueba";
        public string JobType => Type;
        public int Calls { get; private set; }
        public JobResult Outcome { get; set; } = JobResult.Done();
        public CancellationTokenSource? DieOnFirstCall { get; set; }

        public Task<JobResult> HandleAsync(string payloadJson, JobContext context, CancellationToken ct)
        {
            Calls++;
            if (Calls == 1 && DieOnFirstCall is { } dying)
            {
                dying.Cancel();
                throw new OperationCanceledException(dying.Token);
            }
            return Task.FromResult(Outcome);
        }
    }
}
