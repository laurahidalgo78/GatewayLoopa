using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Ventas en SuiteCRM con el token del usuario: LP_Ventas, LP_VentaItems (relación lp_lp_ventas_lp_lp_ventaitems) y el
/// Ingreso en LP_Pagos (lp_lp_ventas_lp_lp_pagos). El comercio va en account_id_c (documento técnico §4.2.3) y además en la
/// relación accounts_lp_lp_ventas_1 del contrato. Montos en pesos (decimal), fechas en UTC.
/// </summary>
public sealed class SuiteCrmSalesGateway(SuiteCrmClientFactory clients, ILoopaSessionStore sessions) : ILoopaSalesGateway
{
    private const string CommerceField = "account_id_c";
    private const string KeyField = "uuid_offline_c";

    public async Task<string?> FindSaleIdAsync(LoopaContext context, string idempotencyKey, CancellationToken ct)
    {
        var query = new SuiteCrmQuery()
            .Where(KeyField, SuiteCrmOperator.Eq, idempotencyKey)
            .Where(CommerceField, SuiteCrmOperator.Eq, context.CommerceId)
            .Page(1, 2);
        var items = (await Client(context).ListAsync(LoopaModule.Ventas, query, ct)).Items;
        return items.Count > 0 ? items[0].Id : null;
    }

    public async Task<string> CreateSaleAsync(LoopaContext context, SaleDraft draft, CancellationToken ct)
    {
        var t = draft.Totals;
        var record = await Client(context).CreateAsync(LoopaModule.Ventas, new Dictionary<string, object?>
        {
            ["name"] = draft.Code,
            [CommerceField] = context.CommerceId,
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
            ["origen_registro_c"] = "Online",
            [KeyField] = draft.IdempotencyKey,
            ["qr_offline_bloqueado_c"] = false,
            ["estado_sincronizacion_c"] = "Sincronizado",
        }, ct);
        return record.Id;
    }

    public async Task AddLinesAsync(LoopaContext context, string saleId, SaleDraft draft, CancellationToken ct)
    {
        var client = Client(context);
        await client.LinkAsync(LoopaRelationship.ComercioVentas, context.CommerceId, saleId, ct);
        for (var i = 0; i < draft.Lines.Count; i++)
        {
            var line = draft.Lines[i];
            var item = await client.CreateAsync(LoopaModule.VentaItems, new Dictionary<string, object?>
            {
                ["name"] = Truncate($"Línea {i + 1} - {line.Description}", 150),
                ["venta_id_c"] = saleId,
                ["product_id_c"] = line.ProductId,
                ["descripcion_item_c"] = Truncate(line.Description, 255),
                ["cantidad_c"] = line.Quantity,
                ["precio_unitario_c"] = Pesos(line.UnitPriceMinor),
                ["porcentaje_iva_c"] = line.TaxPercentage,
                ["subtotal_item_c"] = Pesos(line.SubtotalMinor),
            }, ct);
            await client.LinkAsync(LoopaRelationship.VentaItems, saleId, item.Id, ct);
        }
    }

    public async Task RecordIncomeAsync(LoopaContext context, string saleId, SaleDraft draft, CancellationToken ct)
    {
        var client = Client(context);
        var total = Pesos(draft.Totals.TotalMinor);
        var income = await client.CreateAsync(LoopaModule.Pagos, new Dictionary<string, object?>
        {
            ["name"] = $"ING-{draft.Code}",
            [CommerceField] = context.CommerceId,
            ["venta_id_c"] = saleId,
            ["tipo_registro_c"] = "Ingreso",
            ["medio_pago_c"] = SuiteCrmSaleKeys.IncomeMethod(draft.Method),
            ["monto_bruto_c"] = total,
            ["comision_pasarela_c"] = 0m,
            ["monto_neto_c"] = total,
            ["referencia_externa_c"] = draft.Code,
            ["estado_conciliacion_c"] = "Confirmado",
            ["fecha_movimiento_c"] = draft.SoldAt,
            ["observaciones_c"] = $"Venta {draft.Code}",
        }, ct);
        await client.LinkAsync(LoopaRelationship.VentaPagos, saleId, income.Id, ct);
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
            var product = SuiteCrmProducts.ToProduct(record);
            if (!product.TracksStock || product.Stock is not { } stock) continue;
            // stock_actual_c es entero: una cantidad fraccionaria descuenta la unidad completa.
            var sold = (long)decimal.Ceiling(group.Sum(l => l.Quantity));
            await client.UpdateAsync(LoopaModule.Productos, group.Key, new Dictionary<string, object?> { ["stock_actual_c"] = stock - sold }, ct);
        }
    }

    public async Task<SaleState?> GetStateAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        var r = await Client(context).GetAsync(LoopaModule.Ventas, saleId, ct);
        if (r is null || r.GetString(CommerceField) != context.CommerceId) return null;
        var status = SuiteCrmSaleKeys.ReadStatus(r.GetKey("estado_pago_c"))
            ?? throw new SuiteCrmContractException($"{r.Type}.estado_pago_c: estado desconocido.");
        var qr = r.GetString("qr_breb_payload_c") is { } payload && r.GetDateTime("qr_expiracion_c") is { } expires
            ? new QrCharge(r.GetString("openpay_charge_id_c") ?? "", payload, expires)
            : null;
        return new SaleState(r.Id, r.GetString("name") ?? "", status, SuiteCrmSaleKeys.ReadMethod(r.GetKey("tipo_pago_c")),
            r.GetMinorUnits("valor_total_c"), qr, r.GetDateTime("date_modified"));
    }

    private ISuiteCrmClient Client(LoopaContext context) => clients.ForSession(context.SessionId, sessions);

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
        "qr_breb_openpay" => SalePaymentMethod.QrBreB,
        "nequi" => SalePaymentMethod.Nequi,
        "daviplata" => SalePaymentMethod.Daviplata,
        "efectivo" => SalePaymentMethod.Cash,
        "transferencia_bancaria" => SalePaymentMethod.BankTransfer,
        _ => null,
    };
}
