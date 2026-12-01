using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Core.Ports.Loopa;

/// <summary>Casos de soporte del comercio en el backend (documento técnico §4.2 punto 10).</summary>
public interface ILoopaCaseGateway
{
    /// <summary>Casos del comercio, los más recientes primero.</summary>
    Task<SupportCasePage> ListAsync(LoopaContext context, int page, int pageSize, CancellationToken ct);

    /// <summary>Crea el caso en estado nuevo, asociado al comercio del contexto.</summary>
    Task<SupportCase> CreateAsync(LoopaContext context, SupportCaseDraft draft, CancellationToken ct);
}
