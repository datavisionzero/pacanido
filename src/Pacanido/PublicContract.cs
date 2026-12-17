using Microsoft.OpenApi;

static class PublicContract
{
    static OpenApiSchema AlternativesSchema() => new()
    {
        Type = JsonSchemaType.Array, MaxItems = 50,
        Description = "Distinct ordered alternatives, excluding the primary spelling. Each has 1 to 255 text elements after trimming.",
        Items = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1 }
    };

    static OpenApiSchema CatalogSchema(bool video)
    {
        var fields = new Dictionary<string, IOpenApiSchema>
        {
            ["id"] = new OpenApiSchema { Type = JsonSchemaType.String },
            ["revision"] = new OpenApiSchema { Type = JsonSchemaType.Integer },
            [video ? "title" : "name"] = new OpenApiSchema { Type = JsonSchemaType.String },
            [video ? "alternativeTitles" : "alternativeNames"] = AlternativesSchema()
        };
        if (!video) fields["logoId"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String | JsonSchemaType.Null,
            Description = "Studio logo. Use the library preview route with this local image ID."
        };
        return new OpenApiSchema { Type = JsonSchemaType.Object, Properties = fields };
    }

    static OpenApiSchema VideoListSchema()
    {
        const JsonSchemaType text = JsonSchemaType.String, number = JsonSchemaType.Integer, nullable = JsonSchemaType.Null;
        var fields = new Dictionary<string, IOpenApiSchema>
        {
            ["id"] = new OpenApiSchema { Type = text },
            ["title"] = new OpenApiSchema { Type = text },
            ["createdAt"] = new OpenApiSchema { Type = text },
            ["revision"] = new OpenApiSchema { Type = number },
            ["coverImageId"] = new OpenApiSchema { Type = text | nullable },
            ["availableVersions"] = new OpenApiSchema { Type = number },
            ["lastPlayback"] = new OpenApiSchema { Type = number | nullable },
            ["playCount"] = new OpenApiSchema { Type = number },
            ["releaseYear"] = new OpenApiSchema { Type = number | nullable, Description = "Year of publishedOn." }
        };
        foreach (var kind in Browse.RecordKinds)
            fields[kind] = new OpenApiSchema
            {
                Type = JsonSchemaType.Array, Description = "In association order, empty if absent.",
                Items = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object, Required = new HashSet<string> { "id", "name" },
                    Properties = new Dictionary<string, IOpenApiSchema>
                    {
                        ["id"] = new OpenApiSchema { Type = text },
                        ["name"] = new OpenApiSchema { Type = text }
                    }
                }
            };
        ((OpenApiSchema)fields["studios"].Items!).Properties!["logoId"] = new OpenApiSchema
            { Type = text, Description = "Local image ID for the library preview route." };
        foreach (var key in Browse.VideoFields)
            fields[key] = new OpenApiSchema
            {
                Type = nullable | (key.StartsWith("customInteger") ? number : key.StartsWith("customBoolean") ? JsonSchemaType.Boolean : text),
                Format = key is "publishedOn" or "recordedOn" ? "date" : null
            };
        var required = fields.Keys.ToHashSet();
        fields["alternativeTitles"] = AlternativesSchema();
        return new OpenApiSchema
        {
            Type = JsonSchemaType.Array,
            Items = new OpenApiSchema { Type = JsonSchemaType.Object, Properties = fields, Required = required }
        };
    }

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
                doc.Info.Version = "2.0.1";
                doc.Components ??= new OpenApiComponents();
                doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["providerKey"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Named API key issued in the admin console for a script or agent that reads and writes metadata." },
                    ["userSession"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Revocable session from local or device sign-in." }
                };
                foreach (var (path, item) in doc.Paths)
                {
                    if (path.EndsWith("/records/{kind}/{id}") || path.EndsWith("/videos/{id}"))
                        item.Operations![HttpMethod.Get].Responses!["200"].Content!["application/json"].Schema = CatalogSchema(path.EndsWith("/videos/{id}"));
                    if (path.EndsWith("/records/{kind}") && item.Operations!.TryGetValue(HttpMethod.Get, out var records))
                    {
                        records.Description = "Search primary and alternative names by case-insensitive substring. Each ID occurs once. People and studios support alternativeNames.";
                        records.Responses!["200"].Content!["application/json"].Schema =
                            new OpenApiSchema { Type = JsonSchemaType.Array, Items = CatalogSchema(false) };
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
                            ? "Starts RFC 8628 device pairing. Send an OAuth form (client_id, optional device_name) or JSON {name}. Show the six digits of user_code and verification_uri alongside a QR code of verification_uri_complete, then poll /api/device/token."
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
                    if (path == "/api/media/libraries/{library}/preferences")
                        foreach (var operation in item.Operations!.Values)
                            operation.Description = "Personal videoCardSecondaryField for this library. Use null to disable, or studios, genres, categories, tags, releaseYear, publishedOn, recordedOn, customString1-5, customInteger1-5 or customBoolean1-5.";
                    // Browse.Videos reads its filters from the query string by hand.
                    if (path == "/api/media/libraries/{library}/videos" && item.Operations!.TryGetValue(HttpMethod.Get, out var videos))
                    {
                        videos.Responses!["200"].Content!["application/json"].Schema = VideoListSchema();
                        videos.Description = "Filters are combined with AND; repeated values of one filter are alternatives. Shared custom fields filter by name, such as customInteger1=0, customBoolean1=false or customString1=null (null matches a missing value). See contracts/README.md.";
                        videos.Parameters ??= [];
                        OpenApiSchema Text(params string[] values) => new() { Type = JsonSchemaType.String, Enum = values.Length == 0 ? null : values.Select(v => (System.Text.Json.Nodes.JsonNode)v).ToList() };
                        OpenApiSchema Many(OpenApiSchema item) => new() { Type = JsonSchemaType.Array, Items = item };
                        foreach (var (name, description, schema) in new (string, string, OpenApiSchema)[]
                        {
                            ("search", "Case-insensitive substring of the primary or an alternative title. Each video occurs once.", Text()),
                            ("sort", "title (default), recordedOn, publishedOn, createdAt, lastPlayback or playCount; other values return 400 invalid_sort. Ties use the video ID.", Text("title", "recordedOn", "publishedOn", "createdAt", "lastPlayback", "playCount")),
                            ("direction", "desc for descending order; ascending otherwise.", Text("asc", "desc")),
                            ("offset", "Items to skip. A value that is not a number returns 400.", new() { Type = JsonSchemaType.Integer, Minimum = "0", Default = 0 }),
                            ("limit", "Page size, clamped to 1-500. A value that is not a number returns 400.", new() { Type = JsonSchemaType.Integer, Minimum = "1", Maximum = "500", Default = 100 }),
                            ("studioId", "Studio record ID.", Many(Text())),
                            ("sourceId", "Source ID.", Many(Text())),
                            ("genreId", "Genre record ID.", Many(Text())),
                            ("categoryId", "Category record ID.", Many(Text())),
                            ("includeSubcategories", "true also matches direct child categories of categoryId.", new() { Type = JsonSchemaType.Boolean }),
                            ("tagId", "Tag record ID.", Many(Text())),
                            ("personId", "Credited person record ID; combined with role, both must match the same credit.", Many(Text())),
                            ("role", "Credit role.", Many(Text())),
                            ("playable", "true requires an available version.", new() { Type = JsonSchemaType.Boolean }),
                            ("watched", "The signed-in viewer's watched state.", new() { Type = JsonSchemaType.Boolean }),
                            ("favorite", "The signed-in viewer's favorite state.", Many(new() { Type = JsonSchemaType.Boolean })),
                            ("rating", "The signed-in viewer's rating, 0-5, or null for unrated.", Many(Text("0", "1", "2", "3", "4", "5", "null"))),
                            ("reaction", "The signed-in viewer's reaction, or null for none.", Many(Text("like", "dislike", "null")))
                        })
                        {
                            var parameter = new OpenApiParameter { Name = name, In = ParameterLocation.Query, Description = description, Schema = schema };
                            if (schema.Type == JsonSchemaType.Array) (parameter.Style, parameter.Explode) = (ParameterStyle.Form, true);
                            videos.Parameters.Add(parameter);
                        }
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
                    // Ownership: every video belongs to one plugin or API key. Others change it only with a takeover;
                    // a locked video changes only when the request states the lock.
                    const string ownership = " A video belongs to exactly one plugin or API key. Another key receives 403 not_owner unless it takes the video over; a locked video returns 409 video_locked unless the request states locked=true (keep) or locked=false (unlock).";
                    if (path == "/api/provider/libraries/{library}/files/{id}/removal" || path.StartsWith("/api/provider/libraries/{library}/videos/{id}") || path.StartsWith("/api/provider/libraries/{library}/videos/{video}"))
                        foreach (var (method, operation) in item.Operations!)
                        {
                            if (method == HttpMethod.Get) continue;
                            operation.Description = (operation.Description ?? "").Trim() + ownership;
                            // Body-less writes state the lock in the query string; the generator cannot see it.
                            if (method == HttpMethod.Delete || path.Contains("/associations/") || path.EndsWith("/previews"))
                            {
                                operation.Parameters ??= [];
                                operation.Parameters.Add(new OpenApiParameter { Name = "locked", In = ParameterLocation.Query, Description = "true keeps or sets the lock, false removes it. Required to change a locked video.", Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean } });
                            }
                        }
                    if (path == "/api/provider/libraries/{library}/files/{id}/removal")
                        item.Operations![HttpMethod.Delete].Description = "Remove a confirmed missing version with its file ETag. An assigned version requires its video's owner. Supply locked=true to retain a lock or locked=false to remove it. The video survives and its revision advances.";
                    if (path == "/api/provider/libraries/{library}/videos/{id}" && item.Operations!.TryGetValue(HttpMethod.Patch, out var patch))
                        patch.Description = "Partial update of shared fields. takeover:true makes this key the owner and keeps the current metadata apart from the patch; {\"takeover\":true} alone claims the video. locked:true or false sets the lock." + ownership;
                    if (path == "/api/provider/libraries/{library}/imports" && item.Operations!.TryGetValue(HttpMethod.Post, out var import))
                        import.Description = "Imports a sidecar plan atomically. The document names profileId and profileRevision (providerProfileId and providerProfileRevision are accepted from older exports); a document of another profile is accepted when it uses no custom fields, coded fields or external IDs. takeover:true takes the bound video over and replaces its metadata; replace:true replaces the metadata of an own video (fields, links, cover and uploaded previews); locked sets the lock.";
                    if (path.EndsWith("/libraries/{library}/profile"))
                        item.Operations![HttpMethod.Get].Description = "The library's profile from the profile catalog: profileId, name, description, revision, publisherRevision and definition (labels, externalIds and codes). revision is this server's own counter and changes with every visible change, including a new publisherRevision; publisherRevision is the publisher's number from the profile file, or null for profiles without one. Every library has one; the administrator selects it in the admin console. Library members can read custom video field names in definition.labels using keys such as videos.customString1.";
                    if (path.EndsWith("/records/{kind}") || path.EndsWith("/records/{kind}/{id}") ||
                        path.EndsWith("/videos") || path.EndsWith("/videos/{id}"))
                        foreach (var (method, operation) in item.Operations!)
                            if (method == HttpMethod.Post || method == HttpMethod.Patch)
                                operation.Description = ((operation.Description ?? "") + " Use alternativeTitles on videos or alternativeNames on people and studios. Omission preserves the array. Send [] or null to clear. See contracts/editor-catalog.md for validation.").Trim();
                    if (path == "/api/media/libraries/{library}/previews/{id}")
                        item.Operations![HttpMethod.Get].Description = "Read a local preview, portrait or studio logo with this library’s viewer grant.";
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
