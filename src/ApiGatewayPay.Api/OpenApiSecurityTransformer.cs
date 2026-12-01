using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace ApiGatewayPay.Api;

/// <summary>Declara los esquemas de seguridad en el documento OpenAPI generado.</summary>
public sealed class OpenApiSecurityTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        document.Info = new OpenApiInfo
        {
            Title = "ApiGatewayPay",
            Version = "v1",
            Description = "API Gateway de Loopa sobre SuiteCRM (documento técnico §6). Errores en formato RFC 9457 (application/problem+json).",
        };
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            ["Bearer"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT", Description = "Access token de POST /api/v1/auth/login (vida corta)." },
        };
        document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", document)] = [] }];
        return Task.CompletedTask;
    }
}
