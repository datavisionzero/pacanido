using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

/// <summary>
/// A video can have one owner. A matching source takes over an owned video only from
/// a lower-ranked source. A legacy provider key may still appear as the owner in reads.
/// </summary>
static class Ownership
{
    /// <summary>The JSON owner of a video as SQL, for the provider ID in <paramref name="provider"/>.</summary>
    public static string OwnerJson(string provider) => $"""
        (SELECT CASE WHEN pl.id IS NOT NULL THEN json_object('kind','source','id',pl.id,'name',coalesce(pl.name,pl.id))
         ELSE json_object('kind','key','id',pr.id,'name',pr.name) END FROM providers pr LEFT JOIN catalogSources pl ON pl.provider=pr.id WHERE pr.id={provider})
        """;

    /// <summary>The owner of a video for API responses, or null.</summary>
    public static JsonNode? Owner(SqliteConnection db, string? provider) =>
        provider == null ? null : db.Rows("SELECT " + OwnerJson("$p") + " AS owner", ("p", provider))[0]["owner"] is string json ? JsonNode.Parse(json) : null;

    /// <summary>Records the writer as owner. Does not change the revision.</summary>
    public static void Claim(SqliteConnection db, string video, string provider) =>
        db.Run("UPDATE videos SET owner=$owner WHERE id=$id AND owner IS NOT $owner", ("owner", provider), ("id", video));
}
