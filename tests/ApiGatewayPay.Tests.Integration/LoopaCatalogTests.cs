using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ApiGatewayPay.Tests.Integration;

public class LoopaProductTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    private static readonly object NewProduct = new { nombre = "Croissant de mantequilla", tipo = "bien", precioMinor = 450_000, porcentajeIva = 19, controlaStock = false };

    [Fact]
    public async Task Products_are_listed_only_for_the_token_commerce_and_cost_is_hidden_from_cashiers()
    {
        var cashier = await (await (await factory.AsAsync("cajero@espiga")).GetAsync("/api/v1/productos")).JsonAsync();
        var items = cashier.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(new[] { "prod-cafe", "prod-inactivo" }, items.Select(i => i.GetProperty("id").GetString())); // el ajeno se descarta
        var cafe = items[0];
        Assert.Equal(("bien", 1_750_000L, 19m), (cafe.GetProperty("tipo").GetString(), cafe.GetProperty("precioMinor").GetInt64(), cafe.GetProperty("porcentajeIva").GetDecimal()));
        Assert.Equal(JsonValueKind.Null, cafe.GetProperty("costoMinor").ValueKind); // el costo revela el margen

        var admin = await (await (await factory.AsAsync("admin@espiga")).GetAsync("/api/v1/productos")).JsonAsync();
        Assert.Equal(1_000_000L, admin.GetProperty("items")[0].GetProperty("costoMinor").GetInt64());

        Assert.All(factory.SuiteCrm.Calls.Where(c => c.Path.StartsWith("/Api/V8/module/AOS_Products", StringComparison.Ordinal)),
            c => Assert.NotEqual(FakeSuiteCrm.ServiceToken, c.Token)); // siempre con el token del usuario
    }

    [Fact]
    public async Task Cashiers_cannot_create_products()
    {
        var response = await (await factory.AsAsync("cajero@espiga")).PostAsJsonAsync("/api/v1/productos", NewProduct);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("insufficient_scope", await response.CodeAsync());
    }

    [Fact]
    public async Task A_new_product_belongs_to_the_token_commerce()
    {
        var response = await (await factory.AsAsync("admin@espiga")).PostAsJsonAsync("/api/v1/productos", NewProduct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal((FakeSuiteCrm.CreatedId, "bien", 450_000L), (body.GetProperty("id").GetString(), body.GetProperty("tipo").GetString(), body.GetProperty("precioMinor").GetInt64()));

        var write = factory.SuiteCrm.Calls.Last(c => c.Method == "POST");
        Assert.Equal(FakeSuiteCrm.UserToken("u-admin"), write.Token);
        var data = JsonDocument.Parse(write.Body!).RootElement.GetProperty("data");
        Assert.Equal("AOS_Products", data.GetProperty("type").GetString());
        var attributes = data.GetProperty("attributes");
        Assert.Equal(LoopaApiFactory.AccountId, attributes.GetProperty("account_id_c").GetString());
        Assert.Equal(("Good", 4500m, 19m, 1), (attributes.GetProperty("type").GetString(), attributes.GetProperty("price").GetDecimal(),
            attributes.GetProperty("porcentaje_iva_c").GetDecimal(), attributes.GetProperty("activo_c").GetInt32()));
    }

    [Theory]
    [InlineData("account_id_c")]
    [InlineData("comercioId")]
    public async Task The_client_cannot_choose_the_commerce(string field)
    {
        var body = new Dictionary<string, object> { ["nombre"] = "X", ["tipo"] = "bien", ["precioMinor"] = 100, ["porcentajeIva"] = 0, [field] = "otro-comercio" };
        var response = await (await factory.AsAsync("admin@espiga")).PostAsJsonAsync("/api/v1/productos", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_product_of_another_commerce_cannot_be_updated()
    {
        var patches = factory.SuiteCrm.Calls.Count(c => c.Method == "PATCH");
        var response = await (await factory.AsAsync("admin@espiga")).PutAsJsonAsync("/api/v1/productos/prod-ajeno", NewProduct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("product_not_found", await response.CodeAsync());
        Assert.Equal(patches, factory.SuiteCrm.Calls.Count(c => c.Method == "PATCH"));
    }

    [Fact]
    public async Task An_own_product_is_replaced_without_touching_its_commerce()
    {
        var response = await (await factory.AsAsync("admin@espiga")).PutAsJsonAsync("/api/v1/productos/prod-cafe",
            new { nombre = "Café Huila 300g", tipo = "bien", precioMinor = 1_800_000, porcentajeIva = 19, stock = 44, controlaStock = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var data = JsonDocument.Parse(factory.SuiteCrm.Calls.Last(c => c.Method == "PATCH").Body!).RootElement.GetProperty("data");
        Assert.Equal("prod-cafe", data.GetProperty("id").GetString());
        Assert.Equal((18000m, 44), (data.GetProperty("attributes").GetProperty("price").GetDecimal(), data.GetProperty("attributes").GetProperty("stock_actual_c").GetInt32()));
        Assert.False(data.GetProperty("attributes").TryGetProperty("account_id_c", out _));
    }

    [Theory]
    [InlineData("""{"nombre":"Pan","tipo":"bien","precioMinor":100,"porcentajeIva":0,"controlaStock":true}""", "stock_required")]
    [InlineData("""{"nombre":"Pan","tipo":"otro","precioMinor":100,"porcentajeIva":0}""", "validation_failed")]
    [InlineData("""{"nombre":"<script>alert(1)</script>","tipo":"bien","precioMinor":100,"porcentajeIva":0}""", "validation_failed")]
    [InlineData("""{"nombre":"Pan","tipo":"bien","porcentajeIva":0}""", "validation_failed")]
    [InlineData("""{"nombre":"Pan","tipo":"bien","precioMinor":100,"porcentajeIva":19.123}""", "invalid_tax_percentage")]
    public async Task Product_data_is_validated(string json, string code)
    {
        var response = await (await factory.AsAsync("admin@espiga")).PostRawAsync("/api/v1/productos", json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, await response.CodeAsync());
    }
}

public class LoopaPublicProfileTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    private const string Url = "/api/public/v1/perfil/panaderia-la-espiga";

    [Fact]
    public async Task A_published_profile_is_served_without_authentication_and_only_with_presentation_data()
    {
        var response = await factory.Anonymous().GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.JsonAsync();

        Assert.Equal(("Panadería La Espiga", "restaurante_cafe", "573105550101"),
            (body.GetProperty("nombre").GetString(), body.GetProperty("tipoNegocio").GetString(), body.GetProperty("whatsapp").GetString()));
        Assert.Equal(4.6560m, body.GetProperty("ubicacion").GetProperty("latitud").GetDecimal());
        Assert.Equal("https://cdn.loopa.example/espiga/logo.png", body.GetProperty("logoUrl").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("bannerUrl").ValueKind);                          // javascript: descartado
        Assert.Equal(new[] { "https://cdn.loopa.example/espiga/1.png" }, body.GetProperty("galeria").EnumerateArray().Select(g => g.GetString())); // http descartado
        Assert.True(body.GetProperty("pagoQrHabilitado").GetBoolean());

        var producto = Assert.Single(body.GetProperty("productos").EnumerateArray()); // solo activos y del comercio
        Assert.Equal(("Café Huila 300g", 1_750_000L), (producto.GetProperty("nombre").GetString(), producto.GetProperty("precioMinor").GetInt64()));
        Assert.Equal(new[] { "nombre", "descripcion", "tipo", "precioMinor" }, producto.EnumerateObject().Select(p => p.Name));

        var raw = await response.Content.ReadAsStringAsync();
        foreach (var secret in new[] { "SECRETO", "PLANTILLA-EMVCO", "3001234567", LoopaApiFactory.AccountId, LoopaApiFactory.SecurityGroupId, "javascript" })
            Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
        Assert.All(factory.SuiteCrm.Calls, c => Assert.Equal(FakeSuiteCrm.ServiceToken, c.Token)); // anónimo: cuenta de servicio
    }

    [Theory]
    [InlineData("no-existe")]
    [InlineData("perfil-oculto")]   // existe pero no está publicado
    [InlineData("MAYUSCULAS")]
    [InlineData("con_guion_bajo")]
    public async Task Unknown_unpublished_or_malformed_slugs_are_not_found(string slug)
    {
        var response = await factory.Anonymous().GetAsync($"/api/public/v1/perfil/{slug}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("profile_not_found", await response.CodeAsync());
    }

    [Fact]
    public async Task Published_profiles_are_served_from_cache()
    {
        int ProfileReads() => factory.SuiteCrm.Calls.Count(c => c.Path == "/Api/V8/module/LP_LP_PerfilEmpresa");
        var before = ProfileReads();
        Assert.Equal(HttpStatusCode.OK, (await factory.Anonymous().GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await factory.Anonymous().GetAsync(Url)).StatusCode);
        Assert.True(ProfileReads() - before <= 1);
    }
}
