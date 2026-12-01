namespace ApiGatewayPay.Core.Domain.Loopa;

/// <summary>Prioridad del caso (priority: P1, P2, P3).</summary>
public enum CasePriority
{
    High,
    Medium,
    Low,
}

/// <summary>Estado del caso (status de Cases).</summary>
public enum CaseStatus
{
    New,
    Assigned,
    PendingInput,
    Closed,
    Rejected,
    Duplicate,
}

/// <summary>Caso de soporte nuevo, creado por un usuario del comercio.</summary>
public sealed record SupportCaseDraft(string Subject, string Description, CasePriority Priority);

/// <summary>Caso de soporte (Cases) del comercio; la resolución la escribe el equipo de Loopa.</summary>
/// <param name="Number">case_number: consecutivo que asigna SuiteCRM.</param>
public sealed record SupportCase(
    string Id, string? Number, string Subject, string? Description, CaseStatus? Status, CasePriority? Priority, string? Resolution,
    DateTime? CreatedAt, DateTime? UpdatedAt)
{
    /// <summary>Nuevo, asignado o esperando información del comercio.</summary>
    public bool? IsOpen => Status switch
    {
        CaseStatus.New or CaseStatus.Assigned or CaseStatus.PendingInput => true,
        null => null,
        _ => false,
    };
}

public sealed record SupportCasePage(IReadOnlyList<SupportCase> Items, int Page, bool HasNext, int? TotalPages);
