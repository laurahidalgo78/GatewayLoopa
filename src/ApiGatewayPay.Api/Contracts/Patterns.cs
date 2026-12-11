using System.Text.RegularExpressions;

namespace ApiGatewayPay.Api.Contracts;

public static class Patterns
{
    /// <summary>Idempotency-Key: 16 a 64 caracteres [A-Za-z0-9_-]; se recomienda un UUID generado en el dispositivo.</summary>
    public const string IdempotencyKey = "^[A-Za-z0-9_-]{16,64}$";

    public static bool IsValidIdempotencyKey(string? key) =>
        key is not null && Regex.IsMatch(key, IdempotencyKey, RegexOptions.None, TimeSpan.FromMilliseconds(50));
}
