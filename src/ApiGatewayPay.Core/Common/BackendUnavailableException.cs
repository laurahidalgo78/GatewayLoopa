namespace ApiGatewayPay.Core.Common;

/// <summary>El backend (SuiteCRM) o una integración no respondió o respondió con un error transitorio.</summary>
public class BackendUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
