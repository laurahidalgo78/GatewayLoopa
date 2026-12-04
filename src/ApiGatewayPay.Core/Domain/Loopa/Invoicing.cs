using ApiGatewayPay.Core.Common;

namespace ApiGatewayPay.Core.Domain.Loopa;

public enum IdentificationType
{
    Nit,
    Cc,
    Ce,
    Pep,
    Ppt,
}

public enum TaxRegime
{
    NotVatResponsible,
    VatResponsible,
    SimpleRegime,
    LargeTaxpayer,
}

/// <summary>Adquiriente de la factura (Contacts): NIT/CC, DV, nombre o razón social, correo y régimen (documento técnico §5.3).</summary>
public sealed record InvoiceCustomer(
    IdentificationType IdType, string IdNumber, string? CheckDigit, string Name, string Email, TaxRegime Regime, string? Phone)
{
    /// <summary>Validación obligatoria antes de facturar (documento técnico §4.2.5): un NIT exige su dígito de verificación correcto.</summary>
    public void EnsureValid()
    {
        if (IdType != IdentificationType.Nit) return;
        if (CheckDigit is null || Nit.CheckDigit(IdNumber) != CheckDigit)
            throw AppException.Validation("invalid_check_digit", "El dígito de verificación no corresponde al NIT.");
    }
}

/// <summary>Estado ante la DIAN (estado_dian_c).</summary>
public enum InvoiceStatus
{
    PendingSubmission,
    Processing,
    Accepted,
    Rejected,
    CreditNoteApplied,
}

/// <summary>Resolución de facturación vigente del comercio (parametrización §4.2.2).</summary>
public sealed record InvoiceResolution(string Prefix, string ResolutionNumber, long RangeStart, long RangeEnd, DateOnly ValidUntil);

/// <summary>Venta con lo necesario para facturarla.</summary>
public sealed record SaleDetails(string SaleId, string Code, SaleStatus Status, bool Invoiced, SaleTotals Totals);

/// <summary>Factura electrónica a emitir ante el proveedor tecnológico.</summary>
public sealed record ElectronicInvoice(
    string CommerceId, string SaleCode, InvoiceResolution Resolution, long Number, InvoiceCustomer Customer, SaleTotals Totals,
    IReadOnlyList<SaleLine> Lines, DateTime IssuedAt)
{
    /// <summary>Número oficial (name), p. ej. FE-1024.</summary>
    public string FullNumber => $"{Resolution.Prefix}-{Number}";
}

/// <summary>Respuesta del proveedor tecnológico.</summary>
/// <param name="Messages">Mensajes de validación de la DIAN (en un rechazo, el motivo).</param>
public sealed record InvoiceSubmission(
    InvoiceStatus Status, string? Cufe, string? XmlUrl, string? PdfUrl, string? ProviderTransactionId, IReadOnlyList<string> Messages, string RawResponse);

/// <summary>Aviso del proveedor de facturación ya verificado (firma, timestamp y nonce).</summary>
/// <param name="EventId">Identificador de deduplicación: tipo de evento + id de transacción.</param>
/// <param name="TransactionId">Id de transacción que el proveedor devolvió al recibir la factura (proveedor_tx_id_c).</param>
public sealed record InvoiceNotification(string EventId, string EventType, string Nonce, string TransactionId);

/// <summary>Factura encontrada por el id de transacción del proveedor, con su comercio y su venta.</summary>
public sealed record InvoiceReference(string InvoiceId, string CommerceId, string SaleId, string FullNumber);

/// <summary>Registro de LP_FacturacionElectronica.</summary>
public sealed record InvoiceRecord(
    string Id, string FullNumber, string? Prefix, long? Number, InvoiceStatus? Status, string? Cufe, string? PdfUrl, string? XmlUrl,
    long? SubtotalMinor, long? TaxMinor, long? TotalMinor);

/// <summary>Dígito de verificación del NIT (algoritmo de la DIAN, módulo 11 con pesos primos).</summary>
public static class Nit
{
    private static readonly int[] Weights = [3, 7, 13, 17, 19, 23, 29, 37, 41, 43, 47, 53, 59, 67, 71];

    public static string CheckDigit(string nit)
    {
        if (nit.Length is 0 or > 15 || !nit.All(char.IsAsciiDigit))
            throw AppException.Validation("invalid_nit", "El NIT debe tener solo dígitos (sin dígito de verificación).");
        var sum = 0;
        for (var i = 0; i < nit.Length; i++) sum += (nit[nit.Length - 1 - i] - '0') * Weights[i];
        var remainder = sum % 11;
        return (remainder > 1 ? 11 - remainder : remainder).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
