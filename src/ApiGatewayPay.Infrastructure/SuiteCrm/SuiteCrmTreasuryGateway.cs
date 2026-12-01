using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Tesorería en LP_Pagos con el token del usuario, siempre filtrada por account_id_c del comercio del contexto
/// (documento técnico §4.2.4). Montos en pesos (decimal) hacia SuiteCRM y en centavos hacia el núcleo.
/// </summary>
public sealed class SuiteCrmTreasuryGateway(SuiteCrmClientFactory clients, ILoopaSessionStore sessions) : ILoopaTreasuryGateway
{
    private const string CommerceField = "account_id_c";
    private const string DateField = "fecha_movimiento_c";

    public async Task<TreasuryPage> ListAsync(LoopaContext context, TreasuryFilter filter, int page, int pageSize, CancellationToken ct)
    {
        var query = new SuiteCrmQuery().Where(CommerceField, SuiteCrmOperator.Eq, context.CommerceId);
        if (filter.Type is { } type) query.Where("tipo_registro_c", SuiteCrmOperator.Eq, SuiteCrmTreasuryKeys.Type(type));
        // La sintaxis de filtros admite un operador por campo: "desde" se filtra en SuiteCRM y "hasta" aquí.
        if (filter.From is { } from) query.Where(DateField, SuiteCrmOperator.Gte, DateTime.SpecifyKind(from, DateTimeKind.Utc));
        var result = await Client(context).ListAsync(LoopaModule.Pagos, query.Page(page, pageSize), ct);
        var items = result.Items.Select(Map)
            .Where(m => (filter.From is null || m.Date >= filter.From) && (filter.To is null || m.Date < filter.To))
            .ToList();
        return new TreasuryPage(items, result.PageNumber, result.HasNext, result.TotalPages);
    }

    public async Task<TreasuryMovement?> FindByReferenceAsync(LoopaContext context, string reference, CancellationToken ct)
    {
        var query = new SuiteCrmQuery()
            .Where("name", SuiteCrmOperator.Eq, reference)
            .Where(CommerceField, SuiteCrmOperator.Eq, context.CommerceId)
            .Page(1, 2);
        var found = (await Client(context).ListAsync(LoopaModule.Pagos, query, ct)).Items;
        return found.Count > 0 ? Map(found[0]) : null;
    }

    public async Task<TreasuryMovement> CreateAsync(LoopaContext context, TreasuryMovementDraft d, CancellationToken ct)
    {
        var status = d.Type == TreasuryType.GatewayTransfer ? ReconciliationStatus.Dispersed : ReconciliationStatus.Confirmed;
        var record = await Client(context).CreateAsync(LoopaModule.Pagos, new Dictionary<string, object?>
        {
            ["name"] = d.Reference,
            [CommerceField] = context.CommerceId,
            ["tipo_registro_c"] = SuiteCrmTreasuryKeys.Type(d.Type),
            ["medio_pago_c"] = SuiteCrmSaleKeys.IncomeMethod(d.Method),
            ["monto_bruto_c"] = d.GrossMinor / 100m,
            ["comision_pasarela_c"] = d.FeeMinor / 100m,
            ["monto_neto_c"] = (d.GrossMinor - d.FeeMinor) / 100m,
            ["referencia_externa_c"] = d.ExternalReference,
            ["estado_conciliacion_c"] = SuiteCrmTreasuryKeys.Status(status),
            [DateField] = DateTime.SpecifyKind(d.Date, DateTimeKind.Utc),
            ["observaciones_c"] = d.Notes,
        }, ct);
        return Map(record);
    }

    private static TreasuryMovement Map(SuiteCrmRecord r) => new(
        r.Id, r.GetString("name") ?? "", SuiteCrmTreasuryKeys.ReadType(r.GetKey("tipo_registro_c")), SuiteCrmSaleKeys.ReadMethod(r.GetKey("medio_pago_c")),
        r.GetMinorUnits("monto_bruto_c"), r.GetMinorUnits("comision_pasarela_c"), r.GetMinorUnits("monto_neto_c"), r.GetString("referencia_externa_c"),
        SuiteCrmTreasuryKeys.ReadStatus(r.GetKey("estado_conciliacion_c")), r.GetDateTime(DateField), r.GetString("observaciones_c"), r.GetString("venta_id_c"));

    private ISuiteCrmClient Client(LoopaContext context) => clients.For(context, sessions);
}
