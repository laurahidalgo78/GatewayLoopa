using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using ApiGatewayPay.Core.UseCases.Loopa;

namespace ApiGatewayPay.Api.Contracts;

/// <summary>
/// POST /api/v1/sync/offline-batch: ventas hechas sin conexión (documento técnico §5.4 paso 7). Cada venta se valida por
/// separado: una mal formada se rechaza sola y no impide sincronizar las demás. Montos en centavos de COP.
/// </summary>
public sealed record OfflineBatchRequest
{
    [Required, MinLength(1), MaxLength(100)] public IReadOnlyList<VentaOfflineRequest?>? Ventas { get; init; }
}

/// <summary>Venta offline con los precios e IVA del paquete offline que usó el dispositivo.</summary>
public sealed partial record VentaOfflineRequest : IValidatableObject
{
    /// <summary>UUIDv4 generado en el dispositivo (uuid_offline_c): clave de idempotencia de la venta.</summary>
    [Required, RegularExpression(UuidV4)] public string UuidOffline { get; init; } = default!;
    /// <summary>Fecha y hora de la venta en el dispositivo, ISO 8601 con zona horaria.</summary>
    [Required] public DateTimeOffset? FechaCreacionDispositivo { get; init; }
    /// <summary>El QR de Openpay (qr_breb) requiere conexión: no existe offline.</summary>
    [Required, RegularExpression("^(efectivo|nequi|daviplata|transferencia)$")] public string TipoPago { get; init; } = default!;
    [MaxLength(100)] public IReadOnlyList<VentaOfflineItemRequest?>? Items { get; init; }
    [Range(1, 99_999_999_999_999)] public long? MontoMinor { get; init; }
    [Range(0, 99_999_999_999_999)] public long DescuentoMinor { get; init; }
    [Range(0, 99_999_999_999_999)] public long PropinaMinor { get; init; }
    /// <summary>Monto efectivamente cobrado (el del QR local o el recibido en efectivo).</summary>
    [Required, Range(1, 99_999_999_999_999)] public long? MontoCobradoMinor { get; init; }
    /// <summary>Cobrada con QR local de monto y destino bloqueados.</summary>
    public bool QrBloqueado { get; init; }
    /// <summary>Foto del comprobante (Nequi, Daviplata, transferencia), ya almacenada.</summary>
    [StringLength(2048)] public string? ComprobanteUrl { get; init; }

    private const string UuidV4 = "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-4[0-9a-fA-F]{3}-[89abAB][0-9a-fA-F]{3}-[0-9a-fA-F]{12}$";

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
        if (QrBloqueado && TipoPago == "efectivo")
            yield return new ValidationResult("Un cobro en efectivo no lleva QR.", [nameof(QrBloqueado)]);
        if (ComprobanteUrl is not null && TipoPago == "efectivo")
            yield return new ValidationResult("El comprobante solo aplica a Nequi, Daviplata o transferencia.", [nameof(ComprobanteUrl)]);
        if (ComprobanteUrl is not null &&
            !(Uri.TryCreate(ComprobanteUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo)))
            yield return new ValidationResult("El comprobante debe ser una URL https.", [nameof(ComprobanteUrl)]);
    }

    /// <returns>El comando, o null con los campos inválidos (sin repetir los valores recibidos).</returns>
    public static (OfflineSaleCommand? Command, string? Uuid, IReadOnlyList<string> InvalidFields) Parse(VentaOfflineRequest? item)
    {
        if (item is null) return (null, null, ["venta"]);
        var results = new List<ValidationResult>();
        var uuid = item.UuidOffline is { } u && UuidPattern().IsMatch(u) ? u.ToLowerInvariant() : null;
        if (!Validator.TryValidateObject(item, new ValidationContext(item), results, validateAllProperties: true))
            return (null, uuid, results.SelectMany(r => r.MemberNames).Select(m => char.ToLowerInvariant(m[0]) + m[1..]).Distinct().ToList());

        var command = new OfflineSaleCommand(uuid!, item.FechaCreacionDispositivo!.Value.UtcDateTime, SaleApiValues.Methods[item.TipoPago],
            (item.Items ?? []).Select(i => new OfflineSaleItemCommand(i!.ProductoId, i.Descripcion?.Trim(), i.Cantidad!.Value, i.PrecioUnitarioMinor!.Value,
                i.PorcentajeIva)).ToList(),
            item.MontoMinor, item.DescuentoMinor, item.PropinaMinor, item.MontoCobradoMinor!.Value, item.QrBloqueado, item.ComprobanteUrl);
        return (command, uuid, []);
    }

    [GeneratedRegex(UuidV4)]
    private static partial Regex UuidPattern();
}

public sealed record VentaOfflineItemRequest
{
    [Required, RegularExpression("^[A-Za-z0-9_-]{1,64}$")] public string ProductoId { get; init; } = default!;
    /// <summary>Nombre que vio el cajero; se usa si el producto ya no está en el catálogo.</summary>
    [StringLength(255, MinimumLength = 1), RegularExpression(ProductoRequest.DisplayText)] public string? Descripcion { get; init; }
    /// <summary>Hasta 3 decimales (productos por peso).</summary>
    [Required, Range(typeof(decimal), "0.001", "10000", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)]
    public decimal? Cantidad { get; init; }
    [Required, Range(0, 99_999_999_999_999)] public long? PrecioUnitarioMinor { get; init; }
    [Range(typeof(decimal), "0", "100", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)]
    public decimal PorcentajeIva { get; init; }
}

/// <param name="Indice">Posición de la venta en el lote.</param>
/// <param name="Estado">
/// sincronizada | conflicto (registrada para revisión) | duplicada (ya estaba) → se quitan de la cola;
/// rechazada → no reenviar igual; reintentar → reenviar en el próximo lote.
/// </param>
public sealed record VentaSyncResponse(int Indice, string? UuidOffline, string Estado, string? VentaId, string? Codigo, IReadOnlyList<string> Motivos)
{
    public static VentaSyncResponse From(int index, OfflineSyncResult r) => new(index, r.Uuid, r.Outcome switch
    {
        OfflineSyncOutcome.Synced => "sincronizada",
        OfflineSyncOutcome.Conflict => "conflicto",
        OfflineSyncOutcome.Duplicate => "duplicada",
        OfflineSyncOutcome.Rejected => "rechazada",
        _ => "reintentar",
    }, r.SaleId, r.Code, r.Reasons);

    public static VentaSyncResponse Invalid(int index, string? uuid, IReadOnlyList<string> fields) =>
        new(index, uuid, "rechazada", null, null, ["invalid_sale", .. fields.Select(f => "campo:" + f)]);
}

public sealed record OfflineBatchResponse(
    IReadOnlyList<VentaSyncResponse> Resultados, int Sincronizadas, int Conflictos, int Duplicadas, int Rechazadas, int Reintentar)
{
    public static OfflineBatchResponse From(IReadOnlyList<VentaSyncResponse> r)
    {
        int Count(string estado) => r.Count(x => x.Estado == estado);
        return new(r, Count("sincronizada"), Count("conflicto"), Count("duplicada"), Count("rechazada"), Count("reintentar"));
    }
}
