using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pacanido.Plugins;

/// <summary>
/// The built-in plugin org.pacanido.filenames. It creates a video for every file from its folder and file
/// names, so that files no other plugin recognizes still appear in the catalog. It writes standard fields only.
/// </summary>
static partial class FileNames
{
    public const string Id = "org.pacanido.filenames";
    public const string Name = "Folder and file names";
    /// <summary>The file name plugin always comes after every other plugin of a library.</summary>
    public const int LastPriority = 1_000_000;
    public static readonly string[] Templates = ["fileName", "studioTitle", "folderTitle", "categories", "dateTitle", "custom"];

    public static PluginManifest Manifest => new(Id, Name, Server.Version, "pacanido", PluginApi.Major,
        "Creates a video for each file from its folder and file names: title, studio, categories, tags, recording date and version labels.",
        "pacanido", null, null, null, Profiles: ["*"]);

    /// <summary>The settings of a library, with defaults, and the effective settings for one of its folders.</summary>
    public sealed record Options(string Template = "fileName", string? Pattern = null, bool Cleanup = true, bool KeepYear = true,
        string ExtraFolders = "ignore", bool CombineVersions = true)
    {
        public static Options From(JsonObject? settings, string? folder = null)
        {
            var options = Read(settings, new Options());
            if (folder != null && settings?["folders"]?[folder] is JsonObject own) options = Read(own, options);
            return options;
        }
        static Options Read(JsonObject? s, Options fallback) => s == null ? fallback : new Options(
            Text(s["template"]) is { } t && Templates.Contains(t) ? t : fallback.Template,
            s.ContainsKey("pattern") ? Text(s["pattern"]) : fallback.Pattern,
            Flag(s["cleanup"]) ?? fallback.Cleanup,
            Flag(s["keepYear"]) ?? fallback.KeepYear,
            Text(s["extraFolders"]) is "tags" or "ignore" ? Text(s["extraFolders"])! : fallback.ExtraFolders,
            Flag(s["combineVersions"]) ?? fallback.CombineVersions);
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static bool? Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    }

    /// <summary>Checks a library's settings as the administrator saves them.</summary>
    public static JsonObject Validate(JsonObject settings)
    {
        var result = new JsonObject();
        void Check(JsonObject source, JsonObject target, string prefix)
        {
            foreach (var (key, value) in source)
            {
                var field = prefix + key;
                if (value == null) continue;
                switch (key)
                {
                    case "template" when value is JsonValue v && v.TryGetValue<string>(out var t) && Templates.Contains(t):
                    case "extraFolders" when value is JsonValue e && e.TryGetValue<string>(out var x) && x is "ignore" or "tags":
                    case "cleanup" or "keepYear" or "combineVersions" when value is JsonValue b && b.TryGetValue<bool>(out _):
                        target[key] = value.DeepClone();
                        break;
                    case "pattern" when value is JsonValue p && p.TryGetValue<string>(out var pattern):
                        if (pattern.Trim() == "") break;
                        if (pattern.Length > 300 || Pattern.Compile(pattern) == null)
                            throw new ApiError(400, "invalid_field", "Use placeholders such as {studio}/**/{title}. The last part describes the file name.", field);
                        target[key] = pattern.Trim();
                        break;
                    case "folders" when prefix == "" && value is JsonObject folders:
                        var own = new JsonObject();
                        foreach (var (folder, entry) in folders)
                        {
                            if (entry is not JsonObject settings) throw new ApiError(400, "invalid_field", "Expected the settings of a folder.", field + "." + folder);
                            var checkedSettings = new JsonObject();
                            Check(settings, checkedSettings, field + "." + folder + ".");
                            if (checkedSettings.Count > 0) own[folder] = checkedSettings;
                        }
                        target[key] = own;
                        break;
                    default:
                        throw new ApiError(400, "invalid_field", "Unknown setting or invalid value.", field);
                }
            }
            if ((string?)target["template"] == "custom" && target["pattern"] == null && prefix == "")
                throw new ApiError(400, "invalid_field", "A custom template needs a pattern.", prefix + "pattern");
        }
        Check(settings, result, "");
        return result;
    }

    /// <summary>What the plugin reads from one path.</summary>
    public sealed record Entry(string Title, string? Studio, string[] Categories, string? RecordedOn, string[] Tags, string? VersionLabel);

    public static Entry Describe(string? relativeDirectory, string fileName, Options options)
    {
        var folders = (relativeDirectory ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        string? studio = null, date = null, rawTitle = null;
        var categories = new List<string>();
        var extra = new List<string>();
        var template = options.Template == "custom" && Pattern.Compile(options.Pattern ?? "") == null ? "fileName" : options.Template;
        switch (template)
        {
            case "studioTitle":
                if (folders.Length > 0) { studio = folders[0]; extra.AddRange(folders.Skip(1)); }
                rawTitle = stem;
                break;
            case "folderTitle":
                rawTitle = folders.Length > 0 ? folders[^1] : stem;
                extra.AddRange(folders.SkipLast(1));
                break;
            case "categories":
                categories.AddRange(folders.Take(2));
                extra.AddRange(folders.Skip(2));
                rawTitle = stem;
                break;
            case "dateTitle":
                rawTitle = stem;
                extra.AddRange(folders);
                // A file named only by its date takes its title from the folder.
                if (LeadingDate(stem) is { } found && Clean(found.Remainder, options).Title == "" && folders.Length > 0)
                {
                    date = found.Date;
                    rawTitle = folders[^1];
                    extra.RemoveAt(extra.Count - 1);
                }
                else if (LeadingDate(stem) == null && folders.Length > 0 && LeadingDate(folders[^1]) is { } folderDate) date = folderDate.Date;
                break;
            case "custom":
                var values = Pattern.Compile(options.Pattern!)!.Match(folders, stem);
                if (values == null) { rawTitle = stem; break; }
                studio = values.GetValueOrDefault("studio");
                rawTitle = values.GetValueOrDefault("title") ?? stem;
                if (values.GetValueOrDefault("category") is { } category) categories.Add(category);
                if (values.GetValueOrDefault("subcategory") is { } subcategory && categories.Count == 1) categories.Add(subcategory);
                if (values.GetValueOrDefault("date") is { } given && ParseDate(given) is { } parsed) date = parsed;
                if (values.GetValueOrDefault("tag") is { } tag) extra.Add(tag);
                extra.AddRange(values.Extra);
                break;
            default:
                rawTitle = stem;
                extra.AddRange(folders);
                break;
        }
        var cleaned = Clean(rawTitle ?? stem, options);
        date ??= cleaned.Date;
        // The version label comes from the file itself, also when the title comes from a folder.
        var label = rawTitle == stem ? cleaned.Label : Clean(stem, options).Label;
        var title = cleaned.Title is { Length: > 0 } t ? t : stem.Trim() is { Length: > 0 } s ? s : fileName;
        string Short(string value) => value.Trim() is var v && v.Length > 255 ? v[..255].Trim() : v.Trim();
        return new Entry(Short(title), studio is { } st && st.Trim() != "" ? Short(st) : null,
            categories.Select(Short).Where(c => c != "").ToArray(), date,
            options.ExtraFolders == "tags" ? extra.Select(Short).Where(x => x != "").Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [], label);
    }

    // Release markers: resolution, source, codecs, audio and similar tags that scene names append to the title.
    static readonly HashSet<string> Markers = new(StringComparer.OrdinalIgnoreCase)
    {
        "2160p", "1440p", "1080p", "1080i", "720p", "576p", "576i", "480p", "480i", "360p", "4k", "8k", "uhd", "fhd", "hd", "sd",
        "hdr", "hdr10", "hdr10+", "dv", "dovi", "sdr", "10bit", "8bit", "bluray", "blu-ray", "bdrip", "brrip", "bdremux", "remux",
        "webrip", "web-dl", "webdl", "web", "hdtv", "pdtv", "dvdrip", "dvd", "dvdscr", "hdrip", "vhsrip", "cam", "ts",
        "x264", "x265", "h264", "h265", "h.264", "h.265", "hevc", "avc", "av1", "vp9", "xvid", "divx", "mpeg2",
        "aac", "aac2.0", "ac3", "eac3", "dd5.1", "ddp5.1", "dd+", "dts", "dts-hd", "truehd", "atmos", "flac", "mp3", "opus",
        "proper", "repack", "internal", "limited", "multi", "dual", "subbed", "dubbed"
    };
    // Markers that are also ordinary words of a title; see Clean.
    static readonly HashSet<string> Ambiguous = new(StringComparer.OrdinalIgnoreCase)
    {
        "web", "hd", "sd", "ts", "cam", "dual", "multi", "limited", "internal", "proper", "dv", "dvd"
    };
    // Edition markers end the title as well and, with the resolution, label the version.
    static readonly string[] Editions = ["extended", "unrated", "uncut", "theatrical", "remastered", "imax", "3d", "directors cut", "director's cut", "final cut", "special edition"];
    static readonly HashSet<string> Resolutions = new(StringComparer.OrdinalIgnoreCase) { "2160p", "1440p", "1080p", "1080i", "720p", "576p", "576i", "480p", "480i", "360p", "4k", "8k", "uhd" };

    public sealed record Cleaned(string Title, string? Date, string? Label);

    public static Cleaned Clean(string name, Options options)
    {
        string? date = null;
        if (LeadingDate(name) is { } leading) { date = leading.Date; name = leading.Remainder; }
        if (!options.Cleanup) return new Cleaned(Spaces(name), date, null);
        // Names without spaces use dots or underscores as separators.
        bool dotted = !name.Contains(' ');
        if (dotted) name = name.Replace('.', ' ');
        name = name.Replace('_', ' ');
        var words = Words().Matches(name).Select(m => m.Value).ToList();
        var labels = new List<string>();
        int end = words.Count;
        string Bare(int j) => words[j].Trim('[', ']', '(', ')', '{', '}');
        // The marker a word stands for: the word itself, the part before a release group hyphen, or, in a
        // dot-separated name, the word joined with the next one ("DD5" "1" was DD5.1, "H" "264" was H.264).
        string? Marker(int j)
        {
            var bare = Bare(j);
            if (Markers.Contains(bare)) return bare;
            if (dotted && j + 1 < words.Count)
            {
                var pair = bare + "." + Bare(j + 1);
                if (Markers.Contains(pair)) return pair;
                if (pair.Contains('-') && Markers.Contains(pair.Split('-')[0])) return pair.Split('-')[0];
            }
            return bare.Contains('-') && Markers.Contains(bare.Split('-')[0]) ? bare.Split('-')[0] : null;
        }
        string? Edition(int j) => Editions.FirstOrDefault(e => string.Join(' ', words.Skip(j).Take(e.Count(c => c == ' ') + 1).Select(w => w.Trim('[', ']', '(', ')'))).Equals(e, StringComparison.OrdinalIgnoreCase));
        bool Strong(int j) => (Marker(j) is { } m && !Ambiguous.Contains(m)) || Edition(j) != null;
        // A marker that is also an ordinary word ("The Web Series", "Charlotte's Web") only ends the title after a
        // year, or when nothing but such words separates it from an unambiguous marker ("Movie LIMITED 1080p").
        bool ReleaseTag(int i)
        {
            if (i == 0) return false;
            if (YearWord().IsMatch(words[i - 1])) return true;
            for (int k = i + 1; k < words.Count; k++)
            {
                if (Strong(k)) return true;
                if (Marker(k) is not { } m || !Ambiguous.Contains(m)) return false;
            }
            return false;
        }
        for (int i = 0; i < words.Count; i++)
        {
            var marker = Marker(i);
            var edition = Edition(i);
            if (marker != null && Ambiguous.Contains(marker) && edition == null && !ReleaseTag(i)) marker = null;
            if (marker != null || edition != null)
            {
                end = Math.Min(end, i);
                if (marker != null && Resolutions.Contains(marker)) labels.Add(marker.ToLowerInvariant() is "4k" or "uhd" ? "2160p" : marker.ToLowerInvariant());
                if (edition != null) labels.Add(CultureInfo.InvariantCulture.TextInfo.ToTitleCase(edition));
            }
        }
        var kept = words.Take(end).ToList();
        // A release group follows a hyphen at the end: "Title 2019 1080p-GROUP" was cut above; "Title-GROUP" is left alone.
        while (kept.Count > 0 && kept[^1] is "-" or "–") kept.RemoveAt(kept.Count - 1);
        // A year directly before the markers, with or without parentheses.
        if (kept.Count > 1 && YearWord().Match(kept[^1]) is { Success: true } year)
        {
            kept.RemoveAt(kept.Count - 1);
            if (options.KeepYear) kept.Add("(" + year.Groups[1].Value + ")");
        }
        var title = Spaces(string.Join(' ', kept)).Trim(' ', '-', '–', '.', ',');
        var label = labels.Distinct().OrderBy(l => char.IsDigit(l[0]) ? 0 : 1).ToList();
        return new Cleaned(title, date, label.Count > 0 ? string.Join(' ', label) : null);
    }

    static string Spaces(string text) => MultipleSpaces().Replace(text, " ").Trim();

    public static (string Date, string Remainder)? LeadingDate(string name)
    {
        var match = DatePrefix().Match(name);
        if (!match.Success) return null;
        var text = match.Groups[1].Value + "-" + match.Groups[2].Value + "-" + match.Groups[3].Value;
        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return null;
        return (text, name[match.Length..].TrimStart(' ', '-', '_', '.', '–'));
    }
    static string? ParseDate(string text) => LeadingDate(text.Trim())?.Date;

    [GeneratedRegex(@"\S+")]
    private static partial Regex Words();
    [GeneratedRegex(@"^\(?((?:19|20)\d\d)\)?$")]
    private static partial Regex YearWord();
    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultipleSpaces();
    [GeneratedRegex(@"^((?:19|20)\d\d)[-._ ]?(0[1-9]|1[0-2])[-._ ]?(0[1-9]|[12]\d|3[01])(?!\d)")]
    private static partial Regex DatePrefix();

    /// <summary>
    /// A custom template such as <c>{studio}/**/{title}</c>: folder levels separated by slashes, the last part
    /// describing the file name. <c>**</c> stands for any number of folders, <c>*</c> for one ignored folder.
    /// Placeholders are studio, title, category, subcategory, date, tag and ignore.
    /// </summary>
    sealed partial class Pattern
    {
        static readonly string[] Names = ["studio", "title", "category", "subcategory", "date", "tag", "ignore"];
        readonly Regex?[] before, after;
        readonly bool any;
        Pattern(Regex?[] before, Regex?[] after, bool any) { this.before = before; this.after = after; this.any = any; }
        public sealed class Values(Dictionary<string, string> values, List<string> extra) : Dictionary<string, string>(values)
        {
            public List<string> Extra => extra;
        }
        public static Pattern? Compile(string text)
        {
            var parts = text.Trim().Trim('/').Split('/');
            if (parts.Length == 0 || parts.Count(p => p == "**") > 1 || parts[^1] is "**" or "*" || parts.Any(p => p == "")) return null;
            Regex? Segment(string part)
            {
                if (part == "*") return null;
                var regex = "";
                int index = 0;
                foreach (Match m in Placeholder().Matches(part))
                {
                    if (!Names.Contains(m.Groups[1].Value)) throw new ArgumentException(m.Value);
                    regex += Regex.Escape(part[index..m.Index]) + "(?<" + m.Groups[1].Value + ">.+?)";
                    index = m.Index + m.Length;
                }
                return new Regex("^" + regex + Regex.Escape(part[index..]) + "$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            }
            try
            {
                var split = Array.IndexOf(parts, "**");
                var head = split < 0 ? parts : parts[..split];
                var tail = split < 0 ? [] : parts[(split + 1)..];
                if (split < 0) return new Pattern(head.Select(Segment).ToArray(), [], false);
                return new Pattern(head.Select(Segment).ToArray(), tail.Select(Segment).ToArray(), true);
            }
            catch (ArgumentException) { return null; }
        }
        public Values? Match(string[] folders, string stem)
        {
            var segments = folders.Append(stem).ToArray();
            if (any ? segments.Length < before.Length + after.Length : segments.Length != before.Length) return null;
            var values = new Dictionary<string, string>();
            bool Fill(Regex? regex, string segment)
            {
                if (regex == null) return true;
                var m = regex.Match(segment);
                if (!m.Success) return false;
                foreach (var name in Names) if (m.Groups[name].Success && name != "ignore") values[name] = m.Groups[name].Value;
                return true;
            }
            for (int i = 0; i < before.Length; i++) if (!Fill(before[i], segments[i])) return null;
            for (int i = 0; i < after.Length; i++) if (!Fill(after[i], segments[segments.Length - after.Length + i])) return null;
            var extra = any ? segments[before.Length..(segments.Length - after.Length)].ToList() : [];
            return new Values(values, extra);
        }
        [GeneratedRegex(@"\{([a-z]+)\}")]
        private static partial Regex Placeholder();
    }

    /// <summary>The sidecar document for a file and the other files of its folder with the same title.</summary>
    public static JsonObject Document(Entry entry, IEnumerable<(MediaFileInfo File, string? Label)> versions)
    {
        var video = new JsonObject { ["id"] = "video", ["title"] = entry.Title };
        if (entry.RecordedOn != null) video["recordedOn"] = entry.RecordedOn;
        var doc = new JsonObject { ["schemaVersion"] = "1", ["video"] = video };
        var linked = new JsonArray();
        if (entry.Studio != null)
        {
            doc["studios"] = new JsonArray(new JsonObject { ["id"] = "studio", ["name"] = entry.Studio });
            linked.Add("studio");
        }
        if (entry.Categories.Length > 0)
        {
            var categories = new JsonArray(new JsonObject { ["id"] = "category", ["name"] = entry.Categories[0] });
            linked.Add("category");
            if (entry.Categories.Length > 1)
            {
                categories.Add(new JsonObject { ["id"] = "subcategory", ["name"] = entry.Categories[1], ["parentId"] = "category" });
                linked.Add("subcategory");
            }
            doc["categories"] = categories;
        }
        if (entry.Tags.Length > 0)
        {
            doc["tags"] = new JsonArray(entry.Tags.Select((t, i) => (JsonNode)new JsonObject { ["id"] = "tag" + i, ["name"] = t }).ToArray());
            foreach (var i in Enumerable.Range(0, entry.Tags.Length)) linked.Add("tag" + i);
        }
        doc["associatedIds"] = linked;
        doc["versions"] = new JsonArray(versions.Select(v =>
        {
            var hashes = new JsonObject();
            foreach (var key in new[] { "oshash", "sha256" }) if (v.File.Hashes.TryGetValue(key, out var value)) hashes[key] = value;
            var version = new JsonObject { ["fileName"] = v.File.FileName, ["relativeDirectory"] = v.File.RelativeDirectory ?? "", ["hashes"] = hashes };
            if (v.Label != null) version["versionLabel"] = v.Label;
            return (JsonNode)version;
        }).ToArray());
        return doc;
    }

    /// <summary>Finds the metadata of a file. Other files of the folder with the same title become versions.</summary>
    public sealed class Matcher(Database store) : IMetadataMatcher
    {
        public Task<MatchResult?> MatchAsync(MatchRequest request, CancellationToken cancel)
        {
            var settings = request.LibrarySettings.Values.Count == 0 ? null : new JsonObject(request.LibrarySettings.Values.Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
            var file = request.File;
            var options = Options.From(settings, file.FolderId);
            var entry = Describe(file.RelativeDirectory, file.FileName, options);
            var versions = new List<(MediaFileInfo, string?)> { (file, entry.VersionLabel) };
            if (options.CombineVersions && file.FolderId != null)
                using (var db = store.Open())
                {
                    var siblings = db.Rows("""
                        SELECT f.id,f.rel FROM files f WHERE f.folder=$folder AND f.id<>$id AND NOT f.missing
                        AND substr(f.rel,1,length($dir))=$dir AND instr(substr(f.rel,length($dir)+1),'/')=0
                        """, ("folder", file.FolderId), ("id", file.Id), ("dir", string.IsNullOrEmpty(file.RelativeDirectory) ? "" : file.RelativeDirectory.Replace('\\', '/') + "/"));
                    foreach (var row in siblings)
                    {
                        var rel = (string)row["rel"]!;
                        var other = Describe(Path.GetDirectoryName(rel)?.Replace('\\', '/'), Path.GetFileName(rel), options);
                        if (!string.Equals(other.Title, entry.Title, StringComparison.OrdinalIgnoreCase)) continue;
                        versions.Add((PluginMatching.Describe(db, (string)row["id"]!), other.VersionLabel));
                    }
                }
            // A single version needs no label.
            if (versions.Count == 1) versions[0] = (file, null);
            return Task.FromResult<MatchResult?>(new MatchResult
            {
                Document = Document(entry, versions),
                Confidence = MatchConfidence.Exact,
                Note = "From the path " + Path.Combine(file.RelativeDirectory ?? "", file.FileName).Replace('\\', '/')
            });
        }
    }

    /// <summary>The result for sample files of a library, before the plugin is enabled or after a settings change.</summary>
    public static object Preview(Microsoft.Data.Sqlite.SqliteConnection db, string library, JsonObject settings)
    {
        // A sample spread over the folders: up to eight files from each directory, sixty in all.
        var rows = db.Rows("""
            SELECT id,folder,rel FROM (SELECT f.id,f.folder,f.rel,row_number() OVER (PARTITION BY f.folder,rtrim(f.rel,replace(f.rel,'/','')) ORDER BY f.rel) AS n
            FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib AND NOT f.missing AND NOT d.removed) WHERE n<=8 ORDER BY folder,rel LIMIT 60
            """, ("lib", library));
        return rows.Select(row =>
        {
            var rel = (string)row["rel"]!;
            var options = Options.From(settings, (string)row["folder"]!);
            var entry = Describe(Path.GetDirectoryName(rel)?.Replace('\\', '/'), Path.GetFileName(rel), options);
            return new { file = rel, entry.Title, entry.Studio, entry.Categories, entry.RecordedOn, entry.Tags, entry.VersionLabel };
        }).ToArray();
    }
}
