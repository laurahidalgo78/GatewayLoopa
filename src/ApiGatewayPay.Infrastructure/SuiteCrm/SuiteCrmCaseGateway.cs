using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Casos de soporte en Cases (módulo nativo) con el token del usuario. El comercio va en account_id, el campo de la
/// relación nativa Accounts → Cases (por confirmar en la prueba de humo; los módulos de Loopa usan account_id_c).
/// </summary>
public sealed class SuiteCrmCaseGateway(SuiteCrmClientFactory clients, ILoopaSessionStore sessions) : ILoopaCaseGateway
{
    private const string CommerceField = "account_id";

    public async Task<SupportCasePage> ListAsync(LoopaContext context, int page, int pageSize, CancellationToken ct)
    {
        var query = new SuiteCrmQuery()
            .Where(CommerceField, SuiteCrmOperator.Eq, context.CommerceId)
            .OrderBy("date_entered", descending: true)
            .Page(page, pageSize);
        var result = await Client(context).ListAsync(LoopaModule.Casos, query, ct);
        return new SupportCasePage(result.Items.Select(ToCase).ToList(), result.PageNumber, result.HasNext, result.TotalPages);
    }

    public async Task<SupportCase> CreateAsync(LoopaContext context, SupportCaseDraft draft, CancellationToken ct) =>
        ToCase(await Client(context).CreateAsync(LoopaModule.Casos, new Dictionary<string, object?>
        {
            ["name"] = draft.Subject,
            ["description"] = draft.Description,
            ["priority"] = SuiteCrmCaseKeys.Priority(draft.Priority),
            ["status"] = SuiteCrmCaseKeys.NewStatus,
            [CommerceField] = context.CommerceId,
        }, ct));

    private static SupportCase ToCase(SuiteCrmRecord r) => new(r.Id, r.GetString("case_number"), r.GetString("name") ?? "",
        r.GetString("description"), SuiteCrmCaseKeys.ReadStatus(r.GetKey("status")), SuiteCrmCaseKeys.ReadPriority(r.GetKey("priority")),
        r.GetString("resolution"), r.GetDateTime("date_entered"), r.GetDateTime("date_modified"));

    private ISuiteCrmClient Client(LoopaContext context) => clients.For(context, sessions);
}

/// <summary>
/// Claves de Cases. Del contrato: New y P1/P2/P3. Los demás estados aceptan las dos variantes de SuiteCRM: la clásica
/// (Assigned, Closed...) y la de AOP (Open_Assigned, Closed_Closed...).
/// </summary>
internal static class SuiteCrmCaseKeys
{
    public const string NewStatus = "New";

    public static string Priority(CasePriority priority) => priority switch
    {
        CasePriority.High => "P1",
        CasePriority.Medium => "P2",
        CasePriority.Low => "P3",
        _ => throw new ArgumentOutOfRangeException(nameof(priority)),
    };

    /// <summary>Lee claves normalizadas (SuiteCrmValues.NormalizeKey).</summary>
    public static CasePriority? ReadPriority(string? key) => key switch
    {
        "p1" => CasePriority.High,
        "p2" => CasePriority.Medium,
        "p3" => CasePriority.Low,
        _ => null,
    };

    public static CaseStatus? ReadStatus(string? key) => key switch
    {
        "new" or "open_new" => CaseStatus.New,
        "assigned" or "open_assigned" => CaseStatus.Assigned,
        "pending_input" or "open_pending_input" => CaseStatus.PendingInput,
        "closed" or "closed_closed" => CaseStatus.Closed,
        "rejected" or "closed_rejected" => CaseStatus.Rejected,
        "duplicate" or "closed_duplicate" => CaseStatus.Duplicate,
        _ => null,
    };
}
