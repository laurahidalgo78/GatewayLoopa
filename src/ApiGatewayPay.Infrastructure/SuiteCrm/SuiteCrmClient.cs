using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Security;
using ApiGatewayPay.Infrastructure.SuiteCrm.Auth;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Acceso genérico a SuiteCRM API V8 (JSON:API). Cubre todas las operaciones del contrato loopav1.json; qué se expone a los
/// clientes lo deciden los casos de uso, nunca este cliente. Los módulos y relaciones se nombran con los enums de Loopa.
/// </summary>
public interface ISuiteCrmClient
{
    /// <returns>null si el registro no existe.</returns>
    Task<SuiteCrmRecord?> GetAsync(LoopaModule module, string id, CancellationToken ct);

    Task<SuiteCrmPage> ListAsync(LoopaModule module, SuiteCrmQuery query, CancellationToken ct);

    /// <summary>No es idempotente: nunca se reintenta automáticamente. El llamador gestiona su propia idempotencia.</summary>
    Task<SuiteCrmRecord> CreateAsync(LoopaModule module, IReadOnlyDictionary<string, object?> attributes, CancellationToken ct);

    Task UpdateAsync(LoopaModule module, string id, IReadOnlyDictionary<string, object?> attributes, CancellationToken ct);

    /// <returns>false si el registro ya no existía.</returns>
    Task<bool> DeleteAsync(LoopaModule module, string id, CancellationToken ct);

    Task LinkAsync(LoopaRelationship relationship, string id, string relatedId, CancellationToken ct);

    Task<IReadOnlyList<SuiteCrmRecord>> ListRelatedAsync(LoopaRelationship relationship, string id, CancellationToken ct);

    /// <summary>La relación leída al revés: desde un registro del extremo To (una venta) hasta los del extremo From (su comercio).</summary>
    Task<IReadOnlyList<SuiteCrmRecord>> ListRelatedInverseAsync(LoopaRelationship relationship, string relatedId, CancellationToken ct);
}

public sealed class SuiteCrmClient(
    IHttpClientFactory httpFactory,
    SuiteCrmCatalog catalog,
    IOptionsMonitor<LoopaOptions> options,
    ISuiteCrmTokenSource tokens,
    ILogger<SuiteCrmClient> logger) : ISuiteCrmClient
{
    public const string HttpClientName = "suitecrm";

    private SuiteCrmOptions O => options.CurrentValue.SuiteCrm;

    public async Task<SuiteCrmRecord?> GetAsync(LoopaModule module, string id, CancellationToken ct)
    {
        var type = catalog.Module(module);
        using var response = await SendAsync(HttpMethod.Get, $"module/{type}/{RequireId(id)}", null, ct);
        if (await IsNotFoundAsync(response, id, ct)) return null;
        await EnsureSuccessAsync(response, ct);
        return EnsureId(JsonApi.ReadResource(await ReadJsonAsync(response, ct), type), id);
    }

    public async Task<SuiteCrmPage> ListAsync(LoopaModule module, SuiteCrmQuery query, CancellationToken ct)
    {
        var type = catalog.Module(module);
        using var response = await SendAsync(HttpMethod.Get, $"module/{type}?{query.ToQueryString(O.FilterStyle, O.MaxPageSize)}", null, ct);
        await EnsureSuccessAsync(response, ct);
        var page = JsonApi.ReadPage(await ReadJsonAsync(response, ct), type, query.PageNumber);
        var matching = page.Items.Where(query.Matches).ToList();
        if (matching.Count != page.Items.Count)
            logger.LogWarning("SuiteCRM devolvió {Discarded} registros de {Module} que no cumplen el filtro; revise Loopa:SuiteCrm:FilterStyle",
                page.Items.Count - matching.Count, type);
        return page with { Items = matching };
    }

    public async Task<SuiteCrmRecord> CreateAsync(LoopaModule module, IReadOnlyDictionary<string, object?> attributes, CancellationToken ct)
    {
        var type = catalog.Module(module);
        using var response = await SendAsync(HttpMethod.Post, "module", JsonApi.WriteResource(type, null, attributes), ct);
        await EnsureSuccessAsync(response, ct);
        return JsonApi.ReadResource(await ReadJsonAsync(response, ct), type);
    }

    public async Task UpdateAsync(LoopaModule module, string id, IReadOnlyDictionary<string, object?> attributes, CancellationToken ct)
    {
        var type = catalog.Module(module);
        using var response = await SendAsync(HttpMethod.Patch, "module", JsonApi.WriteResource(type, RequireId(id), attributes), ct);
        await EnsureSuccessAsync(response, ct);
        if (await TryReadJsonAsync(response, ct) is { } body) EnsureId(JsonApi.ReadResource(body, type), id);
    }

    public async Task<bool> DeleteAsync(LoopaModule module, string id, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"module/{catalog.Module(module)}/{RequireId(id)}", null, ct);
        if (await IsNotFoundAsync(response, id, ct)) return false;
        await EnsureSuccessAsync(response, ct);
        return true;
    }

    public async Task LinkAsync(LoopaRelationship relationship, string id, string relatedId, CancellationToken ct)
    {
        var r = catalog.Relationship(relationship);
        var body = JsonApi.WriteResource(catalog.Module(r.To), RequireId(relatedId), null);
        using var response = await SendAsync(HttpMethod.Post, $"module/{catalog.Module(r.From)}/{RequireId(id)}/relationships/{r.Name}", body, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task<IReadOnlyList<SuiteCrmRecord>> ListRelatedAsync(LoopaRelationship relationship, string id, CancellationToken ct)
    {
        var r = catalog.Relationship(relationship);
        using var response = await SendAsync(HttpMethod.Get, $"module/{catalog.Module(r.From)}/{RequireId(id)}/relationships/{r.Name}", null, ct);
        if (await IsNotFoundAsync(response, id, ct)) return [];
        await EnsureSuccessAsync(response, ct);
        return JsonApi.ReadRelated(await ReadJsonAsync(response, ct), catalog.Module(r.To));
    }

    public async Task<IReadOnlyList<SuiteCrmRecord>> ListRelatedInverseAsync(LoopaRelationship relationship, string relatedId, CancellationToken ct)
    {
        // Las relaciones creadas en Studio tienen un enlace con el nombre de la relación en ambos módulos.
        var r = catalog.Relationship(relationship);
        using var response = await SendAsync(HttpMethod.Get, $"module/{catalog.Module(r.To)}/{RequireId(relatedId)}/relationships/{r.Name}", null, ct);
        if (await IsNotFoundAsync(response, relatedId, ct)) return [];
        await EnsureSuccessAsync(response, ct);
        return JsonApi.ReadRelated(await ReadJsonAsync(response, ct), catalog.Module(r.From));
    }

    /// <summary>
    /// 404, o el 400 con que SuiteCRM V8 responde a un registro que no existe o fue eliminado ("… with id {id} is not found").
    /// Solo cuenta si el motivo nombra ese id: cualquier otro 400 sigue siendo un rechazo.
    /// </summary>
    private static async Task<bool> IsNotFoundAsync(HttpResponseMessage response, string id, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NotFound) return true;
        if (response.StatusCode != HttpStatusCode.BadRequest) return false;
        var reason = await TryReadJsonAsync(response, ct, throwOnInvalid: false) is { } error ? JsonApi.TryReadError(error) : null;
        return reason is not null && reason.Contains(id, StringComparison.Ordinal) && reason.Contains("not found", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, byte[]? body, CancellationToken ct)
    {
        var token = await tokens.GetAccessTokenAsync(ct);
        var response = await SendOnceAsync(method, path, body, token, ct);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;

        // 401: el token venció o fue revocado antes de lo previsto. SuiteCRM no procesó la petición: repetirla una vez es seguro.
        response.Dispose();
        token = await tokens.RenewAsync(token, ct);
        response = await SendOnceAsync(method, path, body, token, ct);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
        response.Dispose();
        throw new SuiteCrmCredentialsRejectedException("SuiteCRM rechazó el token renovado.");
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpMethod method, string path, byte[]? body, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, O.ApiUrl(path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonApi.MediaType));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(JsonApi.MediaType);
        }
        try
        {
            return await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or Polly.CircuitBreaker.BrokenCircuitException or Polly.Timeout.TimeoutRejectedException)
        {
            throw new BackendUnavailableException("SuiteCRM no disponible.", ex);
        }
    }

    /// <summary>Traduce los errores de SuiteCRM a errores estables del gateway. El detalle del backend solo va al log.</summary>
    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = (int)response.StatusCode;
        var reason = await TryReadJsonAsync(response, ct, throwOnInvalid: false) is { } error ? JsonApi.TryReadError(error) : null;
        logger.LogWarning("SuiteCRM rechazó la petición: {Status} {Reason}", status, reason);
        throw response.StatusCode switch
        {
            HttpStatusCode.NotFound => AppException.NotFound("not_found", "Recurso no encontrado."),
            HttpStatusCode.Forbidden => AppException.Forbidden("forbidden", "No tiene permisos sobre este recurso."),
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity =>
                AppException.BusinessRule("backend_rejected", "El sistema de registro rechazó la operación."),
            _ => new BackendUnavailableException($"SuiteCRM respondió {status}."),
        };
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        await TryReadJsonAsync(response, ct) ?? throw new SuiteCrmContractException("Respuesta vacía de SuiteCRM.");

    private static async Task<JsonElement?> TryReadJsonAsync(HttpResponseMessage response, CancellationToken ct, bool throwOnInvalid = true)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length == 0) return null;
        if (response.Content.Headers.ContentType?.MediaType is not (JsonApi.MediaType or "application/json"))
            return throwOnInvalid ? throw new SuiteCrmContractException("SuiteCRM respondió con un tipo de contenido inesperado.") : null;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            return document.RootElement.Clone();
        }
        catch (JsonException) when (!throwOnInvalid)
        {
            return null;
        }
        catch (JsonException)
        {
            throw new SuiteCrmContractException("SuiteCRM respondió JSON inválido.");
        }
    }

    private static string RequireId(string id) =>
        JsonApi.IsValidId(id) ? id : throw AppException.Validation("invalid_id", "Identificador inválido.");

    private static SuiteCrmRecord EnsureId(SuiteCrmRecord record, string expectedId) =>
        record.Id == expectedId ? record : throw new SuiteCrmContractException($"SuiteCRM devolvió un {record.Type} distinto del solicitado.");
}

/// <summary>Crea clientes con la identidad adecuada: la cuenta de servicio o el usuario de una sesión.</summary>
public sealed class SuiteCrmClientFactory(
    IHttpClientFactory httpFactory,
    SuiteCrmCatalog catalog,
    IOptionsMonitor<LoopaOptions> options,
    ServiceAccountTokenSource serviceTokens,
    SuiteCrmTokenClient tokenClient,
    IFieldProtector protector,
    TimeProvider time,
    ILogger<SuiteCrmClient> logger)
{
    /// <summary>Nombres reales de módulos, relaciones y campos configurables de esta instancia de SuiteCRM.</summary>
    public SuiteCrmCatalog Catalog => catalog;

    /// <summary>Cuenta de servicio: solo flujos de sistema (webhooks, micrositio público, reintentos), con filtrado por comercio en el caso de uso.</summary>
    public ISuiteCrmClient ForService() => Create(serviceTokens);

    /// <summary>Usuario de la sesión: SuiteCRM aplica sus roles y grupos de seguridad además del filtrado del gateway.</summary>
    public ISuiteCrmClient ForSession(Guid sessionId, ILoopaSessionStore sessions) =>
        Create(new UserSessionTokenSource(sessionId, sessions, tokenClient, protector, time));

    /// <summary>Token de usuario recién emitido, antes de que exista su sesión (login).</summary>
    public ISuiteCrmClient ForAccessToken(string accessToken) => Create(new FixedTokenSource(accessToken));

    /// <summary>Usuario del contexto, o la cuenta de servicio si es un flujo de sistema (LoopaContext.ForSystem).</summary>
    public ISuiteCrmClient For(LoopaContext context, ILoopaSessionStore sessions) =>
        context.IsSystem ? ForService() : ForSession(context.SessionId, sessions);

    public ISuiteCrmClient Create(ISuiteCrmTokenSource tokens) => new SuiteCrmClient(httpFactory, catalog, options, tokens, logger);
}
