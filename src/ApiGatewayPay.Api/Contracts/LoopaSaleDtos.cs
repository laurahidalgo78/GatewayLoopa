using System.ComponentModel.DataAnnotations;
using ApiGatewayPay.Api.Endpoints;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;

namespace ApiGatewayPay.Api.Contracts;

public static class SaleApiValues
{
    public static readonly IReadOnlyDictionary<string, SalePaymentMethod> Methods = new Dictionary<string, SalePaymentMethod>
    {
        ["qr_breb"] = SalePaymentMethod.QrBreB,
        ["nequi"] = SalePaymentMethod.Nequi,
        ["daviplata"] = SalePaymentMethod.Daviplata,
        ["efectivo"] = SalePaymentMethod.Cash,
        ["transferencia"] = SalePaymentMethod.BankTransfer,
    };

    public static readonly IReadOnlyDictionary<string, SaleStatus> Statuses = new Dictionary<string, SaleStatus>
    {
        ["pendiente"] = SaleStatus.Pending,
        ["pagado"] = SaleStatus.Paid,
        ["fallido"] = SaleStatus.Failed,
        ["expirado"] = SaleStatus.Expired,
        ["anulado"] = SaleStatus.Voided,
    };

    public static string Method(SalePaymentMethod method) => Methods.First(m => m.Value == method).Key;

    public static string Status(SaleStatus status) => Statuses.First(s => s.Value == status).Key;
}

/// <summary>
/// POST /api/v1/ventas. Con catálogo: items (precio e IVA salen del catálogo del comercio, nunca del cliente).
/// Datáfono de monto directo: montoMinor. Montos en centavos de COP.
/// </summary>
public sealed record VentaRequest : IValidatableObject
{
    [Required, RegularExpression("^(qr_breb|nequi|daviplata|efectivo|transferencia)$")] public string TipoPago { get; init; } = default!;
    [MaxLength(100)] public IReadOnlyList<VentaItemRequest>? Items { get; init; }
    [Range(1, 99_999_999_999_999)] public long? MontoMinor { get; init; }
    [Range(0, 99_999_999_999_999)] public long DescuentoMinor { get; init; }
    [Range(0, 99_999_999_999_999)] public long PropinaMinor { get; init; }
    [Range(1, 99_999_999_999_999)] public long? EfectivoRecibidoMinor { get; init; }
    /// <summary>Foto opcional del comprobante (Nequi, Daviplata, transferencia), ya almacenada.</summary>
    [StringLength(2048)] public string? ComprobanteUrl { get; init; }
    [StringLength(64)] public string? ClienteId { get; init; }
    public ClienteUpsertRequest? Cliente { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var hasItems = Items is { Count: > 0 };
        if (hasItems == MontoMinor.HasValue)
            yield return new ValidationResult("Indique items o montoMinor (uno de los dos).", [nameof(Items), nameof(MontoMinor)]);
        foreach (var item in Items ?? [])
        {
            var results = new List<ValidationResult>();
            if (item is null || !Validator.TryValidateObject(item, new ValidationContext(item), results, validateAllProperties: true) ||
                decimal.Round(item.Cantidad!.Value, 3) != item.Cantidad)
            {
                yield return new ValidationResult("Ítem inválido.", [nameof(Items)]);
                yield break;
            }
        }
        if (EfectivoRecibidoMinor.HasValue && TipoPago != "efectivo")
            yield return new ValidationResult("efectivoRecibidoMinor solo aplica a ventas en efectivo.", [nameof(EfectivoRecibidoMinor)]);
        if (ComprobanteUrl is not null && TipoPago is not ("nequi" or "daviplata" or "transferencia"))
            yield return new ValidationResult("El comprobante solo aplica a Nequi, Daviplata o transferencia.", [nameof(ComprobanteUrl)]);
        if (ComprobanteUrl is not null &&
            !(Uri.TryCreate(ComprobanteUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo)))
            yield return new ValidationResult("El comprobante debe ser una URL https.", [nameof(ComprobanteUrl)]);
    }

    public SaleCommand ToCommand(string idempotencyKey) => new(
        SaleApiValues.Methods[TipoPago], (Items ?? []).Select(i => new SaleItemCommand(i.ProductoId, i.Cantidad!.Value)).ToList(),
        MontoMinor, DescuentoMinor, PropinaMinor, EfectivoRecibidoMinor, ComprobanteUrl, idempotencyKey);
}

public sealed record VentaItemRequest
{
    [Required, RegularExpression("^[A-Za-z0-9_-]{1,64}$")] public string ProductoId { get; init; } = default!;
    /// <summary>Hasta 3 decimales (productos por peso).</summary>
    [Required, Range(typeof(decimal), "0.001", "10000", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)]
    public decimal? Cantidad { get; init; }
}

public sealed record TotalesResponse(long SubtotalMinor, long DescuentoMinor, long ImpuestosMinor, long PropinaMinor, long TotalMinor, string Moneda)
{
    public static TotalesResponse From(SaleTotals t) =>
        new(t.SubtotalMinor, t.DiscountMinor, t.TaxMinor, t.TipMinor, t.TotalMinor, ParametrizacionResponse.Currency);
}

/// <param name="Payload">Cadena EMVCo del QR Bre-B: la app la convierte en imagen.</param>
public sealed record QrResponse(string Payload, DateTime ExpiraEn);

public sealed record VentaResponse(
    string Id, string Codigo, string Estado, string TipoPago, TotalesResponse Totales, QrResponse? Qr, long? CambioMinor,
    string? ClienteId = null, string? ClienteNombre = null)
{
    public static VentaResponse From(SaleResult r, string? clienteId = null, string? clienteNombre = null) =>
        new(r.SaleId, r.Code, SaleApiValues.Status(r.Status), SaleApiValues.Method(r.Method),
            TotalesResponse.From(r.Totals), r.Qr is { } qr ? new QrResponse(qr.Payload, qr.ExpiresAt) : null, r.ChangeMinor,
            clienteId, clienteNombre);
}

public sealed record VentaEstadoResponse(string Id, string Codigo, string Estado, string? TipoPago, long? TotalMinor, QrResponse? Qr, DateTime? ActualizadoEn)
{
    /// <summary>El QR solo se devuelve mientras la venta espera el pago.</summary>
    public static VentaEstadoResponse From(SaleState s) => new(s.SaleId, s.Code, SaleApiValues.Status(s.Status),
        s.Method is { } m ? SaleApiValues.Method(m) : null, s.TotalMinor,
        s.Status == SaleStatus.Pending && s.Qr is { } qr ? new QrResponse(qr.Payload, qr.ExpiresAt) : null, s.UpdatedAt);
}

/// <param name="Estado">null si SuiteCRM tiene un estado que el gateway no conoce.</param>
/// <param name="Origen">online, offline_contingencia… (origen_registro_c).</param>
/// <param name="Items">Solo en el detalle (GET /api/v1/ventas/{id}).</param>
public sealed record VentaDetalleResponse(
    string Id, string Codigo, string? Estado, string? TipoPago, TotalesResponse Totales, bool Facturada, string? Origen, DateTime? Fecha,
    QrResponse? Qr, DateTime? ActualizadoEn, IReadOnlyList<VentaLineaResponse>? Items,
    string? ClienteId = null, string? ClienteNombre = null)
{
    /// <summary>El QR solo se devuelve mientras la venta espera el pago.</summary>
    public static VentaDetalleResponse From(SaleSummary s, IReadOnlyList<SaleLine>? lines = null) => new(
        s.SaleId, s.Code, s.Status is { } status ? SaleApiValues.Status(status) : null, s.Method is { } m ? SaleApiValues.Method(m) : null,
        TotalesResponse.From(s.Totals), s.Invoiced, s.Origin, s.SoldAt,
        s.Status == SaleStatus.Pending && s.Qr is { } qr ? new QrResponse(qr.Payload, qr.ExpiresAt) : null, s.UpdatedAt,
        lines?.Select(VentaLineaResponse.From).ToList(), s.ClienteId, s.ClienteNombre);
}

public sealed record VentaLineaResponse(string? ProductoId, string Descripcion, decimal Cantidad, long PrecioUnitarioMinor, decimal PorcentajeIva, long SubtotalMinor)
{
    public static VentaLineaResponse From(SaleLine l) => new(l.ProductId, l.Description, l.Quantity, l.UnitPriceMinor, l.TaxPercentage, l.SubtotalMinor);
}

public sealed record VentasPaginaResponse(IReadOnlyList<VentaDetalleResponse> Items, int Pagina, bool HaySiguiente, int TotalPaginas);

/// <summary>
/// PATCH /api/v1/ventas/{id}: solo el código (name) y el estado de pago. Una venta QR Bre-B no pasa a "pagado" por aquí:
/// la confirma la pasarela. Montos, medio de pago y facturada no se editan (un campo desconocido responde 400).
/// </summary>
public sealed record VentaPatchRequest : IValidatableObject
{
    [StringLength(150, MinimumLength = 3), RegularExpression(ProductoRequest.DisplayText)] public string? Codigo { get; init; }
    [RegularExpression("^(pendiente|pagado|fallido|expirado|anulado)$")] public string? Estado { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Codigo is null && Estado is null)
            yield return new ValidationResult("Indique codigo, estado o ambos.", [nameof(Codigo), nameof(Estado)]);
    }

    public SaleChanges ToChanges() => new(Codigo?.Trim(), Estado is null ? null : SaleApiValues.Statuses[Estado]);
}
