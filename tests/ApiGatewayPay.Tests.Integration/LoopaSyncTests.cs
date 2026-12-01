using System.Globalization;
using System.Net;
using System.Text.Json;

namespace ApiGatewayPay.Tests.Integration;

public class LoopaSyncTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    private const string Url = "/api/v1/sync/offline-batch";

    /// <summary>Hora del dispositivo (Colombia) hace media hora, sin fracciones de segundo.</summary>
    private static readonly DateTimeOffset SoldAt =
        new DateTimeOffset(DateTime.UtcNow.AddMinutes(-30).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(-5));

    /// <summary>2 × Café Huila (catálogo: $17.500 + IVA 19 %).</summary>
    private static object CafeSale(string uuid, string tipoPago = "efectivo", long price = 1_750_000, long charged = 4_165_000, bool qr = false) => new
    {
        uuidOffline = uuid, fechaCreacionDispositivo = SoldAt, tipoPago,
        items = new[] { new { productoId = "prod-cafe", descripcion = "Café Huila 300g", cantidad = 2, precioUnitarioMinor = price, porcentajeIva = 19 } },
        montoCobradoMinor = charged, qrBloqueado = qr,
    };

    [Fact]
    public async Task Offline_sales_are_registered_once_as_paid_with_their_origin_and_conflicts()
    {
        string clean = NewUuid(), oldPrice = NewUuid();
        // El dispositivo tenía el Café a $16.000: 2 × 16.000 + IVA 19 % = $38.080, cobrado con QR Nequi bloqueado.
        var batch = new { ventas = new[] { CafeSale(clean), CafeSale(oldPrice, "nequi", 1_600_000, 3_808_000, qr: true) } };
        var response = await (await Cashier()).PostJsonAsync(Url, batch);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal((1, 1, 0), (body.GetProperty("sincronizadas").GetInt32(), body.GetProperty("conflictos").GetInt32(), body.GetProperty("rechazadas").GetInt32()));
        var (first, second) = (body.GetProperty("resultados")[0], body.GetProperty("resultados")[1]);
        Assert.Equal(("sincronizada", clean), (first.GetProperty("estado").GetString(), first.GetProperty("uuidOffline").GetString()));
        Assert.Equal("conflicto", second.GetProperty("estado").GetString());
        Assert.Equal(["price_changed"], second.GetProperty("motivos").EnumerateArray().Select(m => m.GetString()!));

        var sale = Sale(first.GetProperty("ventaId").GetString()!);
        Assert.Equal(("Offline_Contingencia", "Sincronizado", "Pagado", clean, 0), ((string)sale["origen_registro_c"]!, (string)sale["estado_sincronizacion_c"]!,
            (string)sale["estado_pago_c"]!, (string)sale["uuid_offline_c"]!, (int)sale["qr_offline_bloqueado_c"]!));
        var deviceUtc = SoldAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Assert.Equal((deviceUtc, deviceUtc), ((string)sale["fecha_creacion_dispositivo_c"]!, (string)sale["fecha_venta_c"]!));
        Assert.Equal("Confirmado", (string)Income(first.GetProperty("ventaId").GetString()!)["estado_conciliacion_c"]!);

        var conflicted = Sale(second.GetProperty("ventaId").GetString()!);
        Assert.Equal(("Conflicto_Revision", 1), ((string)conflicted["estado_sincronizacion_c"]!, (int)conflicted["qr_offline_bloqueado_c"]!));
        var income = Income(second.GetProperty("ventaId").GetString()!);
        Assert.Equal("Pendiente", (string)income["estado_conciliacion_c"]!);
        Assert.EndsWith("Revisar: price_changed", (string)income["observaciones_c"]!);

        // Reenvío del mismo lote (p. ej. se perdió la respuesta): nada se registra dos veces.
        var resent = await (await (await Cashier()).PostJsonAsync(Url, batch)).JsonAsync();
        Assert.Equal(2, resent.GetProperty("duplicadas").GetInt32());
        Assert.Equal(first.GetProperty("ventaId").GetString(), resent.GetProperty("resultados")[0].GetProperty("ventaId").GetString());
        Assert.Single(factory.SuiteCrm.Records("LP_LP_Ventas"), v => (string?)v["attributes"]!["uuid_offline_c"] == clean);
    }

    [Fact]
    public async Task A_malformed_sale_is_rejected_alone_without_blocking_the_rest()
    {
        var quick = NewUuid();
        var batch = new object[]
        {
            new { uuidOffline = quick, fechaCreacionDispositivo = SoldAt, tipoPago = "transferencia", montoMinor = 50_000, montoCobradoMinor = 50_000 },
            new { uuidOffline = NewUuid(), fechaCreacionDispositivo = SoldAt, tipoPago = "qr_breb", montoMinor = 50_000, montoCobradoMinor = 50_000 },
            new { fechaCreacionDispositivo = SoldAt, tipoPago = "efectivo", montoMinor = 50_000, montoCobradoMinor = 50_000 },
        };
        var body = await (await (await Cashier()).PostJsonAsync(Url, new { ventas = batch })).JsonAsync();
        var results = body.GetProperty("resultados").EnumerateArray().ToList();

        Assert.Equal(["sincronizada", "rechazada", "rechazada"], results.Select(r => r.GetProperty("estado").GetString()!));
        Assert.Equal(["invalid_sale", "campo:tipoPago"], results[1].GetProperty("motivos").EnumerateArray().Select(m => m.GetString()!));
        Assert.Equal(JsonValueKind.Null, results[2].GetProperty("uuidOffline").ValueKind);
        Assert.Contains("campo:uuidOffline", results[2].GetProperty("motivos").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(2, results[2].GetProperty("indice").GetInt32());
    }

    [Fact]
    public async Task The_same_uuid_with_different_content_is_rejected()
    {
        var uuid = NewUuid();
        await (await Cashier()).PostJsonAsync(Url, new { ventas = new[] { CafeSale(uuid) } });
        var body = await (await (await Cashier()).PostJsonAsync(Url, new { ventas = new[] { CafeSale(uuid, charged: 4_000_000) } })).JsonAsync();
        var result = body.GetProperty("resultados")[0];
        Assert.Equal(("rechazada", "uuid_reused"), (result.GetProperty("estado").GetString(), result.GetProperty("motivos")[0].GetString()));
    }

    [Fact]
    public async Task The_batch_is_limited_and_requires_authentication()
    {
        var tooMany = Enumerable.Range(0, 26).Select(_ => CafeSale(NewUuid())).ToArray();
        var large = await (await Cashier()).PostJsonAsync(Url, new { ventas = tooMany });
        Assert.Equal((HttpStatusCode.BadRequest, "batch_too_large"), (large.StatusCode, await large.CodeAsync()));

        var empty = await (await Cashier()).PostJsonAsync(Url, new { ventas = Array.Empty<object>() });
        Assert.Equal((HttpStatusCode.BadRequest, "validation_failed"), (empty.StatusCode, await empty.CodeAsync()));

        var anonymous = await factory.CreateClient().PostJsonAsync(Url, new { ventas = new[] { CafeSale(NewUuid()) } });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    private Task<HttpClient> Cashier() => factory.AsAsync("cajero@espiga");

    private static string NewUuid() => Guid.NewGuid().ToString();

    private System.Text.Json.Nodes.JsonNode Sale(string id) => factory.SuiteCrm.Record("LP_LP_Ventas", id)!["attributes"]!;

    private System.Text.Json.Nodes.JsonNode Income(string saleId) =>
        Assert.Single(factory.SuiteCrm.Records("LP_LP_Pagos"), p => (string?)p["attributes"]!["venta_id_c"] == saleId)["attributes"]!;
}
