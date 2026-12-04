using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.External;
using ApiGatewayPay.Core.Ports.Loopa;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Core.UseCases.Loopa;

/// <summary>
/// Registro en el backend de una venta ya calculada, común a POST /api/v1/ventas y a la sincronización offline.
/// La clave (Idempotency-Key o uuid_offline_c) se reserva localmente: una sola venta por clave aunque lleguen peticiones
/// concurrentes. El backend no tiene transacciones: los pasos se ejecutan en orden y, si uno falla, la venta se anula
/// (compensación) y la clave se libera para reintentar. Si la compensación falla, la clave queda en revisión con una alerta.
/// </summary>
public sealed class LoopaSaleRegistrar(
    ILoopaSalesGateway sales,
    ILoopaQrPaymentProvider qrProvider,
    ILoopaSaleRequestStore requests,
    IAlertNotifier alerts,
    IOptionsMonitor<LoopaSaleOptions> options,
    TimeProvider time,
    ILogger<LoopaSaleRegistrar> logger)
{
    /// <returns>El resultado a repetir si la clave ya se completó con el mismo contenido; null si quedó reservada para registrar.</returns>
    public async Task<SaleResult?> BeginAsync(LoopaContext context, string key, string hash, CancellationToken ct) =>
        await requests.TryBeginAsync(context.CommerceId, key, hash, ct) is { } existing
            ? await ResolveExistingAsync(context, key, hash, existing, ct)
            : null;

    /// <summary>Libera una clave reservada antes de escribir en el backend (la venta no pasó la validación).</summary>
    public Task ReleaseAsync(LoopaContext context, string key) => requests.ReleaseAsync(context.CommerceId, key, CancellationToken.None);

    /// <summary>
    /// Escribe la venta, sus líneas y su cobro QR o su Ingreso; luego completa la clave y descuenta el inventario.
    /// Sin CancellationToken: una desconexión del cliente no debe dejar las escrituras a medias.
    /// </summary>
    /// <param name="changeMinor">Cambio a devolver en efectivo; se guarda con el resultado para los reintentos.</param>
    public async Task<SaleResult> RegisterAsync(LoopaContext context, SaleDraft draft, bool inventoryControl, long? changeMinor = null)
    {
        var result = await WriteAsync(context, draft, changeMinor);
        await requests.CompleteAsync(context.CommerceId, draft.IdempotencyKey, result, CancellationToken.None);
        if (result.Status == SaleStatus.Paid && inventoryControl)
            await TryDecrementStockAsync(context, result.SaleId, draft.Lines);
        return result;
    }

    /// <summary>
    /// Código de venta (name). Derivado de la clave para no depender de un consecutivo compartido entre instancias;
    /// un consecutivo VTA-2026-000145 requiere un generador en SuiteCRM (logic hook).
    /// </summary>
    internal static string SaleCode(DateTime soldAt, string key) =>
        $"VTA-{soldAt.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8]}";

    /// <returns>El resultado a repetir, o null si se tomó una reserva abandonada y hay que registrar la venta.</returns>
    private async Task<SaleResult?> ResolveExistingAsync(LoopaContext context, string key, string hash, SaleRequestRecord existing, CancellationToken ct)
    {
        if (!string.Equals(existing.RequestHash, hash, StringComparison.Ordinal))
            throw new AppException(ErrorKind.IdempotencyMismatch, "idempotency_key_reused", "La Idempotency-Key ya se usó con un contenido distinto.");
        switch (existing.Status)
        {
            case SaleRequestStatus.Completed:
                return existing.Result!;
            case SaleRequestStatus.NeedsReview:
                throw NeedsReview();
            default:
                var cutoff = time.GetUtcNow().UtcDateTime.AddSeconds(-options.CurrentValue.ProcessingLeaseSeconds);
                if (existing.StartedAt > cutoff)
                    throw AppException.Conflict("sale_in_progress", "Ya hay una venta en curso con esta Idempotency-Key. Consulte en unos segundos.");
                // Reserva abandonada: si la venta alcanzó a crearse no se sabe cuánto quedó registrado.
                if (await sales.FindSaleIdAsync(context, key, ct) is { } saleId)
                {
                    await requests.MarkForReviewAsync(context.CommerceId, key, saleId, CancellationToken.None);
                    await AlertReviewAsync(context, saleId);
                    throw NeedsReview();
                }
                if (!await requests.TryTakeOverAsync(context.CommerceId, key, cutoff, ct))
                    throw AppException.Conflict("sale_in_progress", "Ya hay una venta en curso con esta Idempotency-Key. Consulte en unos segundos.");
                return null;
        }
    }

    private async Task<SaleResult> WriteAsync(LoopaContext context, SaleDraft draft, long? changeMinor)
    {
        var ct = CancellationToken.None;
        string? saleId = null;
        QrCharge? charge = null;
        try
        {
            saleId = await sales.CreateSaleAsync(context, draft, ct);
            await sales.AddLinesAsync(context, saleId, draft, ct);
            if (draft.Method == SalePaymentMethod.QrBreB)
            {
                var expires = time.GetUtcNow().UtcDateTime.AddMinutes(options.CurrentValue.QrMinutes);
                charge = await qrProvider.CreateChargeAsync(context,
                    new QrChargeRequest(context.CommerceId, saleId, draft.Code, draft.Totals.TotalMinor, $"Venta {draft.Code}", expires), ct);
                await sales.AttachQrChargeAsync(context, saleId, charge, ct);
            }
            else
            {
                await sales.RecordIncomeAsync(context, saleId, Income(draft), ct);
            }
            return new SaleResult(saleId, draft.Code, draft.Status, draft.Method, draft.Totals, charge, changeMinor);
        }
        catch (Exception ex)
        {
            await CompensateAsync(context, draft.IdempotencyKey, saleId, charge, ex);
            // Un rechazo de negocio del backend se informa tal cual; cualquier otro fallo, como no registrada.
            if (IsRejection(ex)) throw;
            throw AppException.Unavailable("sale_not_registered", "La venta no se registró. Reintente con la misma Idempotency-Key.");
        }
    }

    /// <summary>Ingreso de una venta manual. Offline: el monto cobrado en el dispositivo y la conciliación según el medio.</summary>
    private static IncomeRecord Income(SaleDraft d) => d.Offline is { } o
        ? new IncomeRecord(d.Code, d.Method, o.ChargedMinor, 0, d.Code, d.SoldAt, o.Reconciliation,
            o.Conflicts.Count == 0 ? $"Venta {d.Code} (offline)" : $"Venta {d.Code} (offline). Revisar: {string.Join(", ", o.Conflicts)}")
        : new IncomeRecord(d.Code, d.Method, d.Totals.TotalMinor, 0, d.Code, d.SoldAt);

    private async Task CompensateAsync(LoopaContext context, string key, string? saleId, QrCharge? charge, Exception cause)
    {
        var ct = CancellationToken.None;
        try
        {
            if (charge is not null) await qrProvider.CancelChargeAsync(context, charge.ChargeId, ct);
            // Si la creación no respondió, la venta pudo quedar creada: se busca por su clave. Si el backend la rechazó, no existe.
            if (saleId is null && !IsRejection(cause)) saleId = await sales.FindSaleIdAsync(context, key, ct);
            if (saleId is not null) await sales.VoidAsync(context, saleId, ct);
            await requests.ReleaseAsync(context.CommerceId, key, ct);
            logger.LogWarning(cause, "Venta no registrada en el comercio {CommerceId}; se compensó (venta {SaleId})", context.CommerceId, saleId);
        }
        catch (Exception compensationError)
        {
            logger.LogError(compensationError, "Falló la compensación de una venta del comercio {CommerceId}; queda en revisión", context.CommerceId);
            await requests.MarkForReviewAsync(context.CommerceId, key, saleId, ct);
            await AlertReviewAsync(context, saleId);
        }
    }

    /// <summary>El inventario es un contador de apoyo: si falla, la venta (ya registrada y pagada) sigue siendo válida.</summary>
    private async Task TryDecrementStockAsync(LoopaContext context, string saleId, IReadOnlyList<SaleLine> lines)
    {
        try
        {
            await sales.DecrementStockAsync(context, lines, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo descontar el inventario de la venta {SaleId}", saleId);
        }
    }

    private Task AlertReviewAsync(LoopaContext context, string? saleId) => alerts.NotifyAsync(
        new Alert(AlertSeverity.High, "loopa_sale_needs_review", "Venta incompleta en SuiteCRM: requiere revisión manual.",
            new Dictionary<string, string> { ["commerce"] = context.CommerceId, ["sale"] = saleId ?? "desconocida" }),
        CancellationToken.None);

    /// <summary>El backend respondió y rechazó la operación: no quedó nada escrito por ella.</summary>
    private static bool IsRejection(Exception ex) => ex is AppException { Kind: ErrorKind.BusinessRule or ErrorKind.Validation or ErrorKind.Forbidden };

    private static AppException NeedsReview() =>
        AppException.Conflict("sale_needs_review", "La venta con esta Idempotency-Key quedó incompleta y está en revisión.");
}
