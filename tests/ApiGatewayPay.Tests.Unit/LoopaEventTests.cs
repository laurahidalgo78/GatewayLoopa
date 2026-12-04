using ApiGatewayPay.Api.Endpoints;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Infrastructure.Events;
using ApiGatewayPay.Infrastructure.Redis;
using Microsoft.Extensions.Logging.Abstractions;

namespace ApiGatewayPay.Tests.Unit;

public class LoopaEventHubTests
{
    private readonly InMemoryRedisStore _redis = new(TimeProvider.System);

    [Fact]
    public async Task Each_app_receives_only_the_events_of_its_commerce()
    {
        var hub = Hub();
        using var espiga = (await hub.SubscribeAsync("acc-espiga", Guid.NewGuid()))!;
        using var other = (await hub.SubscribeAsync("acc-otro", Guid.NewGuid()))!;

        await hub.PublishAsync(SalePaid("acc-espiga"), default);

        Assert.True(espiga.Reader.TryRead(out var received));
        Assert.Equal((LoopaEventTypes.SalePaid, "venta-1"), (received!.Type, received.Data["ventaId"]?.ToString()));
        Assert.False(other.Reader.TryRead(out _));
    }

    [Fact]
    public async Task An_event_reaches_the_app_connected_to_another_instance()
    {
        var (processingWebhooks, holdingTheConnection) = (Hub(), Hub()); // dos instancias del gateway sobre el mismo Redis
        using var app = (await holdingTheConnection.SubscribeAsync("acc-espiga", Guid.NewGuid()))!;

        await processingWebhooks.PublishAsync(SalePaid("acc-espiga"), default);

        Assert.True(app.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Connections_are_limited_per_session_and_per_instance_and_freed_on_close()
    {
        var hub = Hub(new LoopaEventOptions { MaxConnectionsPerSession = 1, MaxConnections = 2 });
        var session = Guid.NewGuid();

        var first = await hub.SubscribeAsync("acc-espiga", session);
        Assert.NotNull(first);
        Assert.Null(await hub.SubscribeAsync("acc-espiga", session));
        using var second = await hub.SubscribeAsync("acc-espiga", Guid.NewGuid());
        Assert.Null(await hub.SubscribeAsync("acc-espiga", Guid.NewGuid())); // instancia llena

        first!.Dispose();
        using var again = await hub.SubscribeAsync("acc-espiga", session);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task A_slow_app_keeps_the_newest_events()
    {
        var hub = Hub(new LoopaEventOptions { BufferSize = 2 });
        using var app = (await hub.SubscribeAsync("acc-espiga", Guid.NewGuid()))!;

        for (var i = 1; i <= 3; i++) await hub.PublishAsync(SalePaid("acc-espiga", $"venta-{i}"), default);

        Assert.True(app.Reader.TryRead(out var oldest));
        Assert.Equal("venta-2", oldest!.Data["ventaId"]?.ToString());
    }

    [Fact]
    public void Events_are_written_as_server_sent_events_on_a_single_data_line()
    {
        var sse = LoopaEventEndpoints.Format(SalePaid("acc-espiga") with
        {
            Data = new Dictionary<string, object?> { ["ventaId"] = "venta-1", ["mensajes"] = "línea 1\nlínea 2" },
        });

        var lines = sse.Split('\n');
        Assert.StartsWith("id: ", lines[0], StringComparison.Ordinal);
        Assert.Equal("event: venta.pagada", lines[1]);
        Assert.StartsWith("data: {\"id\":", lines[2], StringComparison.Ordinal);
        Assert.Equal(["", ""], lines[3..]); // el salto de línea del mensaje va escapado dentro del JSON
        using var data = System.Text.Json.JsonDocument.Parse(lines[2]["data: ".Length..]);
        Assert.Equal(("venta.pagada", "línea 1\nlínea 2"), (data.RootElement.GetProperty("tipo").GetString(), data.RootElement.GetProperty("mensajes").GetString()));
    }

    private LoopaEventHub Hub(LoopaEventOptions? options = null) =>
        new(_redis, new StaticMonitor<LoopaEventOptions>(options ?? new LoopaEventOptions()), NullLogger<LoopaEventHub>.Instance);

    private static LoopaEvent SalePaid(string commerceId, string saleId = "venta-1") =>
        LoopaEvent.Create(LoopaEventTypes.SalePaid, commerceId, DateTime.UtcNow, new Dictionary<string, object?> { ["ventaId"] = saleId, ["estado"] = "pagado" });
}
