using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Bank;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Infrastructure.Bank.Webhooks;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.Openpay;

/// <summary>Sin pasarela configurada (Loopa:Payments:Adapter=None): los cobros QR se rechazan; las ventas manuales siguen.</summary>
public sealed class UnavailableQrPaymentProvider : ILoopaQrPaymentProvider
{
    public bool IsAvailable => false;

    public Task<QrCharge> CreateChargeAsync(LoopaContext context, QrChargeRequest request, CancellationToken ct) =>
        throw new InvalidOperationException("No hay pasarela de cobro QR configurada.");

    public Task CancelChargeAsync(LoopaContext context, string chargeId, CancellationToken ct) => Task.CompletedTask;

    public Task<ChargeInfo> GetChargeAsync(string commerceId, string chargeId, CancellationToken ct) =>
        Task.FromResult(new ChargeInfo(chargeId, ChargeStatus.NotFound, null, 0, null));

    public Task<PaymentNotification> VerifyAndParseWebhookAsync(BankWebhookEnvelope envelope, CancellationToken ct) =>
        Task.FromException<PaymentNotification>(new WebhookVerificationException("payments_unavailable"));
}

/// <summary>
/// SOLO DESARROLLO (Loopa:Payments:Adapter=Mock; EnvironmentGuard lo prohíbe en producción). Sustituye a Openpay mientras no
/// haya contrato: genera un QR EMVCo dinámico bien formado (monto bloqueado, referencia y CRC) para que las apps puedan
/// mostrarlo y probar el flujo. El GUI "CO.LOOPA.SIMULADO" lo identifica: ninguna app bancaria lo acepta como pago real.
/// Toda orden que creó esta instancia se considera pagada cuando llega su webhook firmado (sin comisión).
/// </summary>
public sealed class SimulatedQrPaymentProvider(WebhookVerifier verifier, IOptionsMonitor<LoopaOptions> options) : ILoopaQrPaymentProvider
{
    private readonly ConcurrentDictionary<string, long> _charges = new(StringComparer.Ordinal);

    public bool IsAvailable => true;

    public Task<QrCharge> CreateChargeAsync(LoopaContext context, QrChargeRequest request, CancellationToken ct)
    {
        var chargeId = "sim_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.SaleId)))[..24];
        var payload = EmvQr.Build(
            EmvQr.Field("00", "01"),                                   // versión del formato
            EmvQr.Field("01", "12"),                                   // QR dinámico: monto y destino bloqueados
            EmvQr.Field("26", EmvQr.Field("00", "CO.LOOPA.SIMULADO") + EmvQr.Field("01", Truncate(request.CommerceId, 36))),
            EmvQr.Field("52", "0000"),
            EmvQr.Field("53", "170"),                                  // COP
            EmvQr.Field("54", (request.AmountMinor / 100m).ToString("0.00", CultureInfo.InvariantCulture)),
            EmvQr.Field("58", "CO"),
            EmvQr.Field("59", "LOOPA SIMULADO"),
            EmvQr.Field("60", "BOGOTA"),
            EmvQr.Field("62", EmvQr.Field("05", Truncate(request.Reference, 25))));
        _charges[chargeId] = request.AmountMinor;
        return Task.FromResult(new QrCharge(chargeId, payload, DateTime.SpecifyKind(request.ExpiresAt, DateTimeKind.Utc)));
    }

    public Task CancelChargeAsync(LoopaContext context, string chargeId, CancellationToken ct)
    {
        _charges.TryRemove(chargeId, out _);
        return Task.CompletedTask;
    }

    public Task<ChargeInfo> GetChargeAsync(string commerceId, string chargeId, CancellationToken ct) => Task.FromResult(
        _charges.TryGetValue(chargeId, out var amount)
            ? new ChargeInfo(chargeId, ChargeStatus.Paid, amount, 0, chargeId)
            : new ChargeInfo(chargeId, ChargeStatus.NotFound, null, 0, null));

    public Task<PaymentNotification> VerifyAndParseWebhookAsync(BankWebhookEnvelope envelope, CancellationToken ct) =>
        OpenpayWebhooks.VerifyAndParseAsync(verifier, options.CurrentValue.Payments.Webhooks, envelope, ct);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>
/// Webhook con el formato de Openpay ({"type":"charge.succeeded","transaction":{"id":"…",…}}). La deduplicación es por
/// evento y transaction.id: charge.created y charge.succeeded comparten la transacción y ambos deben registrarse.
/// </summary>
public static partial class OpenpayWebhooks
{
    public static async Task<PaymentNotification> VerifyAndParseAsync(
        WebhookVerifier verifier, Core.UseCases.Webhooks.WebhookSecurityOptions options, BankWebhookEnvelope envelope, CancellationToken ct)
    {
        var (_, nonce) = await verifier.VerifyAsync(envelope, options, ct);
        try
        {
            using var document = JsonDocument.Parse(envelope.Body, new JsonDocumentOptions { MaxDepth = 16 });
            var type = document.RootElement.GetProperty("type").GetString();
            var transactionId = document.RootElement.GetProperty("transaction").GetProperty("id").GetString();
            if (type is null || !EventType().IsMatch(type) || transactionId is null || !TransactionId().IsMatch(transactionId))
                throw new WebhookVerificationException("invalid_payload");
            return new PaymentNotification($"{type}:{transactionId}", type, nonce, transactionId);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new WebhookVerificationException("invalid_payload");
        }
    }

    [GeneratedRegex("^[a-z_]{1,32}\\.[a-z_]{1,32}$")]
    private static partial Regex EventType();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex TransactionId();
}

/// <summary>QR EMVCo Merchant-Presented Mode: campos TLV (id de 2 dígitos, longitud de 2 dígitos, valor) y CRC final (tag 63).</summary>
public static class EmvQr
{
    public static string Field(string id, string value) =>
        value.Length is > 0 and <= 99 ? $"{id}{value.Length:D2}{value}" : throw new ArgumentException($"Campo EMVCo {id} con longitud inválida.", nameof(value));

    /// <summary>Concatena los campos y agrega el tag 63 con el CRC16 calculado sobre todo el contenido, incluido "6304".</summary>
    public static string Build(params string[] fields)
    {
        var body = string.Concat(fields) + "6304";
        return body + Crc16Ccitt(Encoding.ASCII.GetBytes(body)).ToString("X4", CultureInfo.InvariantCulture);
    }

    /// <summary>CRC-16/CCITT-FALSE (polinomio 0x1021, valor inicial 0xFFFF), el que exige EMVCo.</summary>
    public static ushort Crc16Ccitt(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }
}
