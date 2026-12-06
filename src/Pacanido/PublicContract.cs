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
                doc.Info.Version = "1.2.0";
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
                        var viewer = path.StartsWith("/api/media/");
                        records.Parameters.Add(new OpenApiParameter
                        {
                            Name = "sort", In = ParameterLocation.Query,
                            Description = viewer
                                ? "Every kind accepts name (case-insensitive, the default except for studios). Studios also accept playCount (default, descending, then videoCount descending) and videoCount (descending). Ties use name then ID before pagination; other values return 400 invalid_sort."
                                : "Only name, the default, is accepted; other values return 400 invalid_sort.",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String, Enum = viewer ? ["playCount", "videoCount", "name"] : ["name"] }
                        });
                        if (viewer)
                            records.Parameters.Add(new OpenApiParameter
                            {
                                Name = "include", In = ParameterLocation.Query,
                                Description = "For studios only, studioStats adds videoCount and the signed-in viewer's playCount. Any other value, or include on another kind, returns 400 invalid_include.",
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Enum = ["studioStats"] }
                            });
                        foreach (var slot in new[] { "externalId1", "externalId2" })
                            records.Parameters.Add(new OpenApiParameter
                            {
                                Name = slot, In = ParameterLocation.Query,
                                Description = "Exact, case-sensitive external ID for people, studios or categories. Repeat a slot for alternatives; different slots are combined with AND. Values retain whitespace and leading zeros; null is a literal string.",
                                Style = ParameterStyle.Form, Explode = true,
                                Schema = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 36 } }
                            });
                    }
                    // These read either an OAuth form or JSON by hand, so the generator cannot see their bodies.
                    if (path is "/api/device/authorize" or "/api/device/token")
                    {
                        var authorize = path == "/api/device/authorize";
                        OpenApiSchema Body(params (string Name, string Description, bool Required)[] fields) => new()
                        {
                            Type = JsonSchemaType.Object,
                            Required = fields.Where(f => f.Required).Select(f => f.Name).ToHashSet(),
                            Properties = fields.ToDictionary(f => f.Name, f => (IOpenApiSchema)new OpenApiSchema { Type = JsonSchemaType.String, Description = f.Description })
                        };
                        var operation = item.Operations![HttpMethod.Post];
                        operation.Description = authorize
                            ? "Starts RFC 8628 device pairing. Send an OAuth form (client_id, optional device_name) or JSON {name}. Show user_code and verification_uri, then poll /api/device/token."
                            : "Polls for the session token. Device codes from /api/device/authorize are redeemed with the same client_id they were requested with (form) or as JSON {deviceCode}. A phone pairing code from /api/device/phone-code is redeemed as JSON {deviceCode} or as a form with any client_id. Errors use the RFC 8628 codes authorization_pending, slow_down and expired_token.";
                        operation.RequestBody = new OpenApiRequestBody
                        {
                            Required = true,
                            Content = new Dictionary<string, OpenApiMediaType>
                            {
                                ["application/x-www-form-urlencoded"] = new()
                                {
                                    Schema = authorize
                                        ? Body(("client_id", "Client identifier.", true), ("device_name", "Name shown for the session; defaults to client_id.", false))
                                        : Body(("grant_type", "urn:ietf:params:oauth:grant-type:device_code", true), ("client_id", "The client_id used to request the code.", true), ("device_code", "The device_code to redeem.", true))
                                },
                                ["application/json"] = new()
                                {
                                    Schema = authorize ? Body(("name", "Name shown for the session.", true)) : Body(("deviceCode", "The device_code or phone pairing deviceCode.", true))
                                }
                            }
                        };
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
