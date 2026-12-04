using System.Globalization;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Api.Middleware;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Infrastructure.Events;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>
/// Canal de notificaciones en tiempo real hacia las apps (documento técnico §3.1, §5.1 paso 7 y Fase 2) con Server-Sent Events:
/// la app abre GET /api/v1/eventos con su token y el gateway le envía los avisos de su comercio. GET /api/v1/ventas/{id}/estado
/// sigue siendo el polling de respaldo (§6) para lo que ocurra mientras la app no está conectada.
/// </summary>
public static class LoopaEventEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapLoopaEventEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/v1/eventos", StreamAsync)
            .RequireAuthorization(Policies.Scope(Scopes.VentasRead)).WithTags("Loopa · Tiempo real")
            .Produces<string>(StatusCodes.Status200OK, "text/event-stream")
            .WithSummary("Avisos en tiempo real del comercio (Server-Sent Events): venta pagada y factura actualizada")
            .WithDescription("""
                Conexión abierta con el access token en Authorization (en el navegador, con un cliente SSE basado en fetch: EventSource
                no envía cabeceras). Cada aviso llega como `event: <tipo>` y `data: <JSON en una línea>` con id, tipo y fecha, más:
                - `venta.pagada`: ventaId, codigo, estado ("pagado") y totalMinor (pantalla de "Pago Exitoso").
                - `factura.actualizada`: ventaId, facturaId, numero, estado ("aceptada" o "rechazada") y, si se rechazó, mensajes.
                Las líneas que empiezan por ":" son keepalive. La conexión se cierra al vencer el access token o la duración máxima:
                la app reconecta con un token vigente. Lo ocurrido mientras no estaba conectada se consulta con
                GET /api/v1/ventas/{id}/estado (polling de respaldo). Máximo 3 conexiones por sesión (429 too_many_connections).
                """);

    private static async Task StreamAsync(HttpContext http, LoopaEventHub hub, IOptionsMonitor<LoopaEventOptions> options, TimeProvider time, CancellationToken ct)
    {
        var context = http.GetLoopaContext();
        using var subscription = await hub.SubscribeAsync(context.CommerceId, context.SessionId);
        if (subscription is null)
        {
            await ProblemWriter.WriteAsync(http, StatusCodes.Status429TooManyRequests, "too_many_connections",
                "Se alcanzó el límite de conexiones en tiempo real. Cierre otra y reintente.");
            return;
        }

        // La conexión termina al vencer el access token (la app reconecta con uno nuevo: un token revocado no sigue
        // recibiendo avisos) o al cumplir la duración máxima.
        var o = options.CurrentValue;
        var now = time.GetUtcNow();
        var until = now.AddSeconds(o.MaxStreamSeconds);
        if (TokenExpiry(http) is { } expires && expires < until) until = expires;
        using var lifetime = new CancellationTokenSource(until > now ? until - now : TimeSpan.Zero, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Accel-Buffering"] = "no"; // nginx: entregar cada evento sin acumular
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        try
        {
            await WriteAsync(http, "retry: 5000\n\n", linked.Token); // espera sugerida antes de reconectar
            while (true)
            {
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(o.KeepAliveSeconds));
                    try
                    {
                        if (!await subscription.Reader.WaitToReadAsync(wait.Token)) return;
                    }
                    catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                    {
                        await WriteAsync(http, ": keepalive\n\n", linked.Token);
                        continue;
                    }
                }
                while (subscription.Reader.TryRead(out var loopaEvent)) await WriteAsync(http, Format(loopaEvent), linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // La app se desconectó, venció su token o se cumplió la duración máxima.
        }
    }

    /// <summary>id, event y data en una sola línea JSON (los saltos de línea quedan escapados).</summary>
    internal static string Format(LoopaEvent loopaEvent)
    {
        var data = new Dictionary<string, object?> { ["id"] = loopaEvent.Id, ["tipo"] = loopaEvent.Type, ["fecha"] = loopaEvent.OccurredAt };
        foreach (var (key, value) in loopaEvent.Data) data[key] = value;
        return new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"id: {loopaEvent.Id:N}\n")
            .Append(CultureInfo.InvariantCulture, $"event: {loopaEvent.Type}\n")
            .Append(CultureInfo.InvariantCulture, $"data: {JsonSerializer.Serialize(data, Json)}\n\n")
            .ToString();
    }

    private static DateTimeOffset? TokenExpiry(HttpContext http)
    {
        if (http.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc is { } expires) return expires;
        return long.TryParse(http.User.FindFirst("exp")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    private static async Task WriteAsync(HttpContext http, string text, CancellationToken ct)
    {
        await http.Response.WriteAsync(text, ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
