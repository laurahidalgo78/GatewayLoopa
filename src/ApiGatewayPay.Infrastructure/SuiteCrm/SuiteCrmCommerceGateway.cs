using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using Microsoft.Extensions.Logging;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Parametrización del comercio (LP_Parametrizacion). Se llega a ella desde el comercio del token por la relación 1:1
/// accounts_lp_lp_parametrizacion_1 y con el token del usuario: nunca por un id que envíe el cliente.
/// Instancia por petición: el registro se lee una sola vez aunque se pidan parámetros y plantilla.
/// </summary>
public sealed class SuiteCrmCommerceGateway(
    SuiteCrmClientFactory clients, ILoopaSessionStore sessions, ILogger<SuiteCrmCommerceGateway> logger) : ILoopaCommerceGateway
{
    private static readonly string[] SalesModes = ["cobro_rapido", "catalogo_pos", "hibrido"];
    private (string CommerceId, SuiteCrmRecord? Record)? _cached;

    public async Task<CommerceSettings?> GetSettingsAsync(LoopaContext context, CancellationToken ct)
    {
        var record = await ReadAsync(context, ct);
        if (record is null) return null;
        var summary = await ReadSummaryAsync(context, record, ct);
        return Map(context.CommerceId, record, summary);
    }

    public async Task<string?> GetOfflineQrTemplateAsync(LoopaContext context, CancellationToken ct) =>
        (await ReadAsync(context, ct))?.GetString("qr_offline_plantilla_emvco_c");

    private async Task<CommerceSummary?> ReadSummaryAsync(LoopaContext context, SuiteCrmRecord settingsRecord, CancellationToken ct)
    {
        var client = clients.For(context, sessions);
        SuiteCrmRecord? account = null;
        try
        {
            account = await client.GetAsync(LoopaModule.Comercios, context.CommerceId, ct);
        }
        catch (AppException ex) when (ex.Kind is ErrorKind.Forbidden or ErrorKind.NotFound)
        {
        }

        string? slug = null;
        try
        {
            var profiles = (await client.ListAsync(LoopaModule.PerfilEmpresa,
                new SuiteCrmQuery().Where("account_id_c", SuiteCrmOperator.Eq, context.CommerceId).Page(1, 1), ct)).Items;
            slug = profiles.FirstOrDefault()?.GetString("slug_url_c");
        }
        catch (AppException)
        {
        }
        catch (SuiteCrmContractException)
        {
        }

        var nombre = account?.GetString("name") ?? settingsRecord.GetString("accounts_lp_lp_parametrizacion_1_name") ?? "";
        if (account is null && string.IsNullOrWhiteSpace(nombre)) return null;

        return new CommerceSummary(
            nombre,
            account?.GetString("razon_social_c"),
            account?.GetKey("tipo_identificacion_c"),
            account?.GetString("numero_identificacion_c"),
            account?.GetString("digito_verificacion_c"),
            account?.GetKey("regimen_tributario_c"),
            account?.GetKey("estado_comercio_c"),
            account?.GetString("whatsapp_comercial_c"),
            account?.GetString("billing_address_city"),
            account?.GetString("phone_office"),
            account?.GetString("email1"),
            settingsRecord.GetString("ubicacion_direccion_c"),
            slug);
    }

    private async Task<SuiteCrmRecord?> ReadAsync(LoopaContext context, CancellationToken ct)
    {
        if (_cached is { } cached && cached.CommerceId == context.CommerceId) return cached.Record;
        var client = clients.For(context, sessions);
        var related = await client.ListRelatedAsync(LoopaRelationship.ComercioParametrizacion, context.CommerceId, ct);
        if (related.Count > 1) throw new SuiteCrmContractException("El comercio tiene más de una parametrización (la relación es 1:1).");
        var record = related.Count == 0 ? null : await client.GetAsync(LoopaModule.Parametrizacion, related[0].Id, ct);
        _cached = (context.CommerceId, record);
        return record;
    }

    /// <summary>Lista blanca de campos: openpay_private_key_c, fe_credenciales_api_c y la plantilla nunca se mapean aquí.</summary>
    private CommerceSettings Map(string commerceId, SuiteCrmRecord r, CommerceSummary? summary) => new(
        commerceId,
        new PaymentGatewaySettings(Flag(r, "openpay_habilitado_c"), r.GetString("openpay_merchant_id_c"), r.GetString("openpay_public_key_c"),
            r.GetKey("openpay_ambiente_c"), MaskBrebKey(r.GetString("llave_breb_comercio_c"))),
        new InvoicingSettings(Flag(r, "fe_habilitada_c"), r.GetKey("fe_proveedor_tecnologico_c"), r.GetString("fe_prefijo_c"),
            r.GetString("fe_resolucion_numero_c"), r.GetInteger("fe_rango_inicial_c"), r.GetInteger("fe_rango_final_c"), r.GetDate("fe_vigencia_hasta_c")),
        new SalesSettings(Flag(r, "visual_productos_activa_c"), Flag(r, "control_inventario_c"), SalesMode(r),
            Flag(r, "habilitar_propinas_c"), Flag(r, "habilitar_descuentos_c")),
        new AiSettings(Flag(r, "ia_habilitada_c"), r.GetKey("ia_proveedor_c"), r.GetInteger("ia_cuota_mensual_c"), Flag(r, "ia_asistente_catalogo_c")),
        new OfflineSettings(Flag(r, "offline_habilitado_c"), r.GetKeys("qr_offline_medios_habilitados_c"), r.GetMinorUnits("limite_monto_offline_c")),
        new PlanSettings(r.GetKey("tipo_negocio_c"), r.GetKey("plan_adquirido_c"), r.GetDate("fecha_vencimiento_plan_c")),
        summary);

    /// <summary>Una capacidad sin valor se considera desactivada.</summary>
    private static bool Flag(SuiteCrmRecord r, string field) => r.GetBool(field) ?? false;

    private string? SalesMode(SuiteCrmRecord r)
    {
        var mode = r.GetKey("visual_ventas_modo_c");
        if (mode is null || SalesModes.Contains(mode)) return mode;
        logger.LogWarning("Modo de ventas desconocido en la parametrización {SettingsId}: {Mode}", r.Id, mode);
        return null;
    }

    private static string? MaskBrebKey(string? key) => key switch
    {
        null => null,
        _ when key.Contains('@') && !key.StartsWith('@') => Masking.MaskEmail(key),
        _ => Masking.MaskAccount(key),
    };
}
