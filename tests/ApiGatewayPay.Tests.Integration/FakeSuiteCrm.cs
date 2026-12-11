using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using ApiGatewayPay.Infrastructure.Crypto;

namespace ApiGatewayPay.Tests.Integration;

/// <summary>
/// SuiteCRM simulado a nivel HTTP:
/// - grants OAuth2 y permisos propios de SuiteCRM (roles y grupos), que el gateway no conoce: el cajero no crea productos ni
///   ve la tesorería y un usuario de otro comercio no ve La Espiga; el gateway solo transmite el 403;
/// - comercio, parametrización con secretos que nunca deben salir del gateway, perfiles públicos y catálogo con productos
///   ajenos o inactivos que el gateway debe descartar;
/// - alta, edición y borrado de registros, y vínculos entre ellos (relaciones), que se leen desde ambos extremos;
/// - como la instancia real, LP_LP_Ventas no tiene account_id_c (el comercio de una venta es el de accounts_lp_lp_ventas_1),
///   y LP_LP_VentaItems y LP_LP_Pagos no tienen venta_id_c (se vinculan a la venta por relación).
/// Registra qué token usó cada llamada: así se verifica qué datos se leen con el token del usuario y cuáles con la cuenta de servicio.
/// </summary>
public sealed class FakeSuiteCrm
{
    public const string SalesRelationship = "accounts_lp_lp_ventas_1";
    public const string Password = "Clave-Correcta-1";
    public const string ServiceToken = "svc-token";
    public const string CreatedId = "prod-nuevo";
    private const string VndApi = "application/vnd.api+json";
    private const string AccountPath = $"/Api/V8/module/Accounts/{LoopaApiFactory.AccountId}";
    private const string SettingsRelationshipPath = $"{AccountPath}/relationships/accounts_lp_lp_parametrizacion_1";

    private static readonly Dictionary<string, string> Users = new()
    {
        ["cajero@espiga"] = "u-cajero",
        ["admin@espiga"] = "u-admin",
        ["externo@otro"] = "u-externo",
    };

    private readonly ConcurrentQueue<SuiteCrmCall> _calls = new();
    private readonly ConcurrentDictionary<string, JsonObject> _records = new();
    private readonly ConcurrentDictionary<string, bool> _failingCreates = new();
    private readonly ConcurrentDictionary<(string Name, string From, string To), bool> _links = new()
    {
        [(SalesRelationship, "Accounts/otro-comercio", "LP_LP_Ventas/venta-ajena")] = true,
    };
    private int _tokenRequests;
    private int _ids;

    public int TokenRequests => Volatile.Read(ref _tokenRequests);

    /// <summary>true si el gateway vinculó los dos registros ("Módulo/id") con esa relación.</summary>
    public bool IsLinked(string relationship, string from, string to) => _links.ContainsKey((relationship, from, to));

    /// <summary>Registros guardados que el gateway vinculó a <paramref name="from"/> ("Módulo/id") con esa relación.</summary>
    public IReadOnlyList<JsonObject> Linked(string relationship, string from) =>
        [.. _links.Keys.Where(l => l.Name == relationship && l.From == from).Select(l => l.To.Split('/'))
            .Select(to => Record(to[0], to[1])).OfType<JsonObject>()];

    public IReadOnlyList<SuiteCrmCall> Calls => [.. _calls];

    /// <summary>Registros creados o editados por el gateway, por módulo (incluye los atributos acumulados de cada PATCH).</summary>
    public IReadOnlyList<JsonObject> Records(string type) =>
        [.. _records.Where(r => r.Key.StartsWith(type + "/", StringComparison.Ordinal)).Select(r => r.Value)];

    public JsonObject? Record(string type, string id) => _records.TryGetValue($"{type}/{id}", out var record) ? record : null;

    /// <summary>Hace fallar (503) las altas de un módulo, para probar la compensación.</summary>
    public void FailCreatesOf(string type, bool fail)
    {
        if (fail) _failingCreates[type] = true;
        else _failingCreates.TryRemove(type, out _);
    }

    public static string UserToken(string userId) =>
        "eyJhbGciOiJSUzI1NiJ9." + Base64Url.Encode(Encoding.UTF8.GetBytes($$"""{"sub":"{{userId}}"}""")) + ".firma";

    private async Task<HttpResponseMessage> RouteAsync(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
        if (path == "/Api/access_token")
        {
            Interlocked.Increment(ref _tokenRequests);
            return Token(JsonDocument.Parse(body!).RootElement);
        }

        var token = request.Headers.Authorization?.Parameter;
        _calls.Enqueue(new SuiteCrmCall(request.Method.Method, path, token, body));
        if (token != ServiceToken && !Users.Values.Any(id => UserToken(id) == token))
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        if (DeniedBySuiteCrm(request.Method.Method, path, token, body))
            return Json(HttpStatusCode.Forbidden, """{"errors":[{"status":"403","title":"Access Denied"}]}""", VndApi);

        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        // Como el SuiteCRM real: solo acepta filter[campo][eq]=valor (sintaxis OperatorKey).
        if (query.AllKeys.OfType<string>().Any(k => k.EndsWith("][operator]", StringComparison.Ordinal) || k.EndsWith("][value]", StringComparison.Ordinal)))
            return Json(HttpStatusCode.BadRequest, """{"errors":{"status":400,"title":null,"detail":"Filter operator operator is invalid"}}""", VndApi);
        return (request.Method.Method, path) switch
        {
            ("GET", AccountPath) => Data(Account),
            ("GET", "/Api/V8/module/Accounts") => Data(token == UserToken("u-externo") ? "[]" : $"[{Account}]"),
            ("GET", SettingsRelationshipPath) => Data("""[{"type":"LP_LP_Parametrizacion","id":"par-espiga"}]"""),
            ("GET", "/Api/V8/module/LP_LP_Parametrizacion/par-espiga") => Data(Settings),
            ("GET", "/Api/V8/module/LP_LP_PerfilEmpresa") => Data(Profiles(query["filter[slug_url_c][eq]"])),
            ("GET", "/Api/V8/module/AOS_Products") => Data($"[{Cafe},{ForeignProduct},{InactiveProduct}]"),
            ("GET", "/Api/V8/module/AOS_Products/prod-cafe") => Data(Cafe),
            ("GET", "/Api/V8/module/AOS_Products/prod-ajeno") => Data(ForeignProduct),
            ("GET", "/Api/V8/module/LP_LP_Ventas") => Data(Filtered("LP_LP_Ventas", query)),
            ("GET", "/Api/V8/module/LP_LP_Pagos") => Data(Filtered("LP_LP_Pagos", query, ForeignPayment)),
            ("GET", "/Api/V8/module/LP_LP_Ventas/venta-ajena") => Data(ForeignSale),
            ("GET", var p) when p.Contains("/relationships/", StringComparison.Ordinal) => Data(Related(p)),
            ("GET", var p) when p.StartsWith("/Api/V8/module/LP_LP_Ventas/", StringComparison.Ordinal) =>
                Record("LP_LP_Ventas", p[(p.LastIndexOf('/') + 1)..]) is { } sale ? Data(sale.ToJsonString()) : NotFound("LP_LP_Ventas", p[(p.LastIndexOf('/') + 1)..]),
            ("POST", var p) when p.Contains("/relationships/", StringComparison.Ordinal) => Link(p, body!),
            ("DELETE", var p) => Delete(p),
            ("GET", "/Api/V8/module/Contacts") => Data(Filtered("Contacts", query)),
            ("GET", "/Api/V8/module/LP_LP_FacturacionElectronica") => Data(Filtered("LP_LP_FacturacionElectronica", query)),
            ("GET", "/Api/V8/module/Cases") => Data(Filtered("Cases", query, ForeignCase)),
            ("POST", "/Api/V8/module") => Create(body!),
            ("PATCH", "/Api/V8/module") => Update(body!),
            ("GET", var p) when StoredRecord(p) is { } stored => Data(stored),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    /// <summary>POST /Api/V8/module/{módulo}/{id}/relationships/{relación} con {"data":{"type","id"}}.</summary>
    private HttpResponseMessage Link(string path, string body)
    {
        var parts = path.Split('/'); // "", Api, V8, module, {módulo}, {id}, relationships, {relación}
        var data = JsonNode.Parse(body)!["data"]!;
        _links[(parts[7], $"{parts[4]}/{parts[5]}", $"{(string)data["type"]!}/{(string)data["id"]!}")] = true;
        return Json(HttpStatusCode.OK, """{"meta":{"message":"ok"}}""", VndApi);
    }

    /// <summary>
    /// GET de una relación desde cualquiera de sus extremos. Como SuiteCRM V8: solo tipo e id, y el tipo de los módulos nativos
    /// en singular (Account).
    /// </summary>
    private string Related(string path)
    {
        var parts = path.Split('/');
        var (name, self) = (parts[7], $"{parts[4]}/{parts[5]}");
        var others = _links.Keys.Where(l => l.Name == name && l.From == self).Select(l => l.To)
            .Concat(_links.Keys.Where(l => l.Name == name && l.To == self).Select(l => l.From));
        return "[" + string.Join(',', others.Select(o => o.Split('/')).Select(o =>
            new JsonObject { ["type"] = o[0] == "Accounts" ? "Account" : o[0], ["id"] = o[1] }.ToJsonString())) + "]";
    }

    /// <summary>DELETE /Api/V8/module/{módulo}/{id}: SuiteCRM marca el registro como eliminado y deja de devolverlo.</summary>
    private HttpResponseMessage Delete(string path)
    {
        var parts = path.Split('/');
        if (parts.Length != 6) return new HttpResponseMessage(HttpStatusCode.NotFound);
        return _records.TryRemove($"{parts[4]}/{parts[5]}", out _)
            ? Json(HttpStatusCode.OK, """{"meta":{"message":"Record is deleted"}}""", VndApi)
            : NotFound(parts[4], parts[5]);
    }

    /// <summary>Como la instancia real: un registro que no existe o fue eliminado responde 400, no 404.</summary>
    private static HttpResponseMessage NotFound(string type, string id) => Json(HttpStatusCode.BadRequest,
        $$$"""{"errors":{"status":400,"title":null,"detail":"The {{{type}}} with id {{{id}}} is not found"}}""", VndApi);

    /// <summary>GET /Api/V8/module/{módulo}/{id} de un registro creado o editado por el gateway.</summary>
    private string? StoredRecord(string path)
    {
        var parts = path.Split('/'); // "", Api, V8, module, {módulo}, {id}
        return parts.Length == 6 ? Record(parts[4], parts[5])?.ToJsonString() : null;
    }

    /// <summary>Registros guardados que cumplen los filtros de igualdad (filter[campo][eq]=valor), más los extra que se pasen.</summary>
    private string Filtered(string type, System.Collections.Specialized.NameValueCollection query, params string[] extra)
    {
        var equalities = query.AllKeys.OfType<string>()
            .Where(k => k.StartsWith("filter[", StringComparison.Ordinal) && k.EndsWith("][eq]", StringComparison.Ordinal))
            .Select(k => (Field: k["filter[".Length..k.IndexOf(']', StringComparison.Ordinal)], Value: query[k]))
            .ToList();
        var matches = Records(type)
            .Where(r => equalities.All(e => r["attributes"]?[e.Field] is JsonValue v && v.ToString() == e.Value))
            .Select(r => r.ToJsonString());
        return "[" + string.Join(',', matches.Concat(extra)) + "]";
    }

    /// <summary>Caso de otro comercio que este SuiteCRM "mal configurado" devuelve siempre: el gateway debe descartarlo.</summary>
    private const string ForeignCase = """
        {"type":"Cases","id":"caso-ajeno","attributes":{"name":"Caso de otro comercio","account_id":"otro-comercio","status":"New","priority":"P1"}}
        """;

    /// <summary>Movimiento de otro comercio que este SuiteCRM "mal configurado" devuelve siempre: el gateway debe descartarlo.</summary>
    private const string ForeignPayment = """
        {"type":"LP_LP_Pagos","id":"pago-ajeno","attributes":{"name":"ING-AJENO","account_id_c":"otro-comercio","tipo_registro_c":"Ingreso",
         "medio_pago_c":"Efectivo","monto_bruto_c":"999","monto_neto_c":"999","fecha_movimiento_c":"2026-12-01 10:00:00"}}
        """;

    /// <summary>Venta de otro comercio (vinculada a otro-comercio por accounts_lp_lp_ventas_1).</summary>
    private const string ForeignSale =
        """{"type":"LP_LP_Ventas","id":"venta-ajena","attributes":{"name":"VTA-AJENA","estado_pago_c":"Pagado","tipo_pago_c":"Efectivo","valor_total_c":"5000"}}""";

    private const string Account = $$$"""
        {"type":"Accounts","id":"{{{LoopaApiFactory.AccountId}}}","attributes":{"name":"Panadería La Espiga",
         "security_group_id_c":"{{{LoopaApiFactory.SecurityGroupId}}}","estado_comercio_c":"Activo","whatsapp_comercial_c":"57 310 555 0101"}}
        """;

    /// <summary>Incluye secretos (llave privada, credenciales DIAN, plantilla EMVCo) y una URL peligrosa (banner).</summary>
    private const string Settings = """
        {"type":"LP_LP_Parametrizacion","id":"par-espiga","attributes":{"name":"Parametrización La Espiga",
         "openpay_habilitado_c":"1","openpay_merchant_id_c":"mb-espiga-01","openpay_private_key_c":"sk_test_SECRETO",
         "openpay_public_key_c":"pk_test_espiga","openpay_ambiente_c":"Sandbox","llave_breb_comercio_c":"3001234567",
         "fe_habilitada_c":"1","fe_proveedor_tecnologico_c":"Proveedor_Integrado","fe_credenciales_api_c":"token-dian-SECRETO",
         "fe_prefijo_c":"FE","fe_resolucion_numero_c":"18760000099","fe_rango_inicial_c":"1","fe_rango_final_c":"5000","fe_vigencia_hasta_c":"2027-12-31",
         "visual_productos_activa_c":"1","control_inventario_c":"1","visual_ventas_modo_c":"Hibrido","habilitar_propinas_c":"1","habilitar_descuentos_c":"0",
         "ia_habilitada_c":"0","ia_proveedor_c":"","ia_cuota_mensual_c":"","ia_asistente_catalogo_c":"0",
         "offline_habilitado_c":"1","qr_offline_medios_habilitados_c":"^Nequi_QR^,^Daviplata_QR^",
         "qr_offline_plantilla_emvco_c":"PLANTILLA-EMVCO-SECRETA","limite_monto_offline_c":"500000.000000",
         "tipo_negocio_c":"Restaurante_Cafe","plan_adquirido_c":"Plan_Comercio_Pro","fecha_vencimiento_plan_c":"2027-01-01",
         "descripcion_negocio_c":"Panadería artesanal desde 1998","servicios_descripcion_c":"Pan, café y repostería",
         "ubicacion_direccion_c":"Carrera 7 # 72-10, Bogotá","ubicacion_latitud_c":"4.6560","ubicacion_longitud_c":"-74.0560",
         "ubicacion_maps_url_c":"https://maps.example.com/?q=4.6560,-74.0560",
         "logo_url_c":"https://cdn.loopa.example/espiga/logo.png","banner_url_c":"javascript:alert(1)",
         "imagenes_galeria_json_c":"[&quot;https://cdn.loopa.example/espiga/1.png&quot;,&quot;http://inseguro.example/2.png&quot;]"}}
        """;

    private const string Cafe = $$$"""
        {"type":"AOS_Products","id":"prod-cafe","attributes":{"name":"Café Huila 300g","description":"Café de origen Huila","part_number":"CF-300",
         "type":"Good","price":"17500.000000","cost":"10000.000000","stock_actual_c":"45","controlar_stock_c":"1","activo_c":"1",
         "account_id_c":"{{{LoopaApiFactory.AccountId}}}","porcentaje_iva_c":"19.00"}}
        """;

    private const string ForeignProduct =
        """{"type":"AOS_Products","id":"prod-ajeno","attributes":{"name":"De otro comercio","price":"1000","activo_c":"1","account_id_c":"otro-comercio"}}""";

    private const string InactiveProduct = $$$"""
        {"type":"AOS_Products","id":"prod-inactivo","attributes":{"name":"Inactivo","price":"1000","activo_c":"0","account_id_c":"{{{LoopaApiFactory.AccountId}}}"}}
        """;

    private static string Profiles(string? slug)
    {
        static string Profile(string slug, string published) => $$$"""
            [{"type":"LP_LP_PerfilEmpresa","id":"perfil-{{{slug}}}","attributes":{"slug_url_c":"{{{slug}}}",
              "enlace_pagina_c":"https://loopa.example/t/{{{slug}}}","qr_micrositio_url_c":"https://cdn.loopa.example/qr/{{{slug}}}.png",
              "publicado_c":"{{{published}}}","mostrar_productos_c":"1","permitir_pago_qr_web_c":"1","account_id_c":"{{{LoopaApiFactory.AccountId}}}"}}]
            """;
        return slug switch
        {
            "panaderia-la-espiga" => Profile(slug, "1"),
            "perfil-oculto" => Profile(slug, "0"),
            _ => "[]",
        };
    }

    /// <summary>Alta: guarda el recurso con un id nuevo (los productos usan <see cref="CreatedId"/>) y lo devuelve.</summary>
    private HttpResponseMessage Create(string body)
    {
        var data = JsonNode.Parse(body)!["data"]!.AsObject();
        var type = data["type"]!.GetValue<string>();
        if (_failingCreates.ContainsKey(type)) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        if (InvalidProperty(type, data) is { } invalid) return invalid;
        var id = type == "AOS_Products" ? CreatedId : $"{type.ToLowerInvariant()}-{Interlocked.Increment(ref _ids)}";
        data["id"] = id;
        if (type == "Cases") data["attributes"]!["case_number"] = (1000 + Interlocked.Increment(ref _ids)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _records[$"{type}/{id}"] = (JsonObject)data.DeepClone();
        return Json(HttpStatusCode.Created, new JsonObject { ["data"] = data.DeepClone() }.ToJsonString(), VndApi);
    }

    /// <summary>Edición: acumula los atributos recibidos sobre el registro guardado y devuelve el resultado.</summary>
    private HttpResponseMessage Update(string body)
    {
        var data = JsonNode.Parse(body)!["data"]!.AsObject();
        var (type, id) = (data["type"]!.GetValue<string>(), data["id"]!.GetValue<string>());
        if (InvalidProperty(type, data) is { } invalid) return invalid;
        var stored = _records.GetOrAdd($"{type}/{id}", _ => new JsonObject { ["type"] = type, ["id"] = id, ["attributes"] = new JsonObject() });
        lock (stored)
        {
            foreach (var (name, value) in data["attributes"]!.AsObject()) stored["attributes"]![name] = value?.DeepClone();
            return Json(HttpStatusCode.OK, new JsonObject { ["data"] = stored.DeepClone() }.ToJsonString(), VndApi);
        }
    }

    /// <summary>Campos que la instancia real no tiene: SuiteCRM rechaza el alta o la edición que los envía.</summary>
    private static readonly Dictionary<string, string[]> MissingFields = new()
    {
        ["LP_LP_Ventas"] = ["account_id_c"],
        ["LP_LP_VentaItems"] = ["venta_id_c"],
        ["LP_LP_Pagos"] = ["venta_id_c"],
    };

    private static HttpResponseMessage? InvalidProperty(string type, JsonObject data) =>
        MissingFields.TryGetValue(type, out var missing) && missing.FirstOrDefault(f => data["attributes"]?.AsObject().ContainsKey(f) == true) is { } field
            ? Json(HttpStatusCode.BadRequest, $$$"""{"errors":{"status":400,"title":"Bad Request","detail":"Property {{{field}}} in {{{type}}} module is invalid"}}""", VndApi)
            : null;

    /// <summary>Permisos que en SuiteCRM dan los roles y grupos de seguridad de cada usuario.</summary>
    private static bool DeniedBySuiteCrm(string method, string path, string? token, string? body)
    {
        if (token == UserToken("u-externo")) return path == AccountPath; // otro comercio: no ve La Espiga
        if (token != UserToken("u-cajero")) return false;
        if (method == "GET" && path == "/Api/V8/module/LP_LP_Pagos") return true; // el cajero no ve la tesorería
        return method == "POST" && path == "/Api/V8/module" &&
               (string?)JsonNode.Parse(body!)?["data"]?["type"] == "AOS_Products"; // ni crea productos
    }

    private static HttpResponseMessage Token(JsonElement body)
    {
        var grant = body.GetProperty("grant_type").GetString();
        if (grant == "client_credentials" && body.GetProperty("client_secret").GetString() == "svc-secret") return TokenResponse(ServiceToken, null);
        if (grant == "password" && body.GetProperty("client_secret").GetString() == "user-secret" && body.GetProperty("password").GetString() == Password &&
            Users.TryGetValue(body.GetProperty("username").GetString()!, out var userId))
            return TokenResponse(UserToken(userId), "refresh-" + userId);
        return Json(HttpStatusCode.Unauthorized, """{"error":"invalid_grant"}""", "application/json");
    }

    private static HttpResponseMessage Data(string data) => Json(HttpStatusCode.OK, $$"""{"data":{{data}}}""", VndApi);

    private static HttpResponseMessage TokenResponse(string access, string? refresh) => Json(HttpStatusCode.OK,
        JsonSerializer.Serialize(new Dictionary<string, object?> { ["token_type"] = "Bearer", ["expires_in"] = 3600, ["access_token"] = access, ["refresh_token"] = refresh }),
        "application/json");

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string mediaType) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    public sealed class Handler(FakeSuiteCrm crm) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => crm.RouteAsync(request);
    }
}

public sealed record SuiteCrmCall(string Method, string Path, string? Token, string? Body);
