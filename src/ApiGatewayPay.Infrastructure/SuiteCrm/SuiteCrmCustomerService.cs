using System.Globalization;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

public sealed record ClienteUpsertCommand(
    string TipoIdentificacion,
    string NumeroIdentificacion,
    string? DigitoVerificacion,
    string Nombre,
    string? Apellido,
    string? Email,
    string? Telefono,
    string? Direccion,
    string? Ciudad,
    string RegimenTributario,
    bool Fidelizado,
    bool EsConsumidorFinal);

public sealed record ClienteCommerceDto(
    string Id,
    string TipoIdentificacion,
    string NumeroIdentificacion,
    string? DigitoVerificacion,
    string Nombre,
    string Apellido,
    string NombreCompleto,
    string Email,
    string Telefono,
    string Direccion,
    string Ciudad,
    string RegimenTributario,
    bool Fidelizado,
    bool EsConsumidorFinal,
    int VentasCount,
    long TotalCompradoMinor,
    DateTime? UltimaCompra);

public sealed record ClienteVentaResumenDto(
    string Id,
    string Codigo,
    string Estado,
    string TipoPago,
    long TotalMinor,
    bool Facturada,
    DateTime? Fecha,
    string? ComercioId = null,
    string? ComercioNombre = null);

public sealed record ClienteDetalleConVentasDto(
    ClienteCommerceDto Cliente,
    IReadOnlyList<ClienteVentaResumenDto> Ventas);

public sealed record ReporteMedioPagoDto(string Medio, int Cantidad, long TotalMinor);

public sealed record ReporteDiaDto(string Fecha, int Cantidad, long TotalMinor);

public sealed record ReporteTopClienteDto(
    string Id,
    string Nombre,
    string Documento,
    int VentasCount,
    long TotalMinor,
    bool Fidelizado);

public sealed record ReporteResumenDto(
    int VentasTotales,
    int VentasPagadas,
    int VentasPendientes,
    long RecaudoTotalMinor,
    long TicketPromedioMinor,
    int ClientesTotales,
    int ClientesFidelizados,
    int ClientesConCompras,
    int ClientesRecurrentes,
    IReadOnlyList<ReporteMedioPagoDto> PorMedioPago,
    IReadOnlyList<ReporteDiaDto> SerieDiaria,
    IReadOnlyList<ReporteTopClienteDto> TopClientes);

public sealed record PublicClientePerfilDto(
    string Documento,
    string TipoIdentificacion,
    string? DigitoVerificacion,
    string Nombre,
    string Apellido,
    string NombreCompleto,
    string Email,
    string Telefono,
    string Direccion,
    string Ciudad,
    string RegimenTributario,
    bool Fidelizado,
    int PuntosFidelidad);

public sealed record PublicClienteResumenDto(
    int TotalCompras,
    long TotalGastadoMinor,
    int ComerciosVisitados);

public sealed record PublicClientePortalDto(
    bool Encontrado,
    string Documento,
    PublicClientePerfilDto? Cliente,
    IReadOnlyList<ClienteVentaResumenDto> Compras,
    PublicClienteResumenDto Resumen);

public sealed record PublicProductoCatalogoDto(
    string Id,
    string Nombre,
    string? Sku,
    string Tipo,
    long PrecioMinor,
    long? Stock,
    bool ControlaStock);

public sealed record PublicComercioCatalogoDto(
    string Id,
    string Nombre,
    string? TipoNegocio,
    string? Ciudad,
    string? Whatsapp,
    string? Descripcion,
    string? Slug,
    IReadOnlyList<PublicProductoCatalogoDto> Productos);

/// <summary>
/// Gestión de clientes (Contacts), fidelización, asociación cliente-venta, reportería CRM
/// y endpoints públicos de autogestión de clientes y directorio de comercios.
/// </summary>
public sealed class SuiteCrmCustomerService(
    SuiteCrmClientFactory clients,
    ILoopaSessionStore sessions,
    ILoopaSalesGateway salesGateway)
{
    private const string CommerceField = "account_id_c";
    private const string LoyaltyTag = "[FIDELIZADO]";

    // ==================== CLIENTES AUTENTICADOS (CRM COMERCIO) ====================

    public async Task<IReadOnlyList<ClienteCommerceDto>> ListClientesAsync(
        LoopaContext context,
        string? search,
        CancellationToken ct)
    {
        var client = clients.For(context, sessions);
        var contacts = await LoadCommerceContactsAsync(client, context.CommerceId, ct);
        var sales = await salesGateway.ListAllAsync(context, ct);
        var statsByContact = AggregateSalesByContact(sales);

        var mapped = contacts.Select(c => ToDto(c, statsByContact)).ToList();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim();
            mapped = mapped.Where(c =>
                c.NombreCompleto.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.NumeroIdentificacion.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Email.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Telefono.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return mapped.OrderByDescending(c => c.TotalCompradoMinor).ThenBy(c => c.NombreCompleto).ToList();
    }

    public async Task<ClienteCommerceDto> UpsertClienteAsync(
        LoopaContext context,
        ClienteUpsertCommand cmd,
        string? existingId,
        CancellationToken ct)
    {
        var client = clients.For(context, sessions);
        SuiteCrmRecord? target = null;

        if (!string.IsNullOrWhiteSpace(existingId))
        {
            target = await client.GetAsync(LoopaModule.Clientes, existingId, ct);
            if (target is null || target.GetString(CommerceField) != context.CommerceId)
                throw AppException.NotFound("client_not_found", "El cliente no existe en este comercio.");
        }
        else
        {
            var found = (await client.ListAsync(LoopaModule.Clientes,
                new SuiteCrmQuery()
                    .Where("numero_identificacion_c", SuiteCrmOperator.Eq, cmd.NumeroIdentificacion)
                    .Where(CommerceField, SuiteCrmOperator.Eq, context.CommerceId)
                    .Page(1, 2), ct)).Items;
            if (found.Count > 0) target = found[0];
        }

        var attrs = BuildContactAttributes(cmd, context.CommerceId, includeIdentityKeys: target is null);
        string id;
        if (target is not null)
        {
            attrs["tipo_identificacion_c"] = SuiteCrmInvoiceKeys.IdType(ParseIdType(cmd.TipoIdentificacion));
            attrs["numero_identificacion_c"] = cmd.NumeroIdentificacion.Trim();
            await client.UpdateAsync(LoopaModule.Clientes, target.Id, attrs, ct);
            id = target.Id;
        }
        else
        {
            id = (await client.CreateAsync(LoopaModule.Clientes, attrs, ct)).Id;
        }

        var saved = await client.GetAsync(LoopaModule.Clientes, id, ct);
        var sales = await salesGateway.ListAllAsync(context, ct);
        var stats = AggregateSalesByContact(sales);
        return saved is not null
            ? ToDto(saved, stats)
            : new ClienteCommerceDto(
                id, cmd.TipoIdentificacion, cmd.NumeroIdentificacion, cmd.DigitoVerificacion,
                cmd.Nombre, cmd.Apellido ?? "", BuildFullName(cmd.Nombre, cmd.Apellido ?? ""),
                cmd.Email ?? "", cmd.Telefono ?? "", cmd.Direccion ?? "", cmd.Ciudad ?? "",
                cmd.RegimenTributario, cmd.Fidelizado, cmd.EsConsumidorFinal, 0, 0, null);
    }

    public async Task<ClienteDetalleConVentasDto> GetClienteDetailAsync(
        LoopaContext context,
        string clientId,
        CancellationToken ct)
    {
        var client = clients.For(context, sessions);
        var record = await client.GetAsync(LoopaModule.Clientes, clientId, ct);
        if (record is null || record.GetString(CommerceField) != context.CommerceId)
            throw AppException.NotFound("client_not_found", "El cliente no existe en este comercio.");

        var allSales = await salesGateway.ListAllAsync(context, ct);
        var relatedSaleIds = await LoadRelatedSaleIdsAsync(client, clientId, ct);

        var matchedSales = allSales
            .Where(s => s.ClienteId == clientId || relatedSaleIds.Contains(s.SaleId))
            .OrderByDescending(s => s.SoldAt ?? s.UpdatedAt)
            .ToList();

        var dto = ToDto(record, AggregateSalesByContact(matchedSales));
        var saleDtos = matchedSales.Select(s => new ClienteVentaResumenDto(
            s.SaleId,
            s.Code,
            NormalizeStatusLabel(s.Status),
            s.Method?.ToString() is { } m ? NormalizeMethodLabel(m) : "",
            s.Totals.TotalMinor,
            s.Invoiced,
            s.SoldAt ?? s.UpdatedAt,
            context.CommerceId,
            null)).ToList();

        return new ClienteDetalleConVentasDto(dto, saleDtos);
    }

    public async Task<ClienteCommerceDto> AttachClienteToVentaAsync(
        LoopaContext context,
        string saleId,
        string? existingClientId,
        ClienteUpsertCommand? inlineCommand,
        CancellationToken ct)
    {
        var sale = await salesGateway.GetAsync(context, saleId, ct)
            ?? throw AppException.NotFound("sale_not_found", "La venta no existe en este comercio.");

        ClienteCommerceDto resolved;
        if (!string.IsNullOrWhiteSpace(existingClientId))
        {
            var client = clients.For(context, sessions);
            var existing = await client.GetAsync(LoopaModule.Clientes, existingClientId, ct);
            if (existing is null || existing.GetString(CommerceField) != context.CommerceId)
                throw AppException.NotFound("client_not_found", "El cliente indicado no pertenece a este comercio.");
            resolved = ToDto(existing, new Dictionary<string, (int Count, long Total, DateTime? Last)>());
        }
        else if (inlineCommand is not null)
        {
            resolved = await UpsertClienteAsync(context, inlineCommand, null, ct);
        }
        else
        {
            throw AppException.Validation("client_required", "Indica clienteId o los datos del cliente.");
        }

        await clients.For(context, sessions).LinkAsync(LoopaRelationship.VentaCliente, sale.SaleId, resolved.Id, ct);
        return resolved;
    }

    // ==================== REPORTERÍA DEL COMERCIO ====================

    public async Task<ReporteResumenDto> GetReportResumenAsync(LoopaContext context, CancellationToken ct)
    {
        var client = clients.For(context, sessions);
        var sales = await salesGateway.ListAllAsync(context, ct);
        var contacts = await LoadCommerceContactsAsync(client, context.CommerceId, ct);

        var paidSales = sales.Where(s => s.Status == SaleStatus.Paid).ToList();
        var pendingCount = sales.Count(s => s.Status == SaleStatus.Pending);
        var recaudo = paidSales.Sum(s => s.Totals.TotalMinor);
        var avgTicket = paidSales.Count > 0 ? recaudo / paidSales.Count : 0;

        var byMethod = paidSales
            .GroupBy(s => s.Method?.ToString() ?? "Otro")
            .Select(g => new ReporteMedioPagoDto(NormalizeMethodLabel(g.Key), g.Count(), g.Sum(x => x.Totals.TotalMinor)))
            .OrderByDescending(x => x.TotalMinor)
            .ToList();

        var byDay = paidSales
            .Where(s => s.SoldAt.HasValue || s.UpdatedAt.HasValue)
            .GroupBy(s => (s.SoldAt ?? s.UpdatedAt)!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .OrderBy(g => g.Key)
            .TakeLast(10)
            .Select(g => new ReporteDiaDto(g.Key, g.Count(), g.Sum(x => x.Totals.TotalMinor)))
            .ToList();

        var statsByContact = AggregateSalesByContact(sales);
        var clientDtos = contacts.Select(c => ToDto(c, statsByContact)).ToList();

        var fidelizados = clientDtos.Count(c => c.Fidelizado);
        var conCompras = clientDtos.Count(c => c.VentasCount > 0);
        var recurrentes = clientDtos.Count(c => c.VentasCount >= 2);
        var topClientes = clientDtos
            .OrderByDescending(c => c.TotalCompradoMinor)
            .ThenByDescending(c => c.VentasCount)
            .Take(8)
            .Select(c => new ReporteTopClienteDto(c.Id, c.NombreCompleto, c.NumeroIdentificacion, c.VentasCount, c.TotalCompradoMinor, c.Fidelizado))
            .ToList();

        return new ReporteResumenDto(
            sales.Count,
            paidSales.Count,
            pendingCount,
            recaudo,
            avgTicket,
            clientDtos.Count,
            fidelizados,
            conCompras,
            recurrentes,
            byMethod,
            byDay,
            topClientes);
    }

    // ==================== PORTAL PÚBLICO DE CLIENTES Y COMERCIOS ====================

    public async Task<PublicClientePortalDto> FindPublicClientByDocumentAsync(string documento, CancellationToken ct)
    {
        var doc = documento.Trim();
        var svc = clients.ForService();
        var matches = (await svc.ListAsync(LoopaModule.Clientes,
            new SuiteCrmQuery().Where("numero_identificacion_c", SuiteCrmOperator.Eq, doc).Page(1, 25), ct)).Items;

        if (matches.Count == 0)
        {
            return new PublicClientePortalDto(false, doc, null, [], new PublicClienteResumenDto(0, 0, 0));
        }

        // Combinar datos más recientes del cliente
        var primary = matches.OrderByDescending(m => m.GetDateTime("date_modified") ?? DateTime.MinValue).First();
        var contactIds = matches.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);

        // Cargar compras asociadas a cualquiera de los registros Contact de esta cédula
        var commerceCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var purchases = new Dictionary<string, ClienteVentaResumenDto>(StringComparer.Ordinal);

        foreach (var contactId in contactIds)
        {
            IReadOnlyList<SuiteCrmRecord> linked;
            try
            {
                linked = await svc.ListRelatedInverseAsync(LoopaRelationship.VentaCliente, contactId, ct);
            }
            catch
            {
                linked = [];
            }

            foreach (var r in linked)
            {
                if (purchases.ContainsKey(r.Id)) continue;
                var full = r.Attributes.ContainsKey("valor_total_c") ? r : await svc.GetAsync(LoopaModule.Ventas, r.Id, ct);
                if (full is null) continue;
                var commerceId = full.GetString("accounts_lp_lp_ventas_1accounts_ida")
                    ?? full.GetString("accounts_lp_lp_ventasaccounts_ida")
                    ?? await ResolveSaleCommerceIdAsync(svc, full.Id, ct);
                var commerceName = await ResolveCommerceNameAsync(svc, commerceCache, commerceId, ct);
                purchases[full.Id] = MapPublicSale(full, commerceId, commerceName);
            }
        }

        // Respaldo: revisar ventas recientes si la relación inversa solo quedó poblada en campos planos
        if (purchases.Count == 0)
        {
            try
            {
                var recentSales = (await svc.ListAsync(LoopaModule.Ventas, new SuiteCrmQuery().Page(1, 60), ct)).Items;
                foreach (var full in recentSales)
                {
                    var cid = full.GetString("contacts_lp_lp_ventascontacts_ida") ?? full.GetString("contacts_lp_lp_ventas_1contacts_ida");
                    if (cid is null || !contactIds.Contains(cid)) continue;
                    var commerceId = full.GetString("accounts_lp_lp_ventas_1accounts_ida") ?? full.GetString("accounts_lp_lp_ventasaccounts_ida");
                    var commerceName = await ResolveCommerceNameAsync(svc, commerceCache, commerceId, ct);
                    purchases[full.Id] = MapPublicSale(full, commerceId, commerceName);
                }
            }
            catch
            {
            }
        }

        var orderedPurchases = purchases.Values.OrderByDescending(p => p.Fecha ?? DateTime.MinValue).ToList();
        var totalSpent = orderedPurchases.Where(p => p.Estado == "pagado").Sum(p => p.TotalMinor);
        var distinctStores = orderedPurchases.Select(p => p.ComercioId).Where(id => !string.IsNullOrEmpty(id)).Distinct().Count();
        var loyaltyPoints = (int)(totalSpent / 100000); // 1 punto por cada $1.000 COP

        var perfil = new PublicClientePerfilDto(
            doc,
            FirstNonEmpty(matches, m => m.GetKey("tipo_identificacion_c"))?.ToUpperInvariant() ?? "CC",
            FirstNonEmpty(matches, m => m.GetString("digito_verificacion_c")),
            FirstNonEmpty(matches, m => m.GetString("first_name")) ?? "",
            FirstNonEmpty(matches, m => m.GetString("last_name")) ?? "",
            BuildFullName(FirstNonEmpty(matches, m => m.GetString("first_name")) ?? "", FirstNonEmpty(matches, m => m.GetString("last_name")) ?? ""),
            FirstNonEmpty(matches, m => m.GetString("email1")) ?? "",
            FirstNonEmpty(matches, m => m.GetString("phone_mobile")) ?? "",
            FirstNonEmpty(matches, m => m.GetString("primary_address_street")) ?? "",
            FirstNonEmpty(matches, m => m.GetString("primary_address_city")) ?? "",
            FirstNonEmpty(matches, m => m.GetKey("regimen_tributario_c")) ?? "no_responsable_iva",
            matches.Any(IsFidelizado),
            loyaltyPoints);

        return new PublicClientePortalDto(
            true,
            doc,
            perfil,
            orderedPurchases,
            new PublicClienteResumenDto(orderedPurchases.Count, totalSpent, distinctStores));
    }

    public async Task<PublicClientePortalDto> UpdatePublicClientByDocumentAsync(
        string documento,
        ClienteUpsertCommand cmd,
        CancellationToken ct)
    {
        var doc = documento.Trim();
        var svc = clients.ForService();
        var matches = (await svc.ListAsync(LoopaModule.Clientes,
            new SuiteCrmQuery().Where("numero_identificacion_c", SuiteCrmOperator.Eq, doc).Page(1, 25), ct)).Items;

        if (matches.Count == 0)
        {
            var attrs = BuildContactAttributes(cmd with { NumeroIdentificacion = doc }, null, includeIdentityKeys: true);
            await svc.CreateAsync(LoopaModule.Clientes, attrs, ct);
        }
        else
        {
            foreach (var match in matches)
            {
                var attrs = BuildContactAttributes(cmd with { NumeroIdentificacion = doc }, match.GetString(CommerceField), includeIdentityKeys: false);
                attrs["tipo_identificacion_c"] = SuiteCrmInvoiceKeys.IdType(ParseIdType(cmd.TipoIdentificacion));
                await svc.UpdateAsync(LoopaModule.Clientes, match.Id, attrs, ct);
            }
        }

        return await FindPublicClientByDocumentAsync(doc, ct);
    }

    public async Task<IReadOnlyList<PublicComercioCatalogoDto>> ListPublicComerciosAsync(CancellationToken ct)
    {
        var svc = clients.ForService();
        var accounts = (await svc.ListAsync(LoopaModule.Comercios, new SuiteCrmQuery().Page(1, 50), ct)).Items;
        var products = (await svc.ListAsync(LoopaModule.Productos, new SuiteCrmQuery().Page(1, 100), ct)).Items;
        var settingsList = (await svc.ListAsync(LoopaModule.Parametrizacion, new SuiteCrmQuery().Page(1, 50), ct)).Items;
        var profilesList = (await svc.ListAsync(LoopaModule.PerfilEmpresa, new SuiteCrmQuery().Page(1, 50), ct)).Items;

        var settingsByAccount = new Dictionary<string, SuiteCrmRecord>(StringComparer.Ordinal);
        foreach (var s in settingsList)
        {
            var aid = s.GetString("accounts_lp_lp_parametrizacion_1accounts_ida")
                ?? s.GetString("accounts_lp_lp_parametrizacionaccounts_ida")
                ?? s.GetString(CommerceField);
            if (!string.IsNullOrWhiteSpace(aid)) settingsByAccount.TryAdd(aid, s);
        }

        var profileByAccount = new Dictionary<string, SuiteCrmRecord>(StringComparer.Ordinal);
        foreach (var pr in profilesList)
        {
            var aid = pr.GetString(CommerceField) ?? pr.GetString("accounts_lp_lp_perfilempresa_1accounts_ida");
            if (!string.IsNullOrWhiteSpace(aid)) profileByAccount.TryAdd(aid, pr);
        }

        var productsByAccount = new Dictionary<string, List<PublicProductoCatalogoDto>>(StringComparer.Ordinal);
        foreach (var p in products)
        {
            var deleted = p.GetString("deleted") == "1";
            if (deleted) continue;
            var activo = p.GetBool("activo_c");
            if (activo == false) continue;

            var aid = p.GetString(CommerceField) ?? p.GetString("accounts_aos_products_loopa_1accounts_ida");
            if (string.IsNullOrWhiteSpace(aid)) continue;

            var priceMinor = SafeMinorUnits(p, "price") ?? 0;
            if (priceMinor <= 0 || priceMinor > 500_000_000_00) continue; // filtrar valores corruptos de prueba

            if (!productsByAccount.TryGetValue(aid, out var list))
            {
                list = [];
                productsByAccount[aid] = list;
            }
            list.Add(new PublicProductoCatalogoDto(
                p.Id,
                p.GetString("name") ?? "Producto",
                p.GetString("part_number"),
                SuiteCrmProducts.Type(p) == ProductType.Service ? "servicio" : "bien",
                priceMinor,
                p.GetInteger("stock_actual_c"),
                p.GetBool("controla_stock_c") ?? false));
        }

        return accounts.Select(a =>
        {
            settingsByAccount.TryGetValue(a.Id, out var st);
            profileByAccount.TryGetValue(a.Id, out var pf);
            productsByAccount.TryGetValue(a.Id, out var prods);
            return new PublicComercioCatalogoDto(
                a.Id,
                a.GetString("name") ?? "Comercio Loopa",
                st?.GetKey("tipo_negocio_c"),
                a.GetString("billing_address_city"),
                a.GetString("whatsapp_comercial_c"),
                st?.GetString("descripcion_negocio_c"),
                pf?.GetString("slug_url_c"),
                prods ?? []);
        }).OrderByDescending(c => c.Productos.Count).ThenBy(c => c.Nombre).ToList();
    }

    // ==================== HELPERS ====================

    private static async Task<IReadOnlyList<SuiteCrmRecord>> LoadCommerceContactsAsync(
        ISuiteCrmClient client,
        string commerceId,
        CancellationToken ct)
    {
        return (await client.ListAsync(LoopaModule.Clientes,
            new SuiteCrmQuery().Where(CommerceField, SuiteCrmOperator.Eq, commerceId).Page(1, 100), ct)).Items;
    }

    private static async Task<HashSet<string>> LoadRelatedSaleIdsAsync(ISuiteCrmClient client, string contactId, CancellationToken ct)
    {
        try
        {
            var rel = await client.ListRelatedInverseAsync(LoopaRelationship.VentaCliente, contactId, ct);
            return rel.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        }
        catch
        {
            return [];
        }
    }

    private static Dictionary<string, (int Count, long Total, DateTime? Last)> AggregateSalesByContact(IEnumerable<SaleSummary> sales)
    {
        var map = new Dictionary<string, (int Count, long Total, DateTime? Last)>(StringComparer.Ordinal);
        foreach (var s in sales)
        {
            if (string.IsNullOrWhiteSpace(s.ClienteId)) continue;
            map.TryGetValue(s.ClienteId, out var cur);
            var addTotal = s.Status == SaleStatus.Paid ? s.Totals.TotalMinor : 0;
            var dt = s.SoldAt ?? s.UpdatedAt;
            var latest = cur.Last is null || (dt is not null && dt > cur.Last) ? dt : cur.Last;
            map[s.ClienteId] = (cur.Count + 1, cur.Total + addTotal, latest);
        }
        return map;
    }

    private static ClienteCommerceDto ToDto(
        SuiteCrmRecord r,
        IReadOnlyDictionary<string, (int Count, long Total, DateTime? Last)> statsByContact)
    {
        statsByContact.TryGetValue(r.Id, out var st);
        var first = r.GetString("first_name") ?? "";
        var last = r.GetString("last_name") ?? "";
        return new ClienteCommerceDto(
            r.Id,
            r.GetKey("tipo_identificacion_c")?.ToUpperInvariant() ?? "CC",
            r.GetString("numero_identificacion_c") ?? "",
            r.GetString("digito_verificacion_c"),
            first,
            last,
            BuildFullName(first, last),
            r.GetString("email1") ?? "",
            r.GetString("phone_mobile") ?? "",
            r.GetString("primary_address_street") ?? "",
            r.GetString("primary_address_city") ?? "",
            r.GetKey("regimen_tributario_c") ?? "no_responsable_iva",
            IsFidelizado(r),
            r.GetBool("es_consumidor_final_c") ?? false,
            st.Count,
            st.Total,
            st.Last);
    }

    private static Dictionary<string, object?> BuildContactAttributes(
        ClienteUpsertCommand cmd,
        string? commerceId,
        bool includeIdentityKeys)
    {
        var attrs = new Dictionary<string, object?>
        {
            ["first_name"] = cmd.Nombre.Trim(),
            ["last_name"] = string.IsNullOrWhiteSpace(cmd.Apellido) ? cmd.Nombre.Trim() : cmd.Apellido.Trim(),
            ["email1"] = cmd.Email?.Trim() ?? "",
            ["phone_mobile"] = cmd.Telefono?.Trim() ?? "",
            ["primary_address_street"] = cmd.Direccion?.Trim() ?? "",
            ["primary_address_city"] = cmd.Ciudad?.Trim() ?? "",
            ["digito_verificacion_c"] = cmd.DigitoVerificacion?.Trim() ?? "",
            ["regimen_tributario_c"] = SuiteCrmInvoiceKeys.Regime(ParseRegime(cmd.RegimenTributario)),
            ["es_consumidor_final_c"] = cmd.EsConsumidorFinal ? 1 : 0,
            ["department"] = cmd.Fidelizado ? "Fidelizacion" : "",
            ["description"] = cmd.Fidelizado ? LoyaltyTag : "",
        };
        if (includeIdentityKeys)
        {
            attrs["tipo_identificacion_c"] = SuiteCrmInvoiceKeys.IdType(ParseIdType(cmd.TipoIdentificacion));
            attrs["numero_identificacion_c"] = cmd.NumeroIdentificacion.Trim();
            if (!string.IsNullOrWhiteSpace(commerceId)) attrs[CommerceField] = commerceId;
        }
        return attrs;
    }

    private static bool IsFidelizado(SuiteCrmRecord r) =>
        string.Equals(r.GetString("department"), "Fidelizacion", StringComparison.OrdinalIgnoreCase) ||
        (r.GetString("description")?.Contains(LoyaltyTag, StringComparison.OrdinalIgnoreCase) ?? false);

    private static string BuildFullName(string first, string last)
    {
        var f = first.Trim();
        var l = last.Trim();
        if (f.Length == 0) return l.Length == 0 ? "Cliente" : l;
        if (l.Length == 0 || string.Equals(f, l, StringComparison.OrdinalIgnoreCase)) return f;
        return $"{f} {l}";
    }

    private static IdentificationType ParseIdType(string value) => value.Trim().ToUpperInvariant() switch
    {
        "NIT" => IdentificationType.Nit,
        "CE" => IdentificationType.Ce,
        _ => IdentificationType.Cc,
    };

    private static TaxRegime ParseRegime(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "responsable_iva" => TaxRegime.VatResponsible,
        "regimen_simple" => TaxRegime.SimpleRegime,
        _ => TaxRegime.NotVatResponsible,
    };

    private static string NormalizeStatusLabel(SaleStatus? status) => status switch
    {
        SaleStatus.Pending => "pendiente",
        SaleStatus.Paid => "pagado",
        SaleStatus.Failed => "fallido",
        SaleStatus.Expired => "expirado",
        SaleStatus.Voided => "anulado",
        _ => "desconocido",
    };

    private static string NormalizeMethodLabel(string key) => key switch
    {
        "QrBreB" => "QR Bre-B / PSE",
        "Cash" => "Efectivo",
        "Nequi" => "Nequi",
        "Daviplata" => "Daviplata",
        "BankTransfer" => "Transferencia",
        _ => key,
    };

    private static string? FirstNonEmpty(IEnumerable<SuiteCrmRecord> list, Func<SuiteCrmRecord, string?> selector) =>
        list.Select(selector).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static long? SafeMinorUnits(SuiteCrmRecord r, string field)
    {
        try
        {
            return r.GetMinorUnits(field);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> ResolveSaleCommerceIdAsync(ISuiteCrmClient svc, string saleId, CancellationToken ct)
    {
        try
        {
            var rel = await svc.ListRelatedInverseAsync(LoopaRelationship.ComercioVentas, saleId, ct);
            return rel.FirstOrDefault()?.Id;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ResolveCommerceNameAsync(
        ISuiteCrmClient svc,
        IDictionary<string, string> cache,
        string? commerceId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(commerceId)) return "Comercio Loopa";
        if (cache.TryGetValue(commerceId, out var cached)) return cached;
        try
        {
            var acc = await svc.GetAsync(LoopaModule.Comercios, commerceId, ct);
            var name = acc?.GetString("name") ?? "Comercio Loopa";
            cache[commerceId] = name;
            return name;
        }
        catch
        {
            return "Comercio Loopa";
        }
    }

    private static ClienteVentaResumenDto MapPublicSale(SuiteCrmRecord r, string? commerceId, string commerceName)
    {
        var status = SuiteCrmSaleKeys.ReadStatus(r.GetKey("estado_pago_c"));
        var method = SuiteCrmSaleKeys.ReadMethod(r.GetKey("tipo_pago_c"));
        return new ClienteVentaResumenDto(
            r.Id,
            r.GetString("name") ?? r.Id,
            status is { } st ? NormalizeStatusLabel(st) : (r.GetString("estado_pago_c") ?? "").ToLowerInvariant(),
            method is { } m ? NormalizeMethodLabel(m.ToString()) : (r.GetString("tipo_pago_c") ?? ""),
            SafeMinorUnits(r, "valor_total_c") ?? 0,
            r.GetBool("facturada_electronicamente_c") ?? false,
            r.GetDateTime("fecha_venta_c") ?? r.GetDateTime("date_entered"),
            commerceId,
            commerceName);
    }
}
