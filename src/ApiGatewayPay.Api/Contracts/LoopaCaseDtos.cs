using System.ComponentModel.DataAnnotations;
using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Api.Contracts;

/// <summary>
/// POST /api/v1/casos. El equipo de Loopa lee los casos en SuiteCRM: el texto no admite &lt; ni &gt; ni caracteres de
/// control (la descripción sí admite saltos de línea y tabuladores).
/// </summary>
public sealed record CasoRequest
{
    private const string MultilineText = @"^(?:[^\p{C}<>]|[\r\n\t])+$";

    [Required, StringLength(255, MinimumLength = 3), RegularExpression(ProductoRequest.DisplayText)] public string Asunto { get; init; } = default!;
    [Required, StringLength(4000, MinimumLength = 3), RegularExpression(MultilineText)] public string Descripcion { get; init; } = default!;
    /// <summary>alta | media | baja (por defecto media).</summary>
    [RegularExpression("^(alta|media|baja)$")] public string? Prioridad { get; init; }

    public SupportCaseDraft ToDraft() => new(Asunto, Descripcion, Prioridad switch
    {
        "alta" => CasePriority.High,
        "baja" => CasePriority.Low,
        _ => CasePriority.Medium,
    });
}

/// <param name="Numero">Número del caso en SuiteCRM (case_number).</param>
/// <param name="Estado">nuevo | asignado | pendiente_informacion | cerrado | rechazado | duplicado</param>
/// <param name="Resolucion">Respuesta del equipo de Loopa.</param>
public sealed record CasoResponse(
    string Id, string? Numero, string Asunto, string? Descripcion, string? Estado, bool? Abierto, string? Prioridad, string? Resolucion,
    DateTime? CreadoEn, DateTime? ActualizadoEn)
{
    public static CasoResponse From(SupportCase c) => new(c.Id, c.Number, c.Subject, c.Description, c.Status switch
    {
        CaseStatus.New => "nuevo",
        CaseStatus.Assigned => "asignado",
        CaseStatus.PendingInput => "pendiente_informacion",
        CaseStatus.Closed => "cerrado",
        CaseStatus.Rejected => "rechazado",
        CaseStatus.Duplicate => "duplicado",
        _ => null,
    }, c.IsOpen, c.Priority switch
    {
        CasePriority.High => "alta",
        CasePriority.Medium => "media",
        CasePriority.Low => "baja",
        _ => null,
    }, c.Resolution, c.CreatedAt, c.UpdatedAt);
}

public sealed record CasosResponse(IReadOnlyList<CasoResponse> Items, int Pagina, bool HaySiguiente, int? TotalPaginas);
