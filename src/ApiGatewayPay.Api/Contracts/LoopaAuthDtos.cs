using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ApiGatewayPay.Api.Contracts;

/// <summary>Credenciales de SuiteCRM del usuario del comercio. comercio_id solo hace falta si pertenece a varios comercios.</summary>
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
