using System.Text.RegularExpressions;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Core.UseCases.Loopa;

/// <summary>Catálogo del comercio (documento técnico §6: GET / POST / PUT /api/v1/productos, filtrado por comercio).</summary>
public sealed class LoopaProductService(ILoopaProductGateway products)
{
    public Task<ProductPage> ListAsync(LoopaContext context, int page, int pageSize, bool? active, CancellationToken ct) =>
        products.ListAsync(context, page, pageSize, active, ct);

    public Task<Product> CreateAsync(LoopaContext context, ProductDraft draft, CancellationToken ct)
    {
        Validate(draft);
        return products.CreateAsync(context, draft, ct);
    }

    public async Task<Product> UpdateAsync(LoopaContext context, string productId, ProductDraft draft, CancellationToken ct)
    {
        Validate(draft);
        // Anti-BOLA: un producto de otro comercio responde igual que uno inexistente.
        _ = await products.GetAsync(context, productId, ct) ?? throw NotFound();
        await products.UpdateAsync(context, productId, draft, ct);
        return await products.GetAsync(context, productId, ct) ?? throw NotFound();
    }

    private static void Validate(ProductDraft draft)
    {
        if (draft.TracksStock && draft.Stock is null)
            throw AppException.Validation("stock_required", "Un producto con control de inventario necesita stock.");
        if (decimal.Round(draft.TaxPercentage, 2) != draft.TaxPercentage)
            throw AppException.Validation("invalid_tax_percentage", "El porcentaje de IVA admite como máximo 2 decimales.");
    }

    private static AppException NotFound() => AppException.NotFound("product_not_found", "Producto no encontrado.");
}

/// <summary>Micrositio público del comercio (documento técnico §6: GET /api/public/v1/perfil/{slug}, sin autenticación).</summary>
public sealed partial class LoopaPublicProfileService(ILoopaPublicProfileGateway profiles)
{
    public async Task<PublicProfile> GetAsync(string slug, CancellationToken ct)
    {
        // Un slug con formato inválido responde igual que uno inexistente, y nunca llega al backend.
        if (!Slug().IsMatch(slug)) throw NotFound();
        return await profiles.FindPublishedAsync(slug, ct) ?? throw NotFound();
    }

    private static AppException NotFound() => AppException.NotFound("profile_not_found", "Perfil no encontrado.");

    /// <summary>Identificador amigable (p. ej. panaderia-la-espiga): minúsculas, dígitos y guiones.</summary>
    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$")]
    private static partial Regex Slug();
}
