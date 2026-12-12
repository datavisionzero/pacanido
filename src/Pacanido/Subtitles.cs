using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

static class Subtitles
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    internal static (string? Language, bool Forced)? Suffix(string stem, string prefix)
    {
        if (stem.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return (null, false);
        if (!stem.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = stem[(prefix.Length + 1)..].Split('.');
        var forced = parts[^1].Equals("forced", StringComparison.OrdinalIgnoreCase);
        var count = parts.Length - (forced ? 1 : 0);
        if (count > 1 || count == 1 && !Regex.IsMatch(parts[0], "^[a-zA-Z]{2,3}(?:-[a-zA-Z0-9]{2,8})*$")) return null;
        return (count == 1 ? parts[0] : null, forced);
    }
    // Reads every candidate in full, so callers run it before taking the database write lock.
    public static Dictionary<string, bool> Check(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, bool>();
        foreach (var path in paths)
        {
            bool valid = false;
            try
            {
                if (new FileInfo(path).Length <= 16 * 1024 * 1024 && Scanner.SafePath(path))
                {
                    Utf8.GetCharCount(File.ReadAllBytes(path));
                    valid = true;
                }
            }
            catch (Exception ex) when (ex is DecoderFallbackException or IOException or UnauthorizedAccessException) { }
            result[path] = valid;
        }
        return result;
    }
    // Subtitles below a skipped subfolder were not listed in this scan and keep their state.
    public static void Discover(SqliteConnection db, string folder, string root, List<string> paths, Dictionary<string, bool> validity, List<string> skipped, string? onlyFile = null)
    {
        var reserved = db.Rows("SELECT file FROM editorPaths WHERE folder=$folder AND file IS NOT NULL", ("folder", folder))
            .Select(r => (string)r["file"]!).ToHashSet();
        var videos = db.Rows("SELECT id,rel FROM files WHERE folder=$folder AND NOT missing", ("folder", folder))
            .ToLookup(r => Path.GetDirectoryName((string)r["rel"]!));
        var scan = Guid.NewGuid().ToString();
        foreach (var path in paths)
        {
            var rel = Path.GetRelativePath(root, path);
            var group = videos[Path.GetDirectoryName(rel)];
            string stem = Path.GetFileNameWithoutExtension(rel);
            var matches = group.Select(v => (Video: v, Info: Suffix(stem, Path.GetFileName((string)v["rel"]!)))).Where(v => v.Info.HasValue).ToArray();
            if (matches.Length == 0) matches = group.Select(v => (Video: v, Info: Suffix(stem, Path.GetFileNameWithoutExtension((string)v["rel"]!)))).Where(v => v.Info.HasValue).ToArray();
            if (matches.Length != 1 || onlyFile != null && (string)matches[0].Video["id"]! != onlyFile) continue;
            if (reserved.Contains((string)matches[0].Video["id"]!)) continue;
            var (language, forced) = matches[0].Info!.Value;
            bool valid = validity.GetValueOrDefault(path);
            db.Run("""
                INSERT INTO subtitles VALUES($id,$file,$rel,$format,$lang,$forced,$valid,$scan)
                ON CONFLICT(file,rel) DO UPDATE SET language=$lang,forced=$forced,valid=$valid,seen=$scan
                """, ("id", Guid.NewGuid().ToString()), ("file", matches[0].Video["id"]), ("rel", rel), ("format", Path.GetExtension(rel)[1..].ToLowerInvariant()),
                ("lang", language), ("forced", forced), ("valid", valid), ("scan", scan));
        }
        db.Run("""
            DELETE FROM subtitles WHERE file IN(SELECT id FROM files WHERE folder=$folder) AND seen<>$scan AND ($only IS NULL OR file=$only)
            AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=subtitles.file)
            AND NOT EXISTS(SELECT 1 FROM json_each($skipped) s WHERE substr(subtitles.rel,1,length(s.value)+1)=s.value || $separator)
            """, ("folder", folder), ("scan", scan), ("only", onlyFile), ("skipped", System.Text.Json.JsonSerializer.Serialize(skipped)),
            ("separator", Path.DirectorySeparatorChar.ToString()));
    }
    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/subtitle-streams/{ticket}", (string ticket, bool? webvtt) =>
        {
            using var db = store.Open();
            var row = db.Rows("SELECT t.rel,t.format,d.path FROM " + Playback.Authorized + """

                JOIN subtitleTickets st ON st.session=p.id JOIN subtitles t ON t.id=st.subtitle AND t.file=f.id WHERE t.valid AND d.reachable AND NOT f.missing
                AND st.ticket=$ticket AND p.expires>$now
                """, ("ticket", Access.Digest(ticket)), ("now", Scanner.Now)).FirstOrDefault() ?? throw Access.Forbidden();
            var path = Path.Combine((string)row["path"]!, (string)row["rel"]!);
            if (!File.Exists(path) || !Scanner.SafePath(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
                throw new ApiError(404, "subtitle_unavailable", "Subtitle is unavailable.");
            string content;
            try { content = Utf8.GetString(File.ReadAllBytes(path)).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { throw new ApiError(409, "invalid_subtitle", "Subtitle is not valid UTF-8."); }
            bool vtt = (string)row["format"]! == "vtt";
            if (!vtt && webvtt == true)
            {
                content = "WEBVTT\n\n" + Regex.Replace(content, @"(?m)^(\d{2}:\d{2}:\d{2}),(\d{3}) --> (\d{2}:\d{2}:\d{2}),(\d{3})", "$1.$2 --> $3.$4");
                vtt = true;
            }
            return Results.Text(content, vtt ? "text/vtt" : "application/x-subrip", Encoding.UTF8);
        });
    }
}
