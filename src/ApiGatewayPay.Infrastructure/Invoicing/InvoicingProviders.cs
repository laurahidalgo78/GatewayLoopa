using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.Invoicing;

/// <summary>Sin proveedor configurado (Loopa:Invoicing:Adapter=None): la emisión se rechaza antes de reservar número.</summary>
public sealed class UnavailableInvoicingProvider : ILoopaInvoicingProvider
{
    public bool IsAvailable => false;

    public Task<InvoiceSubmission> SubmitAsync(LoopaContext context, ElectronicInvoice invoice, CancellationToken ct) =>
        throw new InvalidOperationException("No hay proveedor de facturación electrónica configurado.");
}

/// <summary>
/// SOLO DESARROLLO (Loopa:Invoicing:Adapter=Mock; EnvironmentGuard lo prohíbe en producción). Sustituye al proveedor
/// tecnológico mientras no haya contrato. Acepta toda factura con un CUFE determinista por número (SHA-384, como el real),
/// de modo que reintentar el mismo número da el mismo resultado. Un adquiriente cuyo nombre contenga "RECHAZO" simula un
/// rechazo de la DIAN. Las URL de XML y PDF son ficticias (dominio .example).
/// </summary>
public sealed class SimulatedInvoicingProvider : ILoopaInvoicingProvider
{
    public bool IsAvailable => true;

    public Task<InvoiceSubmission> SubmitAsync(LoopaContext context, ElectronicInvoice invoice, CancellationToken ct)
    {
        if (invoice.Customer.Name.Contains("RECHAZO", StringComparison.OrdinalIgnoreCase))
        {
            string[] messages = ["FAD06: Simulación de rechazo de la DIAN (adquiriente marcado RECHAZO)."];
            return Task.FromResult(new InvoiceSubmission(InvoiceStatus.Rejected, null, null, null, null, messages,
                JsonSerializer.Serialize(new { simulado = true, estado = "Rechazada", mensajes = messages })));
        }

        var cufe = Convert.ToHexStringLower(SHA384.HashData(Encoding.UTF8.GetBytes(
            $"{invoice.CommerceId}|{invoice.Resolution.ResolutionNumber}|{invoice.FullNumber}|{invoice.Totals.TotalMinor}|{invoice.Customer.IdNumber}|SIMULADO")));
        var baseUrl = $"https://facturacion.loopa.example/simulado/{invoice.CommerceId}/{invoice.FullNumber}";
        return Task.FromResult(new InvoiceSubmission(InvoiceStatus.Accepted, cufe, baseUrl + ".xml", baseUrl + ".pdf", "sim-fe-" + cufe[..16], [],
            JsonSerializer.Serialize(new { simulado = true, estado = "Aceptada", cufe })));
    }
}
