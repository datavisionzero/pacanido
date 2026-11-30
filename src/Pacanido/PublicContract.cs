using Microsoft.OpenApi;

static class PublicContract
{
    public static void Add(IServiceCollection services)
    {
        services.AddOpenApi("v1", options =>
        {
            options.ShouldInclude = description => description.RelativePath is string path && (path.StartsWith("api/") || path.StartsWith("streams/") || path.StartsWith("subtitle-streams/"));
            options.AddDocumentTransformer((doc, _, _) =>
            {
                doc.Info.Title = "pacanido metadata and media API";
                doc.Info.Version = "1.0.0";
                doc.Components ??= new OpenApiComponents();
                doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["providerKey"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Dedicated key for a metadata provider." },
                    ["userSession"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Revocable session from local or device sign-in." }
                };
                foreach (var (path, item) in doc.Paths)
                {
                    var scheme = path.StartsWith("/api/provider/") ? "providerKey" : path.StartsWith("/api/media/") || path is "/api/logout" or "/api/device/inspect" or "/api/device/confirm" ? "userSession" : null;
                    if (scheme != null)
                        foreach (var operation in item.Operations!.Values)
                            operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(scheme, doc)] = [] }];
                }
                doc.Servers = [new OpenApiServer { Url = "/" }];
                return Task.CompletedTask;
            });
        });
    }
}
