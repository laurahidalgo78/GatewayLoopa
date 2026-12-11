namespace ApiGatewayPay.Core.Common;

/// <summary>Interruptores planificados (vía configuración).</summary>
public sealed class FeatureFlags
{
    public const string Section = "Features";

    /// <summary>Recepción del webhook de la pasarela (POST /api/v1/webhooks/openpay).</summary>
    public bool Webhooks { get; set; } = true;
}
