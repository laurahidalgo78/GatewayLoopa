using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ApiGatewayPay.Api.Contracts;

/// <summary>Credenciales de SuiteCRM del usuario; el comercio (id de Accounts) es opcional y se resuelve automáticamente si se omite.</summary>
public sealed record LoopaLoginRequest
{
    [Required, StringLength(100, MinimumLength = 1)] public string Username { get; init; } = default!;
    [Required, StringLength(256, MinimumLength = 1)] public string Password { get; init; } = default!;
    [JsonPropertyName("comercio_id"), RegularExpression("^[A-Za-z0-9_-]{1,64}$")] public string? ComercioId { get; init; }
}

public sealed record LoopaRefreshRequest
{
    [Required, JsonPropertyName("refresh_token"), StringLength(200, MinimumLength = 20)] public string RefreshToken { get; init; } = default!;
}

public sealed record LoopaChangePasswordRequest
{
    [Required, JsonPropertyName("current_password"), StringLength(256, MinimumLength = 1)] public string CurrentPassword { get; init; } = default!;
    [Required, JsonPropertyName("new_password"), StringLength(256, MinimumLength = 6)] public string NewPassword { get; init; } = default!;
    [JsonPropertyName("confirm_password"), StringLength(256)] public string? ConfirmPassword { get; init; }
}
