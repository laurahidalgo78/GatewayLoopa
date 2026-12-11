using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Micrositio público. Al ser anónimo no hay token de usuario: se lee con la cuenta de servicio y todo el filtrado lo hace
/// el gateway (slug exacto, perfil publicado, lista blanca de campos, solo URLs https). Datos: LP_PerfilEmpresa, el comercio
/// (Accounts), el bloque de perfil de LP_Parametrizacion y, si el perfil lo permite, los productos activos.
/// </summary>
public sealed partial class SuiteCrmPublicProfileGateway(
    SuiteCrmClientFactory clients, IMemoryCache cache, IOptionsMonitor<LoopaOptions> options, ILogger<SuiteCrmPublicProfileGateway> logger)
    : ILoopaPublicProfileGateway
{
    private const int MaxGalleryImages = 20;
    private const int MaxTextLength = 2000;

    public async Task<PublicProfile?> FindPublishedAsync(string slug, CancellationToken ct)
    {
        var key = "loopa-public-profile:" + slug;
        if (cache.TryGetValue(key, out PublicProfile? cached)) return cached;
        var profile = await LoadAsync(slug, ct);
        // Solo se cachean perfiles publicados (conjunto acotado): slugs inventados no llenan la memoria.
        if (profile is not null) cache.Set(key, profile, TimeSpan.FromSeconds(options.CurrentValue.PublicProfile.CacheSeconds));
        return profile;
    }

    private async Task<PublicProfile?> LoadAsync(string slug, CancellationToken ct)
    {
        var client = clients.ForService();
        var matches = (await client.ListAsync(LoopaModule.PerfilEmpresa,
            new SuiteCrmQuery().Where("slug_url_c", SuiteCrmOperator.Eq, slug).Page(1, 2), ct)).Items;
        if (matches.Count > 1) logger.LogWarning("El slug {Slug} está asignado a varios perfiles; no se publica", slug);
        if (matches.Count != 1 || matches[0].GetBool("publicado_c") != true) return null;

        var profile = matches[0];
        if (profile.GetString("account_id_c") is not { } commerceId || !JsonApi.IsValidId(commerceId)) return null;
        var account = await client.GetAsync(LoopaModule.Comercios, commerceId, ct);
        if (account is null) return null;
        var settings = await ReadSettingsAsync(client, commerceId, ct);

        IReadOnlyList<PublicProduct>? products = null;
        if (profile.GetBool("mostrar_productos_c") == true)
        {
            var (records, _) = await SuiteCrmProducts.ListActiveAsync(client, commerceId, options.CurrentValue.PublicProfile.MaxProducts, ct);
            products = records.Select(r => new PublicProduct(r.GetString("name") ?? "", Text(r.GetString("description")),
                SuiteCrmProducts.Type(r), r.GetMinorUnits("price"))).ToList();
        }

        return new PublicProfile(
            slug, account.GetString("name") ?? "", settings?.GetKey("tipo_negocio_c"),
            Text(settings?.GetString("descripcion_negocio_c")), Text(settings?.GetString("servicios_descripcion_c")), Location(settings),
            SafeUrl(settings?.GetString("logo_url_c")), SafeUrl(settings?.GetString("banner_url_c")), Gallery(settings?.GetString("imagenes_galeria_json_c")),
            WhatsApp(account.GetString("whatsapp_comercial_c")), SafeUrl(profile.GetString("enlace_pagina_c")), SafeUrl(profile.GetString("qr_micrositio_url_c")),
            profile.GetBool("permitir_pago_qr_web_c") ?? false, products);
    }

    private static async Task<SuiteCrmRecord?> ReadSettingsAsync(ISuiteCrmClient client, string commerceId, CancellationToken ct)
    {
        var related = await client.ListRelatedAsync(LoopaRelationship.ComercioParametrizacion, commerceId, ct);
        if (related.Count > 1) throw new SuiteCrmContractException("El comercio tiene más de una parametrización (la relación es 1:1).");
        return related.Count == 0 ? null : await client.GetAsync(LoopaModule.Parametrizacion, related[0].Id, ct);
    }

    private static PublicLocation? Location(SuiteCrmRecord? settings)
    {
        if (settings is null) return null;
        var latitude = settings.GetDecimal("ubicacion_latitud_c") is { } lat && lat is >= -90 and <= 90 ? lat : (decimal?)null;
        var longitude = settings.GetDecimal("ubicacion_longitud_c") is { } lng && lng is >= -180 and <= 180 ? lng : (decimal?)null;
        var location = new PublicLocation(Text(settings.GetString("ubicacion_direccion_c")), latitude, longitude, SafeUrl(settings.GetString("ubicacion_maps_url_c")));
        return location == new PublicLocation(null, null, null, null) ? null : location;
    }

    /// <summary>Solo URLs https absolutas: un "javascript:", "data:" o http guardado en SuiteCRM nunca llega a la página pública.</summary>
    internal static string? SafeUrl(string? value) =>
        value is { Length: <= 2048 } && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) ? uri.AbsoluteUri : null;

    /// <summary>imagenes_galeria_json_c: arreglo JSON de URLs (o de objetos con "url"). SuiteCRM puede guardarlo con entidades HTML.</summary>
    internal static IReadOnlyList<string> Gallery(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(WebUtility.HtmlDecode(json), new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            return document.RootElement.EnumerateArray()
                .Select(e => e.ValueKind switch
                {
                    JsonValueKind.String => e.GetString(),
                    JsonValueKind.Object when e.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String => url.GetString(),
                    _ => null,
                })
                .Select(SafeUrl).OfType<string>().Distinct().Take(MaxGalleryImages).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Número para el botón de WhatsApp (solo dígitos, con indicativo).</summary>
    internal static string? WhatsApp(string? value)
    {
        var digits = value is null ? "" : PhoneSeparators().Replace(value, "");
        return PhoneNumber().IsMatch(digits) ? digits.TrimStart('+') : null;
    }

    private static string? Text(string? value) => value is null ? null : value.Length <= MaxTextLength ? value : value[..MaxTextLength];

    [GeneratedRegex(@"[\s().-]")]
    private static partial Regex PhoneSeparators();

    [GeneratedRegex(@"^\+?[0-9]{7,15}$")]
    private static partial Regex PhoneNumber();
}
