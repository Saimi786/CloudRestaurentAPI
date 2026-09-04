using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace CloudRestaurent.Api.Common;

/// <summary>
/// Declares the JWT bearer scheme on the generated OpenAPI document and applies it to
/// every operation. Without this the API reference UI has nowhere to put a token, so
/// every authenticated endpoint reads as a 401 when you try it from the browser.
/// The scheme is declared unconditionally — bearer auth is the only scheme the API has.
/// </summary>
public sealed class BearerSecuritySchemeTransformer : IOpenApiDocumentTransformer
{
    private const string SchemeName = "Bearer";

    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        var scheme = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Paste the accessToken returned by POST /api/v1/auth/login."
        };

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes[SchemeName] = scheme;

        var requirement = new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference(SchemeName, document)] = []
        };

        foreach (var operation in document.Paths.Values.SelectMany(p => p.Operations!.Values))
            operation.Security = [requirement];

        return Task.CompletedTask;
    }
}
