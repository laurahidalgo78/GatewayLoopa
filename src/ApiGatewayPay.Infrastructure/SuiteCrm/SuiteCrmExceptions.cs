using ApiGatewayPay.Core.Ports.Backend;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// SuiteCRM respondió algo que no cumple el contrato (JSON:API, tipo o id inesperados, valores ilegibles).
/// Se trata como backend no disponible: nada de una respuesta se usa sin validarlo (OWASP API10).
/// </summary>
public sealed class SuiteCrmContractException(string message) : BackendUnavailableException(message);

/// <summary>SuiteCRM rechazó las credenciales OAuth2 (del cliente de la API Gateway o del usuario).</summary>
public sealed class SuiteCrmCredentialsRejectedException(string message) : BackendUnavailableException(message);
