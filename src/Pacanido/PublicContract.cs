using Microsoft.OpenApi;

static class PublicContract
{
    public const int Major = 3;
    static OpenApiSchema AlternativesSchema() => new()
    {
        Type = JsonSchemaType.Array, MaxItems = 50,
        Description = "Distinct ordered alternatives, excluding the primary spelling. Each has 1 to 255 text elements after trimming.",
        Items = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1 }
    };

    static OpenApiSchema Marked(Dictionary<string, IOpenApiSchema> fields, params string[] required)
    {
        fields["generated"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "True while the video is a placeholder generated from the file name." };
        fields["matchConfidence"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String | JsonSchemaType.Null,
            Enum = ["exact", "probable", null!],
            Description = "Confidence of the applied match. A video is probable if any of its versions is probable. Null for a placeholder or a video without an applied match."
        };
        return new OpenApiSchema
        {
            Type = JsonSchemaType.Object, Properties = fields,
            Required = new HashSet<string>(required) { "generated", "matchConfidence" }
        };
    }

    static OpenApiSchema MediaList(string kind)
    {
        const JsonSchemaType text = JsonSchemaType.String, number = JsonSchemaType.Integer, flag = JsonSchemaType.Boolean;
        var fields = kind switch
        {
            "libraries" => new Dictionary<string, IOpenApiSchema>
            {
                ["id"] = new OpenApiSchema { Type = text }, ["name"] = new OpenApiSchema { Type = text },
                ["profileId"] = new OpenApiSchema { Type = text }, ["hasShare"] = new OpenApiSchema { Type = flag }
            },
            "directories" => new Dictionary<string, IOpenApiSchema>
            {
                ["path"] = new OpenApiSchema { Type = text }, ["name"] = new OpenApiSchema { Type = text },
                ["videoCount"] = new OpenApiSchema { Type = number }, ["directVideoCount"] = new OpenApiSchema { Type = number },
                ["hasSubdirectories"] = new OpenApiSchema { Type = flag }
            },
            _ => new Dictionary<string, IOpenApiSchema>
            {
                ["id"] = new OpenApiSchema { Type = text }, ["directory"] = new OpenApiSchema { Type = text },
                ["versionLabel"] = new OpenApiSchema { Type = text | JsonSchemaType.Null },
                ["availability"] = new OpenApiSchema { Type = text, Enum = ["available", "missing", "folderUnavailable", "analysisUnavailable"] },
                ["positionMs"] = new OpenApiSchema { Type = number }, ["durationMs"] = new OpenApiSchema { Type = number | JsonSchemaType.Null }
            }
        };
        var row = kind == "versions" ? Marked(fields, fields.Keys.ToArray())
            : new OpenApiSchema { Type = JsonSchemaType.Object, Properties = fields, Required = fields.Keys.ToHashSet() };
        var items = new OpenApiSchema { Type = JsonSchemaType.Array, Items = row };
        if (kind != "directories") return items;
        return new OpenApiSchema
        {
            Type = JsonSchemaType.Object, Required = new HashSet<string> { "path", "items" },
            Properties = new Dictionary<string, IOpenApiSchema> { ["path"] = new OpenApiSchema { Type = text }, ["items"] = items }
        };
    }

    static OpenApiSchema CatalogSchema(bool video)
    {
        var fields = new Dictionary<string, IOpenApiSchema>
        {
            ["id"] = new OpenApiSchema { Type = JsonSchemaType.String },
            ["revision"] = new OpenApiSchema { Type = JsonSchemaType.Integer },
            [video ? "title" : "name"] = new OpenApiSchema { Type = JsonSchemaType.String },
            [video ? "alternativeTitles" : "alternativeNames"] = AlternativesSchema()
        };
        if (video) return Marked(fields, "id", "title", "revision");
        fields["logoId"] = new OpenApiSchema
        {
            Type = JsonSchemaType.String | JsonSchemaType.Null,
            Description = "Studio logo. Use the library preview route with this local image ID."
        };
        return new OpenApiSchema { Type = JsonSchemaType.Object, Properties = fields };
    }

    // A compact provider inventory deliberately omits names, paths and match markers.
    // Full snapshots and journal entries use the same video and file projections.
    static void SyncSchemas(OpenApiDocument doc)
    {
        const JsonSchemaType text = JsonSchemaType.String, number = JsonSchemaType.Integer,
            flag = JsonSchemaType.Boolean, nullable = JsonSchemaType.Null;
        var file = new Dictionary<string, IOpenApiSchema>
        {
            ["id"] = new OpenApiSchema { Type = text },
            ["videoId"] = new OpenApiSchema { Type = text | nullable },
            ["revision"] = new OpenApiSchema { Type = number },
            ["sizeBytes"] = new OpenApiSchema { Type = number },
            ["oshash"] = new OpenApiSchema { Type = text | nullable },
            ["availability"] = new OpenApiSchema { Type = text },
            ["fileMissing"] = new OpenApiSchema { Type = flag },
            ["folderReachable"] = new OpenApiSchema { Type = flag }
        };
        var compact = new OpenApiSchema
        {
            Type = JsonSchemaType.Object, Properties = new Dictionary<string, IOpenApiSchema>(file),
            Required = file.Keys.ToHashSet(), AdditionalPropertiesAllowed = false
        };
        file["relativePath"] = new OpenApiSchema { Type = text };
        file["folderId"] = new OpenApiSchema { Type = text };
        var full = Marked(file, file.Keys.ToArray());
        OpenApiSchema Entry(OpenApiSchema kind, OpenApiSchema data, bool deleted = false) => new()
        {
            Type = JsonSchemaType.Object,
            Required = new HashSet<string> { "id", "kind", "deleted", "data" },
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["id"] = new OpenApiSchema { Type = text }, ["kind"] = kind,
                ["deleted"] = new OpenApiSchema { Type = flag, Enum = [deleted] }, ["data"] = data
            }
        };
        doc.Components!.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        doc.Components.Schemas["SyncItem"] = new OpenApiSchema
        {
            OneOf = [
                Entry(new() { Type = text, Enum = ["videos"] }, CatalogSchema(true)),
                Entry(new() { Type = text, Enum = ["files"] }, full),
                Entry(new() { Type = text, Enum = ["people","studios","sources","categories","genres","tags","profile"] },
                    new() { Type = JsonSchemaType.Object }),
                Entry(new() { Type = text }, new() { Type = nullable }, true)
            ]
        };
        doc.Components.Schemas["ProviderSyncItem"] = new OpenApiSchema
        {
            OneOf = [new OpenApiSchemaReference("SyncItem", doc), Entry(new() { Type = text, Enum = ["files"] }, compact)]
        };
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
            ["releaseYear"] = new OpenApiSchema { Type = number | nullable, Description = "Year of publishedOn." },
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
            Items = Marked(fields, required.ToArray())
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
                doc.Info.Version = $"{Major}.0.0";
                doc.Components ??= new OpenApiComponents();
                doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["providerKey"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "API key for reading the catalog and inventory. With image upload access it can also supply generated sprite sheets." },
                    ["userSession"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Revocable session from local or device sign-in." }
                };
                SyncSchemas(doc);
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
                    if (path is "/api/media/libraries" or "/api/media/libraries/{library}/directories" or "/api/media/libraries/{library}/videos/{id}/versions")
                    {
                        item.Operations![HttpMethod.Get].Responses!["200"] = new OpenApiResponse
                        {
                            Description = "OK",
                            Content = new Dictionary<string, OpenApiMediaType>
                            {
                                ["application/json"] = new() { Schema = MediaList(path[(path.LastIndexOf('/') + 1)..]) }
                            }
                        };
                    }
                    if (path == "/api/media/libraries/{library}/directories")
                        item.Operations![HttpMethod.Get].Description = "The directories directly below parent that hold videos, as {path, items:[{path, name, videoCount, directVideoCount, hasSubdirectories}]}. Omit parent for the top level. A directory groups the files of a library by where they are stored below the library folders. It has no record, and it covers every video, matched or not. Pass path as directory to the video list.";
                    if (path == "/api/media/libraries")
                        item.Operations![HttpMethod.Get].Description = "The libraries of the signed-in viewer. hasShare tells whether the library takes its metadata from a share. Without one its videos are placeholders or come from other sources, and the directory view is the natural start.";
                    if (path == "/api/media/libraries/{library}/videos/{id}/versions")
                        item.Operations![HttpMethod.Get].Description = "The file versions of a video. generated marks a placeholder. matchConfidence is exact, probable or null for the match that assigned the file, and directory is the file's directory below its library folder.";
                    if (path == "/api/media/libraries/{library}/preferences")
                        foreach (var operation in item.Operations!.Values)
                            operation.Description = "Personal videoCardSecondaryField for this library. Use null to disable, or studios, genres, categories, tags, releaseYear, publishedOn, recordedOn, customString1-5, customInteger1-5 or customBoolean1-5.";
                    // Browse.Videos reads its filters from the query string by hand.
                    if (path == "/api/media/libraries/{library}/videos" && item.Operations!.TryGetValue(HttpMethod.Get, out var videos))
                    {
                        videos.Responses!["200"].Content!["application/json"].Schema = VideoListSchema();
                        videos.Description = "Lists the videos that have a present file. Filters are combined with AND; repeated values of one filter are alternatives. Shared custom fields filter by name, such as customInteger1=0, customBoolean1=false or customString1=null (null matches a missing value). generated marks a placeholder made from the file name, and matchConfidence is exact, probable or null. See contracts/README.md.";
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
                            ("directory", "Directory of a file below its library folder, with forward slashes, as listed by the directories route. The empty value names the top level.", Many(Text())),
                            ("includeSubdirectories", "true also matches every directory below directory.", new() { Type = JsonSchemaType.Boolean }),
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
                        operation.Description = "Lists only libraries granted to this provider, with stable UUID id, name and writable. writable grants generated image uploads. A valid key without grants returns 200 and an empty array. Missing, invalid or revoked provider keys return 401; user sessions are not provider credentials.";
                        operation.Responses!["401"] = new OpenApiResponse { Description = "Provider authentication required or key invalid/revoked." };
                    }
                    if (path.EndsWith("/scan-status"))
                        item.Operations![HttpMethod.Get].Description = "Library scan and processing summary without file names or paths. Timestamps are Unix seconds. lastSuccessfulScan is the oldest successful scan of active folders, or null until all have succeeded. File availability counts are disjoint; hash counts include missing and offline files. See contracts/README.md for field semantics.";
                    if (path.EndsWith("/snapshot") || path.EndsWith("/changes"))
                    {
                        var operation = item.Operations![HttpMethod.Get];
                        var media = operation.Responses!["200"].Content!["application/json"];
                        var schema = (OpenApiSchema)media.Schema!;
                        schema.Properties!["items"] = new OpenApiSchema
                        {
                            Type = JsonSchemaType.Array,
                            Items = new OpenApiSchemaReference(path.StartsWith("/api/provider/") ? "ProviderSyncItem" : "SyncItem", doc)
                        };
                        operation.Description = "Full video and file items include generated and matchConfidence. Deletions have null data.";
                    }
                    if (path.StartsWith("/api/provider/") && (path.EndsWith("/snapshot") || path.EndsWith("/changes")))
                        item.Operations![HttpMethod.Get].Description += " Use view=hashes for file-only items containing id, oshash, sizeBytes, revision, availability, fileMissing, folderReachable and videoId. Retain the same view and filters across snapshot pages and changes; fetch a fresh snapshot when switching from a pre-upgrade cursor. Missing hashes and video IDs are null.";
                    if (path.EndsWith("/libraries/{library}/profile"))
                        item.Operations![HttpMethod.Get].Description = "The library's profile from the profile catalog: profileId, name, description, revision, publisherRevision and definition (labels, externalIds and codes). revision is this server's own counter and changes with every visible change, including a new publisherRevision; publisherRevision is the publisher's number from the profile file, or null for profiles without one. Every library has one; the administrator selects it in the admin console. Library members can read custom video field names in definition.labels using keys such as videos.customString1.";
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
