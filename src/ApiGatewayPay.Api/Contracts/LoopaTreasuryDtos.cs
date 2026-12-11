using System.ComponentModel.DataAnnotations;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;

namespace ApiGatewayPay.Api.Contracts;

public static class TreasuryApiValues
{
    public static readonly IReadOnlyDictionary<string, TreasuryType> Types = new Dictionary<string, TreasuryType>
    {
        ["ingreso"] = TreasuryType.Income,
        ["egreso"] = TreasuryType.Expense,
        ["transferencia_pasarela"] = TreasuryType.GatewayTransfer,
    };

    public static string? Type(TreasuryType? type) => type is { } t ? Types.First(x => x.Value == t).Key : null;

    public static string? Status(ReconciliationStatus? status) => status switch
    {
        ReconciliationStatus.Pending => "pendiente",
        ReconciliationStatus.Confirmed => "confirmado",
        ReconciliationStatus.Dispersed => "dispersado",
        ReconciliationStatus.Rejected => "rechazado",
        _ => null,
    };
}

/// <summary>
/// POST /api/v1/pagos: egreso (pago a proveedores, insumos, gastos) o transferencia de pasarela (liquidación de Openpay a la
/// cuenta del comercio). Los ingresos no se registran aquí: nacen de las ventas. Montos en centavos de COP.
/// </summary>
public sealed record PagoRequest
{
    [Required, RegularExpression("^(egreso|transferencia_pasarela)$")] public string Tipo { get; init; } = default!;
    [Required, RegularExpression("^(qr_breb|nequi|daviplata|efectivo|transferencia)$")] public string MedioPago { get; init; } = default!;
    [Required, Range(1, 99_999_999_999_999)] public long? MontoMinor { get; init; }
    [Range(0, 99_999_999_999_999)] public long ComisionMinor { get; init; }
    [Required, StringLength(500, MinimumLength = 3), RegularExpression(ProductoRequest.DisplayText)] public string Concepto { get; init; } = default!;
    [StringLength(100), RegularExpression(ProductoRequest.DisplayText)] public string? ReferenciaExterna { get; init; }
    public DateTimeOffset? Fecha { get; init; }

    public TreasuryCommand ToCommand(string idempotencyKey) => new(TreasuryApiValues.Types[Tipo], SaleApiValues.Methods[MedioPago],
        MontoMinor!.Value, ComisionMinor, Concepto.Trim(), ReferenciaExterna?.Trim(), Fecha?.UtcDateTime, idempotencyKey);
}

public sealed record PagoResponse(
    string Id, string Referencia, string? Tipo, string? MedioPago, long? MontoBrutoMinor, long? ComisionMinor, long? MontoNetoMinor,
    string? ReferenciaExterna, string? EstadoConciliacion, DateTime? Fecha, string? Observaciones, string? VentaId)
{
    public static PagoResponse From(TreasuryMovement m) => new(m.Id, m.Reference, TreasuryApiValues.Type(m.Type),
        m.Method is { } method ? SaleApiValues.Method(method) : null, m.GrossMinor, m.FeeMinor, m.NetMinor, m.ExternalReference,
        TreasuryApiValues.Status(m.Status), m.Date, m.Notes, m.SaleId);
}

public sealed record PagosResponse(IReadOnlyList<PagoResponse> Items, int Pagina, bool HaySiguiente, int? TotalPaginas);
