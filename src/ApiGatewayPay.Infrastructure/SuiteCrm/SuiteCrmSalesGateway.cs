using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Ventas en SuiteCRM con el token del usuario: LP_Ventas, LP_VentaItems (relación lp_lp_ventas_lp_lp_ventaitems) y el
/// Ingreso en LP_Pagos (lp_lp_ventas_lp_lp_pagos). LP_Ventas y LP_Pagos no tienen account_id_c en la instancia: el comercio
/// de una venta es el de la relación accounts_lp_lp_ventas_1, y toda lectura o edición lo verifica antes (fail-closed: una
/// venta sin vínculo o con más de un comercio no es de nadie). Montos en pesos (decimal), fechas en UTC. Claves del contrato:
/// Online y Sincronizado; Offline_Contingencia y Conflicto_Revision siguen la misma convención (por confirmar).
/// </summary>
public sealed class SuiteCrmSalesGateway(SuiteCrmClientFactory clients, ILoopaSessionStore sessions) : ILoopaSalesGateway
{
    private const string KeyField = "uuid_offline_c";

    /// <summary>Lecturas en paralelo al cargar las ventas de un comercio cuando la relación solo trae sus ids.</summary>
    private const int ParallelReads = 4;

    public async Task<string?> FindSaleIdAsync(LoopaContext context, string idempotencyKey, CancellationToken ct)
    {
        var client = Client(context);
        var query = new SuiteCrmQuery().Where(KeyField, SuiteCrmOperator.Eq, idempotencyKey).Page(1, 5);
        foreach (var sale in (await client.ListAsync(LoopaModule.Ventas, query, ct)).Items)
        {
            var owners = await client.ListRelatedInverseAsync(LoopaRelationship.ComercioVentas, sale.Id, ct);
            if (owners.All(o => o.Id == context.CommerceId)) return sale.Id; // del comercio, o aún sin vincular
        }
        return null;
    }

    public async Task<IReadOnlyList<SaleSummary>> ListAllAsync(LoopaContext context, CancellationToken ct)
    {
        var client = Client(context);
        var related = await client.ListRelatedAsync(LoopaRelationship.ComercioVentas, context.CommerceId, ct);
        // Según la versión, la relación trae la venta completa o solo su identificador.
        if (related.All(r => r.Attributes.ContainsKey("estado_pago_c"))) return related.Select(ToSummary).ToList();

        var loaded = new SuiteCrmRecord?[related.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, related.Count), new ParallelOptions { MaxDegreeOfParallelism = ParallelReads, CancellationToken = ct },
            async (i, token) => loaded[i] = await client.GetAsync(LoopaModule.Ventas, related[i].Id, token));
        return loaded.OfType<SuiteCrmRecord>().Select(ToSummary).ToList();
    }

    public async Task<SaleSummary?> GetAsync(LoopaContext context, string saleId, CancellationToken ct) =>
        await GetOwnedAsync(context, saleId, ct) is { } r ? ToSummary(r) : null;

    public Task UpdateAsync(LoopaContext context, string saleId, SaleChanges changes, CancellationToken ct)
    {
        var attributes = new Dictionary<string, object?>();
        if (changes.Code is { } code) attributes["name"] = code;
        if (changes.Status is { } status) attributes["estado_pago_c"] = SuiteCrmSaleKeys.Status(status);
        return attributes.Count == 0 ? Task.CompletedTask : Client(context).UpdateAsync(LoopaModule.Ventas, saleId, attributes, ct);
    }

    public Task<bool> DeleteAsync(LoopaContext context, string saleId, CancellationToken ct) =>
        Client(context).DeleteAsync(LoopaModule.Ventas, saleId, ct);

    public async Task<string> CreateSaleAsync(LoopaContext context, SaleDraft draft, CancellationToken ct)
    {
        var t = draft.Totals;
        var offline = draft.Offline;
        var attributes = new Dictionary<string, object?>
        {
            ["name"] = draft.Code,
            ["fecha_venta_c"] = draft.SoldAt,
            ["subtotal_c"] = Pesos(t.SubtotalMinor),
            ["descuento_c"] = Pesos(t.DiscountMinor),
            ["impuestos_c"] = Pesos(t.TaxMinor),
            ["propina_c"] = Pesos(t.TipMinor),
            ["valor_total_c"] = Pesos(t.TotalMinor),
            ["tipo_pago_c"] = SuiteCrmSaleKeys.PaymentType(draft.Method),
            ["estado_pago_c"] = SuiteCrmSaleKeys.Status(draft.Status),
            ["comprobante_manual_url_c"] = draft.ReceiptUrl,
            ["facturada_electronicamente_c"] = false,
            ["origen_registro_c"] = offline is null ? "Online" : "Offline_Contingencia",
            [KeyField] = draft.IdempotencyKey,
            ["qr_offline_bloqueado_c"] = offline?.QrLocked ?? false,
            ["estado_sincronizacion_c"] = offline is { Conflicts.Count: > 0 } ? "Conflicto_Revision" : "Sincronizado",
        };
        if (offline is not null) attributes["fecha_creacion_dispositivo_c"] = offline.DeviceCreatedAt;
        return (await Client(context).CreateAsync(LoopaModule.Ventas, attributes, ct)).Id;
    }

    /// <summary>Los ítems solo llevan los campos del contrato: la venta los vincula por lp_lp_ventas_lp_lp_ventaitems.</summary>
    public async Task AddLinesAsync(LoopaContext context, string saleId, SaleDraft draft, CancellationToken ct)
    {
        var client = Client(context);
        await client.LinkAsync(LoopaRelationship.ComercioVentas, context.CommerceId, saleId, ct);
        for (var i = 0; i < draft.Lines.Count; i++)
        {
            var line = draft.Lines[i];
            var attributes = new Dictionary<string, object?>
            {
                ["name"] = Truncate($"Línea {i + 1} - {line.Description}", 150),
                ["descripcion_item_c"] = Truncate(line.Description, 255),
                ["cantidad_c"] = line.Quantity,
                ["precio_unitario_c"] = Pesos(line.UnitPriceMinor),
                ["porcentaje_iva_c"] = line.TaxPercentage,
                ["subtotal_item_c"] = Pesos(line.SubtotalMinor),
            };
            if (ProductField is { } productField) attributes[productField] = line.ProductId;
            var item = await client.CreateAsync(LoopaModule.VentaItems, attributes, ct);
            await client.LinkAsync(LoopaRelationship.VentaItems, saleId, item.Id, ct);
        }
    }

    public async Task RecordIncomeAsync(LoopaContext context, string saleId, IncomeRecord income, CancellationToken ct)
    {
        var client = Client(context);
        var record = await client.CreateAsync(LoopaModule.Pagos, new Dictionary<string, object?>
        {
            ["name"] = $"ING-{income.SaleCode}",
            ["tipo_registro_c"] = SuiteCrmTreasuryKeys.Type(TreasuryType.Income),
            ["medio_pago_c"] = SuiteCrmSaleKeys.IncomeMethod(income.Method),
            ["monto_bruto_c"] = Pesos(income.GrossMinor),
            ["comision_pasarela_c"] = Pesos(income.FeeMinor),
            ["monto_neto_c"] = Pesos(income.GrossMinor - income.FeeMinor),
            ["referencia_externa_c"] = income.ExternalReference,
            ["estado_conciliacion_c"] = SuiteCrmTreasuryKeys.Status(income.Reconciliation),
            ["fecha_movimiento_c"] = income.Date,
            ["observaciones_c"] = income.Notes ?? $"Venta {income.SaleCode}",
        }, ct);
        await client.LinkAsync(LoopaRelationship.VentaPagos, saleId, record.Id, ct);
    }

    /// <summary>
    /// Por la referencia del pago (la transacción de la pasarela, única por cobro), no por el vínculo: un ingreso creado cuyo
    /// vínculo falló también cuenta. LP_Pagos no tiene venta_id_c en la instancia.
    /// </summary>
    public async Task<bool> HasIncomeAsync(LoopaContext context, string saleId, string externalReference, CancellationToken ct)
    {
        var query = new SuiteCrmQuery()
            .Where("referencia_externa_c", SuiteCrmOperator.Eq, externalReference)
            .Where("tipo_registro_c", SuiteCrmOperator.Eq, SuiteCrmTreasuryKeys.Type(TreasuryType.Income))
            .Page(1, 2);
        return (await Client(context).ListAsync(LoopaModule.Pagos, query, ct)).Items.Count > 0;
    }

    public Task MarkPaidAsync(LoopaContext context, string saleId, CancellationToken ct) =>
        Client(context).UpdateAsync(LoopaModule.Ventas, saleId,
            new Dictionary<string, object?> { ["estado_pago_c"] = SuiteCrmSaleKeys.Status(SaleStatus.Paid) }, ct);

    public async Task<IReadOnlyList<SaleLine>> GetLinesAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        var client = Client(context);
        var lines = new List<SaleLine>();
        foreach (var related in await client.ListRelatedAsync(LoopaRelationship.VentaItems, saleId, ct))
        {
            // Según la versión, la relación trae el ítem completo o solo su identificador.
            var item = related.Attributes.ContainsKey("cantidad_c") ? related : await client.GetAsync(LoopaModule.VentaItems, related.Id, ct);
            if (item?.GetDecimal("cantidad_c") is not { } quantity) continue;
            lines.Add(new SaleLine(ProductField is { } f ? item.GetString(f) : null, item.GetString("descripcion_item_c") ?? "", quantity,
                item.GetMinorUnits("precio_unitario_c") ?? 0, item.GetDecimal("porcentaje_iva_c") ?? 0, item.GetMinorUnits("subtotal_item_c") ?? 0, 0));
        }
        return lines;
    }

    /// <summary>Búsqueda de sistema (cuenta de servicio): la orden de cobro es única y su vínculo dice a qué comercio pertenece.</summary>
    public async Task<SaleReference?> FindByChargeAsync(string chargeId, CancellationToken ct)
    {
        var service = clients.ForService();
        var query = new SuiteCrmQuery().Where("openpay_charge_id_c", SuiteCrmOperator.Eq, chargeId).Page(1, 2);
        var found = (await service.ListAsync(LoopaModule.Ventas, query, ct)).Items;
        if (found.Count != 1) return null; // ninguna, o una orden repetida en dos ventas: no se aplica el pago a ciegas
        return await CommerceOfAsync(service, found[0].Id, ct) is { } commerceId ? new SaleReference(found[0].Id, commerceId) : null;
    }

    public Task AttachQrChargeAsync(LoopaContext context, string saleId, QrCharge charge, CancellationToken ct) =>
        Client(context).UpdateAsync(LoopaModule.Ventas, saleId, new Dictionary<string, object?>
        {
            ["openpay_charge_id_c"] = charge.ChargeId,
            ["qr_breb_payload_c"] = charge.Payload,
            ["qr_expiracion_c"] = charge.ExpiresAt,
        }, ct);

    /// <summary>Anulada (no borrada: queda la traza) y sin clave, para que un reintento con la misma Idempotency-Key no choque.</summary>
    public Task VoidAsync(LoopaContext context, string saleId, CancellationToken ct) =>
        Client(context).UpdateAsync(LoopaModule.Ventas, saleId, new Dictionary<string, object?>
        {
            ["estado_pago_c"] = SuiteCrmSaleKeys.Status(SaleStatus.Voided),
            [KeyField] = null,
        }, ct);

    public async Task DecrementStockAsync(LoopaContext context, IReadOnlyList<SaleLine> lines, CancellationToken ct)
    {
        var client = Client(context);
        foreach (var group in lines.Where(l => l.ProductId is not null).GroupBy(l => l.ProductId!))
        {
            var record = await client.GetAsync(LoopaModule.Productos, group.Key, ct);
            if (record?.GetString(SuiteCrmProducts.CommerceField) != context.CommerceId) continue;
            var product = SuiteCrmProducts.ToProduct(record, clients.Catalog.ProductTaxField);
            if (!product.TracksStock || product.Stock is not { } stock) continue;
            // stock_actual_c es entero: una cantidad fraccionaria descuenta la unidad completa.
            var sold = (long)decimal.Ceiling(group.Sum(l => l.Quantity));
            await client.UpdateAsync(LoopaModule.Productos, group.Key, new Dictionary<string, object?> { ["stock_actual_c"] = stock - sold }, ct);
        }
    }

    public async Task<SaleState?> GetStateAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        if (await GetOwnedAsync(context, saleId, ct) is not { } r) return null;
        return new SaleState(r.Id, r.GetString("name") ?? "", RequireStatus(r), SuiteCrmSaleKeys.ReadMethod(r.GetKey("tipo_pago_c")),
            r.GetMinorUnits("valor_total_c"), Qr(r), r.GetDateTime("date_modified"));
    }

    public async Task<SaleDetails?> GetDetailsAsync(LoopaContext context, string saleId, CancellationToken ct) =>
        await GetOwnedAsync(context, saleId, ct) is { } r
            ? new SaleDetails(r.Id, r.GetString("name") ?? "", RequireStatus(r), r.GetBool("facturada_electronicamente_c") ?? false, Totals(r))
            : null;

    public Task MarkInvoicedAsync(LoopaContext context, string saleId, CancellationToken ct) =>
        Client(context).UpdateAsync(LoopaModule.Ventas, saleId, new Dictionary<string, object?> { ["facturada_electronicamente_c"] = true }, ct);

    /// <returns>La venta si existe y es del comercio del contexto; null en otro caso.</returns>
    private async Task<SuiteCrmRecord?> GetOwnedAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        var client = Client(context);
        var record = await client.GetAsync(LoopaModule.Ventas, saleId, ct);
        return record is not null && await CommerceOfAsync(client, saleId, ct) == context.CommerceId ? record : null;
    }

    /// <returns>El comercio vinculado a la venta, o null si no tiene uno solo.</returns>
    private static async Task<string?> CommerceOfAsync(ISuiteCrmClient client, string saleId, CancellationToken ct) =>
        await client.ListRelatedInverseAsync(LoopaRelationship.ComercioVentas, saleId, ct) is [var commerce] ? commerce.Id : null;

    private static SaleSummary ToSummary(SuiteCrmRecord r) => new(
        r.Id, r.GetString("name") ?? "", SuiteCrmSaleKeys.ReadStatus(r.GetKey("estado_pago_c")), SuiteCrmSaleKeys.ReadMethod(r.GetKey("tipo_pago_c")),
        Totals(r), r.GetBool("facturada_electronicamente_c") ?? false, r.GetKey("origen_registro_c"),
        r.GetDateTime("fecha_venta_c") ?? r.GetDateTime("date_entered"), Qr(r), r.GetDateTime("date_modified"),
        NullIfEmpty(r.GetString("contacts_lp_lp_ventascontacts_ida") ?? r.GetString("contacts_lp_lp_ventas_1contacts_ida")),
        NullIfEmpty(r.GetString("contacts_lp_lp_ventas_name") ?? r.GetString("contacts_lp_lp_ventas_1_name")));

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static SaleStatus RequireStatus(SuiteCrmRecord r) => SuiteCrmSaleKeys.ReadStatus(r.GetKey("estado_pago_c"))
        ?? throw new SuiteCrmContractException($"{r.Type}.estado_pago_c: estado desconocido.");

    private static SaleTotals Totals(SuiteCrmRecord r) => new(r.GetMinorUnits("subtotal_c") ?? 0, r.GetMinorUnits("descuento_c") ?? 0,
        r.GetMinorUnits("impuestos_c") ?? 0, r.GetMinorUnits("propina_c") ?? 0, r.GetMinorUnits("valor_total_c") ?? 0);

    private static QrCharge? Qr(SuiteCrmRecord r) => r.GetString("qr_breb_payload_c") is { } payload && r.GetDateTime("qr_expiracion_c") is { } expires
        ? new QrCharge(r.GetString("openpay_charge_id_c") ?? "", payload, expires)
        : null;

    private ISuiteCrmClient Client(LoopaContext context) => clients.For(context, sessions);

    /// <summary>Campo de LP_VentaItems con el producto, si la instancia lo tiene (Loopa:SuiteCrm:SaleItemProductField).</summary>
    private string? ProductField => clients.Catalog.SaleItemProductField;

    private static decimal Pesos(long minor) => minor / 100m;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>
/// Claves de lista de SuiteCRM para ventas y pagos. Confirmadas en el contrato: QR_BreB_Openpay, Pendiente, Pagado,
/// Openpay_BreB, Ingreso, Confirmado, Online, Sincronizado. El resto sigue la misma convención (etiqueta con guion bajo):
/// confirmarlas en la prueba de humo.
/// </summary>
internal static class SuiteCrmSaleKeys
{
    public static string PaymentType(SalePaymentMethod method) => method switch
    {
        SalePaymentMethod.QrBreB => "QR_BreB_Openpay",
        SalePaymentMethod.Nequi => "Nequi",
        SalePaymentMethod.Daviplata => "Daviplata",
        SalePaymentMethod.Cash => "Efectivo",
        SalePaymentMethod.BankTransfer => "Transferencia_Bancaria",
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    public static string IncomeMethod(SalePaymentMethod method) => method == SalePaymentMethod.QrBreB ? "Openpay_BreB" : PaymentType(method);

    public static string Status(SaleStatus status) => status switch
    {
        SaleStatus.Pending => "Pendiente",
        SaleStatus.Paid => "Pagado",
        SaleStatus.Failed => "Fallido",
        SaleStatus.Expired => "Expirado",
        SaleStatus.Voided => "Anulado",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    /// <summary>Lee claves normalizadas (SuiteCrmValues.NormalizeKey).</summary>
    public static SaleStatus? ReadStatus(string? key) => key switch
    {
        "pendiente" => SaleStatus.Pending,
        "pagado" => SaleStatus.Paid,
        "fallido" => SaleStatus.Failed,
        "expirado" => SaleStatus.Expired,
        "anulado" => SaleStatus.Voided,
        _ => null,
    };

    public static SalePaymentMethod? ReadMethod(string? key) => key switch
    {
        "qr_breb_openpay" or "openpay_breb" => SalePaymentMethod.QrBreB,
        "nequi" => SalePaymentMethod.Nequi,
        "daviplata" => SalePaymentMethod.Daviplata,
        "efectivo" => SalePaymentMethod.Cash,
        "transferencia_bancaria" => SalePaymentMethod.BankTransfer,
        _ => null,
    };
}

/// <summary>Claves de LP_Pagos. Confirmadas en el contrato: Ingreso, Confirmado, Dispersado. El resto sigue la misma convención.</summary>
internal static class SuiteCrmTreasuryKeys
{
    public static string Type(TreasuryType type) => type switch
    {
        TreasuryType.Income => "Ingreso",
        TreasuryType.Expense => "Egreso",
        TreasuryType.GatewayTransfer => "Transferencia_Pasarela",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public static string Status(ReconciliationStatus status) => status switch
    {
        ReconciliationStatus.Pending => "Pendiente",
        ReconciliationStatus.Confirmed => "Confirmado",
        ReconciliationStatus.Dispersed => "Dispersado",
        ReconciliationStatus.Rejected => "Rechazado",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static TreasuryType? ReadType(string? key) => key switch
    {
        "ingreso" => TreasuryType.Income,
        "egreso" => TreasuryType.Expense,
        "transferencia_pasarela" => TreasuryType.GatewayTransfer,
        _ => null,
    };

    public static ReconciliationStatus? ReadStatus(string? key) => key switch
    {
        "pendiente" => ReconciliationStatus.Pending,
        "confirmado" => ReconciliationStatus.Confirmed,
        "dispersado" => ReconciliationStatus.Dispersed,
        "rechazado" => ReconciliationStatus.Rejected,
        _ => null,
    };
}
