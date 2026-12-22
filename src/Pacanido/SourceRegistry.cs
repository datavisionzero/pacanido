using System.Text.Json;
using Microsoft.Data.Sqlite;

/// <summary>A built-in file name source or an authenticated or public Metadata Source connection.</summary>
sealed class CatalogSource(string id, string name, string providerId, MetadataSource? source = null, MetadataSource.Matcher? matcher = null)
{
    public string Id => id;
    public string Name => name;
    public string ProviderId => providerId;
    public bool Builtin => Id == FileNames.Id;
    public MetadataSource? Source => source;
    public MetadataSource.Matcher? Matcher => matcher;
    public bool SupportsProfile(SqliteConnection db, string profile) => Source?.SupportsProfile(db, profile) ?? Builtin;
}

sealed class SourceRegistry(Database store, ILoggerFactory logs, IHttpClientFactory http)
{
    public Database Store => store;
    public IHttpClientFactory Http => http;
    public ILogger Log { get; } = logs.CreateLogger<SourceRegistry>();
    readonly object sourceLock = new();
    // Workers can enumerate their snapshot while an administrator changes a connection.
    volatile CatalogSource[] active = [];
    public IReadOnlyList<CatalogSource> Sources => active;
    public CatalogSource? Find(string id) => active.FirstOrDefault(p => p.Id == id);

    public string? Key(string id)
    {
        using var db = store.Open();
        return (string?)db.Rows("SELECT apiKey FROM catalogSources WHERE id=$id", ("id", id)).FirstOrDefault()?["apiKey"];
    }

    public bool Enabled(string id)
    {
        using var db = store.Open();
        return db.Rows("SELECT 1 FROM catalogSources WHERE id=$id AND enabled", ("id", id)).Count > 0;
    }

    // The catalog uses the provider ID for ownership. No bearer token is issued for a source.
    public static string Register(SqliteConnection db, string id, string name)
    {
        if (db.Rows("SELECT provider FROM catalogSources WHERE id=$id", ("id", id)).FirstOrDefault() is { } row)
            return (string)row["provider"]!;
        var provider = Guid.NewGuid().ToString();
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES($provider,$label,$token);
            INSERT INTO catalogSources(id,provider,name) VALUES($id,$provider,$name)
            """, ("id", id), ("provider", provider), ("label", "Source: " + name), ("name", name), ("token", Access.Digest(Access.Token())));
        return provider;
    }

    CatalogSource Connect(string id, string name, string provider, MetadataSource source) =>
        new(id, name, provider, source, source.Capabilities.HasMatcher ? new MetadataSource.Matcher(source, this, id) : null);

    public void Load()
    {
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        var provider = Register(db, FileNames.Id, FileNames.Name);
        db.Run("UPDATE catalogSources SET enabled=1,disabledReason=NULL WHERE id=$id", ("id", FileNames.Id));
        foreach (var library in db.Rows("SELECT id FROM libraries")) FileNames.Enable(db, (string)library["id"]!);
        var sources = new List<CatalogSource> { new(FileNames.Id, FileNames.Name, provider) };
        foreach (var row in db.Rows("SELECT p.id,p.name,p.provider,s.connection FROM metadataSources s JOIN catalogSources p ON p.id=s.sourceId"))
            sources.Add(Connect((string)row["id"]!, (string)row["name"]!, (string)row["provider"]!,
                JsonSerializer.Deserialize<MetadataSource>((string)row["connection"]!)!));
        tx.Commit();
        active = sources.ToArray();
    }

    public CatalogSource AddSource(MetadataSource source, string name, string? key, string[] libraries, string? matchMode = null)
    {
        lock (sourceLock)
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var id = MetadataSource.Prefix + Guid.NewGuid().ToString("N");
            var connection = Connect(id, name, Register(db, id, name), source);
            db.Run("""
                INSERT INTO metadataSources(sourceId,connection) VALUES($id,$connection);
                UPDATE catalogSources SET apiKey=$key WHERE id=$id
                """, ("id", id), ("connection", JsonSerializer.Serialize(source)), ("key", key));
            foreach (var library in libraries.Distinct()) SourceAdmin.EnableForLibrary(db, connection, library, true, matchMode);
            tx.Commit();
            active = [.. active, connection];
            return connection;
        }
    }

    public async Task<MetadataSource> RefreshSource(string id, string? newKey, CancellationToken cancel)
    {
        var old = Find(id);
        if (old?.Source == null) throw new ApiError(404, "unknown_source", "Metadata source was not found.");
        var key = string.IsNullOrEmpty(newKey) ? Key(id) : newKey;
        var source = await MetadataSource.Discover(http, old.Source.Endpoint.AbsoluteUri, key, cancel);
        lock (sourceLock)
        {
            if (Find(id) != old) throw new ApiError(409, "source_changed", "Reload the connection before updating it.");
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var libraries = db.Rows("SELECT profile,lp.matchMode FROM libraries l JOIN librarySources lp ON lp.library=l.id WHERE lp.sourceId=$id", ("id", id));
            if (libraries.Select(l => source.ProfileProblem(db, (string)l["profile"]!)).FirstOrDefault(p => p != null) is { } problem)
                throw new ApiError(409, "profile_unsupported", "The updated service does not fit an enabled library. " + problem);
            if (libraries.Any(l => !source.Capabilities.Modes.Contains((string)l["matchMode"]!)))
                throw new ApiError(409, "source_changed", "A matching mode is no longer available. Switch affected libraries to reference only first.");
            var connection = Connect(id, old.Name, old.ProviderId, source);
            db.Run("""
                UPDATE metadataSources SET connection=$connection WHERE sourceId=$id;
                UPDATE catalogSources SET apiKey=$key WHERE id=$id
                """, ("connection", JsonSerializer.Serialize(source)), ("id", id), ("key", key));
            tx.Commit();
            active = active.Select(p => p == old ? connection : p).ToArray();
            return source;
        }
    }

    public void RemoveSource(string id)
    {
        lock (sourceLock)
        {
            var connection = Find(id) ?? throw new ApiError(404, "unknown_source", "Metadata source was not found.");
            if (connection.Builtin) throw SourceAdmin.Builtin();
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            foreach (var library in db.Rows("SELECT library FROM librarySources WHERE sourceId=$id", ("id", id)))
                SourceAdmin.Reorder(db, (string)library["library"]!);
            db.Run("""
                UPDATE videos SET owner=NULL WHERE owner=$p;
                DELETE FROM providerAccess WHERE provider=$p;
                DELETE FROM staged WHERE owner=$p;
                DELETE FROM catalogSources WHERE id=$id;
                DELETE FROM providers WHERE id=$p
                """, ("p", connection.ProviderId), ("id", id));
            tx.Commit();
            active = active.Where(p => p != connection).ToArray();
        }
    }
}
