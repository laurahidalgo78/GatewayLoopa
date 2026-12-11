namespace ApiGatewayPay.Core.Ports.Loopa;

/// <summary>
/// Aviso en tiempo real para las apps de un comercio (documento técnico §3.1: "notifica al frontend en tiempo real" y §5.1
/// paso 7: pantalla verde de "Pago Exitoso"). Lleva lo mínimo para reaccionar; el detalle se consulta con el token del
/// usuario, así SuiteCRM sigue decidiendo qué ve cada uno.
/// </summary>
public sealed record LoopaEvent(Guid Id, string Type, string CommerceId, DateTime OccurredAt, IReadOnlyDictionary<string, object?> Data)
{
    public static LoopaEvent Create(string type, string commerceId, DateTime occurredAt, IReadOnlyDictionary<string, object?> data) =>
        new(Guid.CreateVersion7(), type, commerceId, occurredAt, data);
}

public static class LoopaEventTypes
{
    /// <summary>Un cobro QR quedó confirmado: la venta pasó a Pagado.</summary>
    public const string SalePaid = "venta.pagada";

    /// <summary>El proveedor de facturación avisó el resultado de la DIAN: factura aceptada o rechazada.</summary>
    public const string InvoiceUpdated = "factura.actualizada";
}

public interface ILoopaEventPublisher
{
    /// <summary>
    /// Entrega en el mejor esfuerzo a las apps conectadas del comercio: no lanza. Si falla o la app no estaba conectada, se
    /// entera por el polling de respaldo (GET /api/v1/ventas/{id}/estado).
    /// </summary>
    Task PublishAsync(LoopaEvent loopaEvent, CancellationToken ct);
}
