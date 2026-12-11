using System.ComponentModel.DataAnnotations;
using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Api.Contracts;

/// <summary>
/// POST /api/v1/ventas/{id}/facturar-electronica: datos fiscales del adquiriente (documento técnico §5.3). Identificación,
/// correo y régimen son obligatorios; con NIT, el dígito de verificación se valida contra el algoritmo de la DIAN.
/// </summary>
public sealed record FacturaRequest : IValidatableObject
{
    private static readonly IReadOnlyDictionary<string, TaxRegime> Regimes = new Dictionary<string, TaxRegime>
    {
        ["no_responsable_iva"] = TaxRegime.NotVatResponsible,
        ["responsable_iva"] = TaxRegime.VatResponsible,
        ["regimen_simple"] = TaxRegime.SimpleRegime,
        ["gran_contribuyente"] = TaxRegime.LargeTaxpayer,
    };

    [Required, RegularExpression("^(NIT|CC|CE|PEP|PPT)$")] public string TipoIdentificacion { get; init; } = default!;
    /// <summary>Sin puntos ni dígito de verificación.</summary>
    [Required, RegularExpression("^[0-9A-Za-z]{3,20}$")] public string NumeroIdentificacion { get; init; } = default!;
    [RegularExpression("^[0-9]$")] public string? DigitoVerificacion { get; init; }
    /// <summary>Razón social (NIT) o nombre completo.</summary>
    [Required, StringLength(200, MinimumLength = 2), RegularExpression(ProductoRequest.DisplayText)] public string Nombre { get; init; } = default!;
    [Required, EmailAddress, StringLength(254)] public string Correo { get; init; } = default!;
    [Required, RegularExpression("^(no_responsable_iva|responsable_iva|regimen_simple|gran_contribuyente)$")] public string Regimen { get; init; } = default!;
    [RegularExpression(@"^\+?[0-9]{7,15}$")] public string? Telefono { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (TipoIdentificacion == "NIT" && DigitoVerificacion is null)
            yield return new ValidationResult("Con NIT el dígito de verificación es obligatorio.", [nameof(DigitoVerificacion)]);
        if (TipoIdentificacion == "NIT" && NumeroIdentificacion is { } nit && !nit.All(char.IsAsciiDigit))
            yield return new ValidationResult("El NIT solo lleva dígitos.", [nameof(NumeroIdentificacion)]);
    }

    public InvoiceCustomer ToCustomer() => new(Enum.Parse<IdentificationType>(TipoIdentificacion, ignoreCase: true), NumeroIdentificacion,
        TipoIdentificacion == "NIT" ? DigitoVerificacion : null, Nombre.Trim(), Correo.Trim(), Regimes[Regimen], Telefono);
}

/// <param name="Numero">Número oficial (prefijo-consecutivo), p. ej. FE-1024.</param>
/// <param name="Estado">procesando | aceptada | rechazada | pendiente_envio | nota_credito</param>
public sealed record FacturaResponse(
    string Id, string Numero, string? Prefijo, long? Consecutivo, string? Estado, string? Cufe, string? PdfUrl, string? XmlUrl,
    long? SubtotalMinor, long? ImpuestosMinor, long? TotalMinor, string Moneda)
{
    public static FacturaResponse From(InvoiceRecord r) => new(r.Id, r.FullNumber, r.Prefix, r.Number, r.Status switch
    {
        InvoiceStatus.PendingSubmission => "pendiente_envio",
        InvoiceStatus.Processing => "procesando",
        InvoiceStatus.Accepted => "aceptada",
        InvoiceStatus.Rejected => "rechazada",
        InvoiceStatus.CreditNoteApplied => "nota_credito",
        _ => null,
    }, r.Cufe, r.PdfUrl, r.XmlUrl, r.SubtotalMinor, r.TaxMinor, r.TotalMinor, ParametrizacionResponse.Currency);
}
