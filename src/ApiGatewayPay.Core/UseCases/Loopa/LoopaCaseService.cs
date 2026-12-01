using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Core.UseCases.Loopa;

/// <summary>
/// Soporte al comercio (documento técnico §6: GET / POST /api/v1/casos). Cada usuario ve todos los casos de su comercio;
/// el seguimiento es el estado y la resolución que escribe el equipo de Loopa en SuiteCRM.
/// </summary>
public sealed class LoopaCaseService(ILoopaCaseGateway cases)
{
    public Task<SupportCasePage> ListAsync(LoopaContext context, int page, int pageSize, CancellationToken ct) =>
        cases.ListAsync(context, page, pageSize, ct);

    public Task<SupportCase> CreateAsync(LoopaContext context, SupportCaseDraft draft, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(draft.Subject) || string.IsNullOrWhiteSpace(draft.Description))
            throw AppException.Validation("invalid_case", "El caso necesita asunto y descripción.");
        return cases.CreateAsync(context, draft with { Subject = draft.Subject.Trim(), Description = draft.Description.Trim() }, ct);
    }
}
