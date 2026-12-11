using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Administración de AOS_Products con el token del usuario (SuiteCRM aplica además sus roles y grupos). El comercio sale
/// siempre del contexto: se filtra por account_id_c al leer y se asigna al crear; nunca lo envía el cliente.
/// </summary>
public sealed class SuiteCrmProductGateway(SuiteCrmClientFactory clients, ILoopaSessionStore sessions) : ILoopaProductGateway
{
    public async Task<ProductPage> ListAsync(LoopaContext context, int page, int pageSize, bool? active, CancellationToken ct)
    {
        var query = new SuiteCrmQuery().Where(SuiteCrmProducts.CommerceField, SuiteCrmOperator.Eq, context.CommerceId);
        if (active is { } value) query.Where(SuiteCrmProducts.ActiveField, SuiteCrmOperator.Eq, value);
        var result = await Client(context).ListAsync(LoopaModule.Productos, query.Page(page, pageSize), ct);
        return new ProductPage(result.Items.Select(r => SuiteCrmProducts.ToProduct(r, TaxField)).ToList(), result.PageNumber, result.HasNext, result.TotalPages);
    }

    public async Task<Product?> GetAsync(LoopaContext context, string productId, CancellationToken ct)
    {
        var record = await Client(context).GetAsync(LoopaModule.Productos, productId, ct);
        return record?.GetString(SuiteCrmProducts.CommerceField) == context.CommerceId ? SuiteCrmProducts.ToProduct(record!, TaxField) : null;
    }

    public async Task<Product> CreateAsync(LoopaContext context, ProductDraft draft, CancellationToken ct)
    {
        var attributes = SuiteCrmProducts.ToAttributes(draft, TaxField);
        attributes[SuiteCrmProducts.CommerceField] = context.CommerceId;
        return SuiteCrmProducts.ToProduct(await Client(context).CreateAsync(LoopaModule.Productos, attributes, ct), TaxField);
    }

    public Task UpdateAsync(LoopaContext context, string productId, ProductDraft draft, CancellationToken ct) =>
        Client(context).UpdateAsync(LoopaModule.Productos, productId, SuiteCrmProducts.ToAttributes(draft, TaxField), ct);

    private ISuiteCrmClient Client(LoopaContext context) => clients.For(context, sessions);

    private string? TaxField => clients.Catalog.ProductTaxField;
}
