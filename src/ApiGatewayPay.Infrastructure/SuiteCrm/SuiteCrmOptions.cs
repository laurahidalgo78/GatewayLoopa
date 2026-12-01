using ApiGatewayPay.Infrastructure.Http;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

public sealed class LoopaOptions
{
    public const string Section = "Loopa";

    /// <summary>None (integración Loopa desactivada) | SuiteCrm</summary>
    public string Adapter { get; set; } = "None";
    public SuiteCrmOptions SuiteCrm { get; set; } = new();
    public LoopaPublicProfileOptions PublicProfile { get; set; } = new();
    public LoopaPaymentsOptions Payments { get; set; } = new();
    public LoopaInvoicingOptions Invoicing { get; set; } = new();
}

/// <summary>Proveedor tecnológico de facturación electrónica DIAN.</summary>
public sealed class LoopaInvoicingOptions
{
    /// <summary>None (sin facturación) | Mock (simulador, solo desarrollo). El adaptador real llegará con el contrato del proveedor.</summary>
    public string Adapter { get; set; } = "None";
}

/// <summary>Pasarela de cobro QR Bre-B (Openpay).</summary>
public sealed class LoopaPaymentsOptions
{
    /// <summary>None (sin cobro QR) | Mock (simulador, solo desarrollo). El adaptador real de Openpay llegará con su contrato.</summary>
    public string Adapter { get; set; } = "None";

    /// <summary>
    /// Verificación de POST /api/v1/webhooks/openpay: firma sobre "{timestamp}.{nonce}.{cuerpo}", timestamp con tolerancia,
    /// nonce de un solo uso y, opcionalmente, rangos IP de la pasarela. Se ajusta al esquema real de Openpay con su contrato.
    /// </summary>
    public Core.UseCases.Webhooks.WebhookSecurityOptions Webhooks { get; set; } = new()
    {
        SignatureHeader = "X-Loopa-Signature",
        TimestampHeader = "X-Loopa-Timestamp",
        NonceHeader = "X-Loopa-Nonce",
        SecretName = "openpay/webhook-secret",
    };
}

/// <summary>Micrositio público (GET /api/public/v1/perfil/{slug}).</summary>
public sealed class LoopaPublicProfileOptions
{
    /// <summary>Un perfil publicado se sirve desde memoria este tiempo: el tráfico de internet no llega a SuiteCRM en cada visita.</summary>
    public int CacheSeconds { get; set; } = 60;

    public int MaxProducts { get; set; } = 200;
}

/// <summary>Conexión con SuiteCRM API V8 (JSON:API + OAuth2). Los secretos se referencian por nombre, nunca por valor.</summary>
public sealed class SuiteCrmOptions
{
    public string BaseUrl { get; set; } = "";
    public string TokenPath { get; set; } = "/Api/access_token";
    public string ApiPath { get; set; } = "/Api/V8";

    /// <summary>Cliente OAuth2 de la propia API Gateway (client_credentials): solo para flujos de sistema sin usuario.</summary>
    public SuiteCrmOAuthClient ServiceClient { get; set; } = new() { ClientSecretName = "suitecrm/service-client-secret" };

    /// <summary>Cliente OAuth2 con el que inician sesión los usuarios de los comercios (password grant).</summary>
    public SuiteCrmOAuthClient UserClient { get; set; } = new() { ClientSecretName = "suitecrm/user-client-secret" };

    public SuiteCrmFilterStyle FilterStyle { get; set; } = SuiteCrmFilterStyle.OperatorValue;
    public int MaxPageSize { get; set; } = 100;

    /// <summary>Sobrescrituras de nombres de módulo (clave = <see cref="LoopaModule"/>). Por defecto, los de loopav1.json.</summary>
    public Dictionary<string, string> Modules { get; set; } = [];

    /// <summary>Sobrescrituras de nombres de relación (clave = <see cref="LoopaRelationship"/>).</summary>
    public Dictionary<string, string> Relationships { get; set; } = [];

    public OutboundHttpOptions Http { get; set; } = new();

    public Uri TokenUrl() => Combine(TokenPath);

    public Uri ApiUrl(string relative) => Combine(ApiPath.Trim('/') + "/" + relative);

    private Uri Combine(string path) => new(new Uri(BaseUrl.TrimEnd('/') + "/"), path.TrimStart('/'));

    /// <param name="requireUserClient">true cuando los usuarios inician sesión contra SuiteCRM (Auth:Mode=Loopa).</param>
    public IReadOnlyList<string> Validate(bool requireUserClient)
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query))
            errors.Add("Loopa:SuiteCrm:BaseUrl debe ser una URL http(s) absoluta, sin credenciales ni query string.");
        if (!IsRelativePath(TokenPath)) errors.Add("Loopa:SuiteCrm:TokenPath debe ser una ruta relativa (p. ej. /Api/access_token).");
        if (!IsRelativePath(ApiPath)) errors.Add("Loopa:SuiteCrm:ApiPath debe ser una ruta relativa (p. ej. /Api/V8).");
        if (string.IsNullOrWhiteSpace(ServiceClient.ClientId)) errors.Add("Loopa:SuiteCrm:ServiceClient:ClientId es obligatorio.");
        if (string.IsNullOrWhiteSpace(ServiceClient.ClientSecretName)) errors.Add("Loopa:SuiteCrm:ServiceClient:ClientSecretName es obligatorio.");
        if (requireUserClient && (string.IsNullOrWhiteSpace(UserClient.ClientId) || string.IsNullOrWhiteSpace(UserClient.ClientSecretName)))
            errors.Add("Loopa:SuiteCrm:UserClient (ClientId y ClientSecretName) es obligatorio con Auth:Mode=Loopa.");
        if (MaxPageSize is < 1 or > 1000) errors.Add("Loopa:SuiteCrm:MaxPageSize debe estar entre 1 y 1000.");
        return errors;
    }

    private static bool IsRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path) && !path.Contains("://", StringComparison.Ordinal) && !path.Contains('?', StringComparison.Ordinal);
}

public sealed class SuiteCrmOAuthClient
{
    public string ClientId { get; set; } = "";
    public string ClientSecretName { get; set; } = "";
}
