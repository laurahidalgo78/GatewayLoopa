using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.SuiteCrm;

namespace ApiGatewayPay.Tests.Unit;

public class LoopaProductServiceTests
{
    private static readonly LoopaContext Context = new(Guid.NewGuid(), "u-admin", "acc-1");
    private static readonly ProductDraft Draft = new("Pan", null, ProductType.Good, 100_000, null, 19m, null, TracksStock: false, Active: true);

    [Fact]
    public async Task Inventory_control_requires_stock()
    {
        var ex = await Assert.ThrowsAsync<AppException>(() => new LoopaProductService(new FakeProducts()).CreateAsync(Context, Draft with { TracksStock = true }, default));
        Assert.Equal("stock_required", ex.Code);
    }

    [Fact]
    public async Task Tax_percentage_admits_two_decimals_at_most()
    {
        var ex = await Assert.ThrowsAsync<AppException>(() => new LoopaProductService(new FakeProducts()).CreateAsync(Context, Draft with { TaxPercentage = 19.125m }, default));
        Assert.Equal("invalid_tax_percentage", ex.Code);
    }

    [Fact]
    public async Task A_product_of_another_commerce_is_never_updated()
    {
        var products = new FakeProducts();
        var ex = await Assert.ThrowsAsync<AppException>(() => new LoopaProductService(products).UpdateAsync(Context, "ajeno", Draft, default));
        Assert.Equal((ErrorKind.NotFound, "product_not_found"), (ex.Kind, ex.Code));
        Assert.Equal(0, products.Updates);
    }

    [Fact]
    public async Task An_update_returns_the_product_as_stored()
    {
        var products = new FakeProducts();
        var updated = await new LoopaProductService(products).UpdateAsync(Context, "propio", Draft, default);
        Assert.Equal(("propio", 1), (updated.Id, products.Updates));
    }

    private sealed class FakeProducts : ILoopaProductGateway
    {
        public int Updates { get; private set; }

        public Task<ProductPage> ListAsync(LoopaContext context, int page, int pageSize, bool? active, CancellationToken ct) =>
            Task.FromResult(new ProductPage([], page, false, null));

        public Task<Product?> GetAsync(LoopaContext context, string productId, CancellationToken ct) => Task.FromResult(productId == "propio"
            ? new Product("propio", "Pan", null, ProductType.Good, 100_000, null, 19m, null, false, true)
            : null);

        public Task<Product> CreateAsync(LoopaContext context, ProductDraft draft, CancellationToken ct) =>
            Task.FromResult(new Product("nuevo", draft.Name, draft.Sku, draft.Type, draft.PriceMinor, draft.CostMinor, draft.TaxPercentage, draft.Stock, draft.TracksStock, draft.Active));

        public Task UpdateAsync(LoopaContext context, string productId, ProductDraft draft, CancellationToken ct)
        {
            Updates++;
            return Task.CompletedTask;
        }
    }
}

public class LoopaPublicProfileServiceTests
{
    [Theory]
    [InlineData("Panaderia")]
    [InlineData("-inicio")]
    [InlineData("fin-")]
    [InlineData("con espacio")]
    [InlineData("../admin")]
    [InlineData("")]
    public async Task Malformed_slugs_never_reach_the_backend(string slug)
    {
        var profiles = new FakeProfiles();
        var ex = await Assert.ThrowsAsync<AppException>(() => new LoopaPublicProfileService(profiles).GetAsync(slug, default));
        Assert.Equal("profile_not_found", ex.Code);
        Assert.Equal(0, profiles.Calls);
    }

    [Fact]
    public async Task Missing_profiles_are_not_found() =>
        Assert.Equal("profile_not_found", (await Assert.ThrowsAsync<AppException>(() => new LoopaPublicProfileService(new FakeProfiles()).GetAsync("panaderia-la-espiga", default))).Code);

    private sealed class FakeProfiles : ILoopaPublicProfileGateway
    {
        public int Calls { get; private set; }

        public Task<PublicProfile?> FindPublishedAsync(string slug, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<PublicProfile?>(null);
        }
    }
}

public class SuiteCrmCatalogMappingTests
{
    [Fact]
    public void Product_drafts_become_suitecrm_attributes_without_a_commerce()
    {
        var attributes = SuiteCrmProducts.ToAttributes(new ProductDraft("Asesoría", "AS-1", ProductType.Service, 1_250_050, 800_000, 19m, null, false, true), "porcentaje_iva_c");
        Assert.Equal(("Service", 12500.50m, 8000m, 19m), (attributes["type"], attributes["price"], attributes["cost"], attributes["porcentaje_iva_c"]));
        Assert.False(attributes.ContainsKey("account_id_c")); // solo la creación lo agrega, desde el contexto
    }

    [Fact]
    public void Without_a_tax_field_in_suitecrm_only_untaxed_products_are_accepted_and_read_with_zero()
    {
        var untaxed = new ProductDraft("Pan", "PAN-1", ProductType.Good, 300_000, null, 0m, 10, true, true);
        Assert.DoesNotContain("porcentaje_iva_c", SuiteCrmProducts.ToAttributes(untaxed, taxField: null).Keys);

        var taxed = untaxed with { TaxPercentage = 19m };
        Assert.Equal("product_tax_unavailable", Assert.Throws<AppException>(() => SuiteCrmProducts.ToAttributes(taxed, taxField: null)).Code);

        var record = new SuiteCrmRecord("AOS_Products", "p1", new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["porcentaje_iva_c"] = System.Text.Json.JsonDocument.Parse("\"19.00\"").RootElement,
        });
        Assert.Equal((0m, 19m), (SuiteCrmProducts.TaxPercentage(record, taxField: null), SuiteCrmProducts.TaxPercentage(record, "porcentaje_iva_c")));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("tax_c", "tax_c")]
    [InlineData("porcentaje_iva_c", "porcentaje_iva_c")]
    public void The_product_tax_field_is_configurable(string configured, string? expected) =>
        Assert.Equal(expected, new SuiteCrmCatalog(new SuiteCrmOptions { ProductTaxField = configured }).ProductTaxField);

    [Fact]
    public void An_invalid_product_tax_field_stops_the_startup() =>
        Assert.Throws<InvalidOperationException>(() => new SuiteCrmCatalog(new SuiteCrmOptions { ProductTaxField = "iva&filter[x]" }));

    [Theory]
    [InlineData("", null)]
    [InlineData("product_id_c", "product_id_c")]
    public void The_sale_item_product_field_is_configurable(string configured, string? expected) =>
        Assert.Equal(expected, new SuiteCrmCatalog(new SuiteCrmOptions { SaleItemProductField = configured }).SaleItemProductField);

    [Fact]
    public void An_invalid_sale_item_product_field_stops_the_startup() =>
        Assert.Throws<InvalidOperationException>(() => new SuiteCrmCatalog(new SuiteCrmOptions { SaleItemProductField = "producto]" }));

    /// <summary>Regresión: el contrato envía "type" (Good/Service) como atributo de AOS_Products.</summary>
    [Fact]
    public void Type_is_a_valid_attribute_name_as_in_the_contract() =>
        Assert.Equal("""{"data":{"type":"AOS_Products","attributes":{"type":"Good"}}}""",
            System.Text.Encoding.UTF8.GetString(JsonApi.WriteResource("AOS_Products", null, new Dictionary<string, object?> { ["type"] = "Good" })));

    [Theory]
    [InlineData("https://cdn.loopa.example/logo.png", "https://cdn.loopa.example/logo.png")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("data:image/png;base64,AAAA", null)]
    [InlineData("http://cdn.loopa.example/logo.png", null)]
    [InlineData("https://usuario:clave@cdn.loopa.example/logo.png", null)]
    [InlineData("/relativa.png", null)]
    [InlineData(null, null)]
    public void Only_absolute_https_urls_reach_the_public_page(string? value, string? expected) =>
        Assert.Equal(expected, SuiteCrmPublicProfileGateway.SafeUrl(value));

    [Theory]
    [InlineData("""["https://a.example/1.png","http://b.example/2.png","javascript:x"]""", new[] { "https://a.example/1.png" })]
    [InlineData("""[{"url":"https://a.example/1.png"},{"url":"https://a.example/1.png"}]""", new[] { "https://a.example/1.png" })]
    [InlineData("[&quot;https://a.example/1.png&quot;]", new[] { "https://a.example/1.png" })]
    [InlineData("no es json", new string[0])]
    [InlineData("""{"url":"https://a.example/1.png"}""", new string[0])]
    public void Gallery_json_is_parsed_defensively(string json, string[] expected) =>
        Assert.Equal(expected, SuiteCrmPublicProfileGateway.Gallery(json));

    [Theory]
    [InlineData("57 300 123 4567", "573001234567")]
    [InlineData("+57 (300) 123-4567", "573001234567")]
    [InlineData("llámame", null)]
    [InlineData("123", null)]
    public void Whatsapp_numbers_are_normalized(string value, string? expected) =>
        Assert.Equal(expected, SuiteCrmPublicProfileGateway.WhatsApp(value));
}
