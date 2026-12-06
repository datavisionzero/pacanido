using Microsoft.OpenApi;

static class PublicContract
{
    public static void Add(IServiceCollection services)
    {
        services.AddOpenApi("v1", options =>
        {
            // Anonymous response types are described inline. As shared components they were named by
            // member types only, so { token } and { id } became one schema and one of them was wrong.
            options.CreateSchemaReferenceId = type => type.Type.Name.Contains("AnonymousType")
                ? null : Microsoft.AspNetCore.OpenApi.OpenApiOptions.CreateDefaultSchemaReferenceId(type);
            options.ShouldInclude = description => description.RelativePath is string path && (path.StartsWith("api/") || path.StartsWith("streams/") || path.StartsWith("subtitle-streams/"));
            options.AddDocumentTransformer((doc, _, _) =>
            {
                doc.Info.Title = "pacanido metadata and media API";
                doc.Info.Version = "1.1.0";
                doc.Components ??= new OpenApiComponents();
                doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["providerKey"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Dedicated key for a metadata provider." },
                    ["userSession"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Revocable session from local or device sign-in." }
                };
                foreach (var (path, item) in doc.Paths)
                {
                    if (path.EndsWith("/records/{kind}") && item.Operations!.TryGetValue(HttpMethod.Get, out var records))
                    {
                        records.Parameters ??= [];
                        if (path.StartsWith("/api/media/"))
                        {
                            records.Parameters.Add(new OpenApiParameter
                            {
                                Name = "sort", In = ParameterLocation.Query,
                                Description = "Viewer studios: playCount (default, descending, then videoCount descending), videoCount (descending), or name. Ties use name then ID before pagination.",
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                            });
                            records.Parameters.Add(new OpenApiParameter
                            {
                                Name = "include", In = ParameterLocation.Query,
                                Description = "For studios, use studioStats to include videoCount and the signed-in viewer's playCount.",
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                            });
                        }
                        foreach (var slot in new[] { "externalId1", "externalId2" })
                            records.Parameters.Add(new OpenApiParameter
                            {
                                Name = slot, In = ParameterLocation.Query,
                                Description = "Exact, case-sensitive external ID for people, studios or categories. Repeat a slot for alternatives; different slots are combined with AND. Values retain whitespace and leading zeros; null is a literal string.",
                                Style = ParameterStyle.Form, Explode = true,
                                Schema = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 36 } }
                            });
                    }
                    if (path.EndsWith("/{kind}/{id}/feedback"))
                        foreach (var operation in item.Operations!.Values)
                            operation.Description = "Feedback belongs to the signed-in viewer. Studios support favorite (true, false or null to clear). People and videos also support reaction and rating. Videos additionally support watched.";
                    if (path == "/api/provider/libraries")
                    {
                        var operation = item.Operations![HttpMethod.Get];
                        operation.Description = "Lists only libraries granted to this provider, with stable UUID id, name and writable. A valid key without grants returns 200 and an empty array. Missing, invalid or revoked provider keys return 401; user sessions are not provider credentials.";
                        operation.Responses!["401"] = new OpenApiResponse { Description = "Provider authentication required or key invalid/revoked." };
                    }
                    if (path.EndsWith("/scan-status"))
                        item.Operations![HttpMethod.Get].Description = "Library scan and processing summary without file names or paths. Timestamps are Unix seconds. lastSuccessfulScan is the oldest successful scan of active folders, or null until all have succeeded. File availability counts are disjoint; hash counts include missing and offline files. See contracts/README.md for field semantics.";
                    if (path.StartsWith("/api/provider/") && (path.EndsWith("/snapshot") || path.EndsWith("/changes")))
                        item.Operations![HttpMethod.Get].Description = "Use view=hashes for file-only items containing id, oshash, sizeBytes, revision, availability, fileMissing, folderReachable and videoId. Retain the same view and filters across snapshot pages and changes; fetch a fresh snapshot when switching from a pre-upgrade cursor. Missing hashes and video IDs are null.";
                    var scheme = path.StartsWith("/api/provider/") ? "providerKey" : path.StartsWith("/api/media/") || path is "/api/logout" or "/api/device/inspect" or "/api/device/confirm" or "/api/device/phone-code" ? "userSession" : null;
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
