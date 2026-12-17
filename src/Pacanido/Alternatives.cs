using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

static class Alternatives
{
    // Match Metashare's case key. Display spelling and internal spacing survive.
    static string Key(string value)
    {
        var result = new StringBuilder();
        bool space = false;
        foreach (var c in value.Trim())
        {
            if (char.IsWhiteSpace(c)) { space = true; continue; }
            if (space) result.Append(' ');
            space = false;
            result.Append(c == 'ß' ? "ss" : char.ToLowerInvariant(c).ToString());
        }
        return result.ToString();
    }

    public static void Apply(JsonObject fields, JsonObject patch, string primary, JsonObject? stored = null)
    {
        var key = primary == "title" ? "alternativeTitles" : "alternativeNames";
        var value = patch.TryGetPropertyValue(key, out var supplied) ? supplied : (stored ?? fields)[key];
        if (value == null || value is JsonArray { Count: 0 }) { fields.Remove(key); return; }
        if (value is not JsonArray { Count: <= 50 } list)
            throw new ApiError(400, "invalid_field", "Supply a list of up to 50 alternatives.", key);
        var seen = new HashSet<string> { Key((string)fields[primary]!) };
        var normalized = new JsonArray();
        foreach (var item in list)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var raw) || raw.Trim() is not { Length: > 0 } text ||
                text.EnumerateRunes().Count() > 255 * 16 || new StringInfo(text).LengthInTextElements > 255)
                throw new ApiError(400, "invalid_field", "Enter 1 to 255 characters per alternative.", key);
            if (!seen.Add(Key(text)))
                throw new ApiError(400, "duplicate_name", "Each alternative must differ from the primary value and all other alternatives.", key);
            normalized.Add(text);
        }
        fields[key] = normalized;
    }

    // Keep substring searches off the full metadata documents, especially cached
    // sidecars. One indexed lookup per candidate also keeps paging independent of
    // the number of matching spellings. Recreate missing indexes on startup.
    public static void Initialize(SqliteConnection db, bool rebuild)
    {
        foreach (var (table, id, column) in new[] {
            ("videos", "id", "data"),
            ("records", "id", "data"),
            ("sourcePayloads", "record", "payload")
        })
        {
            var index = table + "Aliases";
            if (!rebuild && db.Rows("""
                SELECT 1 FROM sqlite_master WHERE name IN ($name,$name||'_insert',$name||'_update',$name||'_target')
                """, ("name", index)).Count == 4) continue;
            string Entries(string row)
            {
                var doc = $"CASE WHEN json_valid({row}.{column}) THEN {row}.{column} END";
                var path = table switch
                {
                    "videos" => "'$.alternativeTitles'",
                    "records" => "'$.alternativeNames'",
                    _ => $"CASE WHEN json_type({doc},'$.video')='object' THEN '$.video.alternativeTitles' ELSE '$.alternativeNames' END"
                };
                return $"json_each({doc},{path}) a WHERE a.type='text'";
            }
            db.Run($"""
                DROP TRIGGER IF EXISTS {index}_insert;
                DROP TRIGGER IF EXISTS {index}_update;
                DROP TABLE IF EXISTS {index};
                CREATE TABLE {index}(target { (id == "id" ? "TEXT" : "INTEGER") } REFERENCES {table}({id}) ON DELETE CASCADE,name TEXT NOT NULL);
                CREATE INDEX {index}_target ON {index}(target);
                INSERT INTO {index} SELECT t.{id},a.value FROM {table} t,{Entries("t")};
                CREATE TRIGGER {index}_insert AFTER INSERT ON {table} BEGIN
                    INSERT INTO {index} SELECT NEW.{id},a.value FROM {Entries("NEW")};
                END;
                CREATE TRIGGER {index}_update AFTER UPDATE OF {column} ON {table} WHEN NEW.{column} IS NOT OLD.{column} BEGIN
                    DELETE FROM {index} WHERE target=NEW.{id};
                    INSERT INTO {index} SELECT NEW.{id},a.value FROM {Entries("NEW")};
                END;
                """);
        }
    }
}
