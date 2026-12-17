# pacanido plugins

Plugins are .NET assemblies that run inside the pacanido server. They can identify new files and fill in their metadata from external services, run scheduled tasks, compute additional file hashes and add administration endpoints. Administrators install them in the console under **Metadata sources**, from the catalog or as a package file. Plugins are free; the catalog lists them and links to their source code.

A plugin has the same access as the server: the data volume, the database, the media folders and the network. Install only plugins you trust, ideally open source ones whose code you can read.

For compatible services use **Metadata sources → Add source → Connect an API source**. The [built-in API client](contracts/metadata-source-v1.md) gives each connection a separate identity in the matching and ownership system. Existing API clients see these owners as kind `plugin`. Each connection defaults to manual review. Choose [how each library matches files](README.md#metadata-sources) separately. A source enabled only for reference stays available in the editor and cannot take over videos. The HTTP hash lookup plugin remains available for services with custom templates.

## Using plugins

1. **Metadata sources → Add source → Install from the plugin catalog** lists the plugins of the configured indexes. The default index is [`plugins/index.json`](plugins/index.json) in this repository. Select **Repositories** to add another index.
2. **Install** downloads the package and checks it against the SHA-256 in the index. **Add source → Install from a file** accepts a package directly.
3. Installations, updates and removals take effect when the server starts again. Use **Restart server**. The supplied Compose files set `restart: unless-stopped`, so Docker brings the server back on its own.
4. Open the plugin, enter its settings and select the libraries it should work in.
5. In each library, the **Metadata** tab orders the enabled plugins by priority. **Configure** next to a plugin holds its settings for that library.

## Updating a plugin

Open **Metadata sources**. Leave the plugin installed so it keeps its settings, library assignments and ownership of imported videos.

- **Check for updates** queries the configured repositories. Each available update shows its repository and an **Update to …** button next to the installed plugin. Choose the version from a repository you trust. You can also check an individual plugin under **Manage → Overview → Updates**.
- If you have a ZIP, choose **Manage → Settings → Update from file**. The package must have the same plugin ID and a newer compatible version.

The current version stays active until you select **Restart server** and confirm. You can prepare several updates before restarting once. After the restart, check the installed version and status. **Folder and file names** is built in and updates with the server.

## Ownership and priority

A video can have one owner, either a metadata source or an API key. The owner alone changes the video; a takeover moves the whole video, with all its versions, to another owner and replaces its metadata with the new owner's result.

- A plugin takes over unlocked videos without an owner and videos of plugins below it in the library's order. Videos of plugins above it, of API keys and locked videos are left alone: the plugin's result waits under **Catalog → Suggestions**, and accepting it takes the video over.
- **Locked** videos keep manual corrections. The lock is set and removed in the file details of the console, or by an API key or plugin that states it explicitly.
- A video loses its owner when its plugin is removed or its API key is disabled. **Hand over** on the library's **Metadata** tab asks a plugin to take all videos without an owner; it replaces their metadata when it recognizes them and leaves the others as they are.
- **Release this version** in the file details detaches a file from its video, so the plugins match it again.

## The file name plugin

The built-in plugin `org.pacanido.filenames` (**Folder and file names**) creates a video for every file that no other plugin recognizes. It is installed with the server, always comes last in a library's order and waits until every other enabled plugin has answered for a file. Enable it on the library's **Metadata** tab: choose **Enable…**, check the **Preview** and choose **Enable with these settings**.

- **Templates** describe how the path below the media folder becomes fields: file name only, studio / title, folder as title, category / subcategory / title, date and title, or a custom pattern such as `{studio}/**/{date} {title}` with the placeholders `{studio}`, `{title}`, `{category}`, `{subcategory}`, `{date}`, `{tag}` and `{ignore}`. `*` stands for one folder, `**` for any number. Paths that do not fit receive at least a title from the file name.
- **Title cleanup** turns `The.Big.Trip.2019.1080p.BluRay.x264-GROUP.mkv` into "The Big Trip (2019)": dots and underscores become spaces in names without spaces, release markers are removed and a leading date becomes the recording date. **Keep the year** controls "(2019)".
- **Combine versions** makes files in one folder with the same cleaned title one video; the removed markers, such as 1080p or Extended, label the versions.
- Folder levels the template does not use are ignored or added as tags, and each media folder can use its own template.

The file name plugin writes standard fields only, so it suits every profile. It never takes over videos without an owner on its own; use **Hand over** for that.

## Profiles

A profile names the metadata standard of a library: labels, the meaning of custom fields and external IDs, and the codes of coded fields. Profiles live in the catalog under **System → Profiles**: the built-in `org.pacanido.standard`, profiles that plugins bring along, and profiles the administrator uploads or downloads from a URL. Each library uses one profile, selected on the library's **Metadata** tab. It can change while no record uses custom fields, coded fields or external IDs.

A plugin bundles profiles as `profiles/*.json` in its package, each `{"id":"org.acme.profile","name":"Acme","description":"…","definition":{"labels":{},"externalIds":{},"codes":{}}}`. They are registered when the server starts, even while the plugin is disabled, and a new package version revises them. A new revision may add codes and labels but must keep the meaning of existing codes and external ID sources. The manifest field `profiles` lists the profiles the plugin writes; `["*"]` or no field means any. A plugin can be enabled only in libraries whose profile it supports.

### Profile revisions

pacanido counts the changes of each installed profile in its local `revision`: 1 when the profile is added, one more for each change of its definition or publisher revision. The revision drives the profile's ETag and change events and appears in sidecar exports of this server.

A profile file can also carry the optional `publisherRevision`, a whole number from 1 to 2^53−1 that its publisher raises with every published change, for example `{"id":"org.example.archive","name":"Archive","publisherRevision":3,"definition":{…}}`. Metadata sources state their [minimum profile revisions](contracts/metadata-source-v1.md#profile-revisions) in this number, so a new installation that imports revision 3 can use a source that requires 3 at once, at local revision 1. The rules apply to uploads, URL downloads, **Check for update** and bundled plugin profiles alike:

| Installed | File | Result |
| --- | --- | --- |
| Nothing | Revision 3 | Added at local revision 1 with publisher revision 3. |
| No publisher revision | First file with one | Accepted after the usual compatibility checks, whatever the local revision. |
| Revision 3 | Revision 3, same definition | Nothing changes. The order of JSON keys does not matter; name and description are updated. |
| Revision 3 | Revision 3, other definition | Refused with 409 `profile_revision_conflict`. |
| Revision 3 | Revision 7 | Accepted if compatible, also when numbers are skipped. The local revision goes up by one, even if the definition stays the same. |
| Revision 7 | Revision 5 | Refused with 409 `profile_rollback`. |
| Revision 7 | No revision | Refused with 409 `profile_unversioned` if the definition differs; otherwise nothing changes and revision 7 stays. |
| No publisher revision | No revision | Unchanged behavior: the local revision counts the changes. |

A refused file leaves the installed profile untouched. A plugin package that downgrades a bundled profile to a lower publisher revision keeps the newer one and lists the refusal among the plugin's profile errors. Profiles without a publisher revision keep working; sources that require a minimum revision compare their local revision instead, which is not comparable across servers. Publisher revisions need pacanido 0.1.0-rc.27 or later; older servers ignore the field.

## Matching

A plugin that matches metadata checks each new file once, after the server has analyzed and hashed it. Exact matches are imported right away; turn off **Import exact matches automatically** to confirm each one under **Catalog → Suggestions**. Probable matches always wait there. **Check unmatched files again** queues the files without a match or with an error once more, for example after changing the settings. A [metadata source](README.md#metadata-sources) can also ask again on its own every week or month.

When a plugin throws errors on five files in a row, the server stops calling it and shows the last error. **Enable** starts it again. A disabled plugin's code is not loaded at the next start. If a plugin keeps the server from starting, set `PACANIDO_SAFE_MODE=1` to start without any plugin, then remove it.

## The HTTP hash lookup plugin

The reference plugin `org.pacanido.hash-lookup` asks a web service of your choice about each new file. Set **Lookup URL** to a template such as `https://metadata.example/lookup/{oshash}`; `{sha256}`, `{size}`, `{fileName}` and the names of plugin hashes work as well. With an API key, the plugin sends it in the header named under **Authentication header**.

The service answers `404` when it does not know the file. Otherwise it returns a [sidecar document](contracts/sidecar-v1.schema.json), as exported by `GET /api/provider/libraries/{library}/videos/{id}/export`, or this envelope around one:

```json
{
  "document": { "schemaVersion": "1", "video": { "id": "v1", "title": "Signal study" }, "versions": [ { "hashes": { "oshash": "e1cd9aff5da0dca5" } } ] },
  "confidence": "exact",
  "note": "Found by OSHash",
  "assets": { "artwork/signal.jpg": "https://cdn.example/signal.jpg" }
}
```

Image paths in the document are absolute URLs or relative to the lookup URL, unless `assets` maps them. A `profile` member from older services is ignored: profiles come from the catalog.

### Switching from HTTP lookup

For a template ending in `/lookup/{oshash}` or `/lookup/{sha256}` with the default Authorization header, open **Metadata sources → HTTP hash lookup → Settings**. Resolve suggestions and select **Verify and switch**. The service must implement v1 under the displayed base URL. For example, `https://metadata.example/api/lookup/{oshash}` requires `https://metadata.example/api/v1/capabilities`. Enter a service key if necessary. The previous key stays with the plugin.

The switch transfers ownership, priorities, grants, handovers and applied or dismissed matches in one transaction. Locks and metadata stay intact. The new connection uses only the original hash algorithm, starts with manual review and inherits the plugin's enabled state. The original package and settings remain installed but disabled. Custom templates and custom authentication headers continue to use the plugin. A failed verification leaves the previous setup unchanged.

## How a match is imported

A matcher returns a sidecar document. The server turns it into one atomic import through the metadata management API, with the plugin acting as its own provider:

- **Profile.** The document is written in the library's profile. A plugin that names profiles in its manifest is enabled only where one of them is selected.
- **Versions.** Each entry in `versions` is looked up by hash, or by `fileName` and `relativeDirectory`, among the library's present files. If one of them already belongs to a video, the plugin takes that video over, as described under *Ownership and priority*, and its result replaces the video's metadata, links and uploaded images; unassigned files become versions of it, files of other videos stay where they are. If the plugin may not take it over, the result waits as a suggestion. Without `versions`, the matched file is the only version.
- **Lock.** `MatchResult.Locked` set to true or false states the lock and lets the plugin change a locked video it owns; null leaves locked videos alone.
- **Records.** Explicit links and unique `externalId1` matches identify people and studios. Primary name matches alone require review under **Catalog → Suggestions**. Alternative names are searchable and never used for identity. Categories can match by `externalId1`. Other records can match by primary name within their kind.
- **Person details.** When a match identifies one existing person, the server fills missing fields and a missing portrait. It keeps existing values, including the name, zero and false. A blank string counts as missing. New social links fill free slots without duplicating existing links. The server skips these additions if several records match, several entries refer to the same person, external IDs conflict, or a match by name has conflicting birth dates.
- **Images.** Preview images, portraits and sprite sheet images are downloaded or taken from the result, staged and attached in the same import. An image that cannot be loaded is left out; the metadata is imported anyway.

Validation, revisions and the synchronization journal are the same as for external providers. Clients see the import in `changes` like any other edit.

## Writing a plugin

This part is for developers. A plugin is a .NET class library that the server loads when it starts. It can provide any combination of these parts:

| Part | Interface | What it does |
| --- | --- | --- |
| Entry point | `IPlugin` | Required, exactly one public implementation. Registers services and maps administration endpoints. |
| Metadata matcher | `IMetadataMatcher` | Receives each new file of its libraries and returns metadata as a [sidecar document](#the-sidecar-document), or null. |
| Scheduled task | `IScheduledTask` | Runs repeatedly while the plugin is enabled, for example to refresh data from a service. |
| Hash algorithm | `IHashAlgorithm` | Computes an additional hash once per file, for services that identify files by their own hash. |
| Administration endpoints | `IPlugin.MapEndpoints` | HTTP endpoints below `/admin/plugins/{id}/api/` that only administrators reach. |

The interfaces and their documentation comments are in [`Plugin.cs`](src/Pacanido.Plugins.Abstractions/Plugin.cs). Two complete plugins show them in use: the project template in [`plugins/Template`](plugins/Template) and the [HTTP hash lookup plugin](plugins/HashLookup/HashLookupPlugin.cs).

**Contents:** [Getting started](#getting-started) · [The plugin API](#the-plugin-api) · [The sidecar document](#the-sidecar-document) · [Scheduled tasks and the provider API](#scheduled-tasks-and-the-provider-api) · [Hash algorithms](#hash-algorithms) · [Administration endpoints](#administration-endpoints) · [plugin.json](#pluginjson) · [Debugging](#debugging) · [Packaging](#packaging) · [Publishing in the catalog](#publishing-in-the-catalog)

### Getting started

You need the .NET 10 SDK and a pacanido server, 0.1.0-rc.12 or later, for example the one from the supplied Compose file.

1. **Get the plugin API package.** Download `Pacanido.Plugins.Abstractions.*.nupkg` from the assets of a [server release](https://github.com/datavisionzero/pacanido/releases) into a folder and add that folder as a package source:

   ```sh
   dotnet nuget add source ~/pacanido-packages --name pacanido
   ```

2. **Create a project from the template.** Clone this repository, or download the `plugins/Template` folder, and run:

   ```sh
   dotnet new install plugins/Template
   dotnet new pacanido-plugin -n Acme.Lookup --pluginId org.acme.lookup
   cd Acme.Lookup && dotnet build
   ```

   The project contains `plugin.json`, an `IPlugin` and a working matcher that asks a web service by OSHash. It references the plugin API with `ExcludeAssets="runtime"` because the server provides that assembly, and sets `EnableDynamicLoading` so the build output contains every dependency.

3. **Load the build output in the server.** `PACANIDO_PLUGIN_PATHS` names build directories that the server loads like installed packages; separate several like `PATH`. With Compose, put a `compose.override.yaml` next to `compose.yaml`:

   ```yaml
   services:
     pacanido:
       environment:
         PACANIDO_PLUGIN_PATHS: /plugins/acme
         Logging__LogLevel__Plugin.org.acme.lookup: Debug
       volumes:
         - ../Acme.Lookup/bin/Debug/net10.0:/plugins/acme:ro
   ```

   Start the server with `docker compose up -d`. To run it from source instead, use `dotnet run --project src/Pacanido` with `PACANIDO_PLUGIN_PATHS` set and `ffmpeg` and `ffprobe` on the `PATH`; then a debugger attached to the server process stops at breakpoints in the plugin.

4. **Turn it on.** The plugin appears under **Metadata sources**. Choose **Manage**, enter its settings on the **Settings** tab and select the libraries it works in on the **Libraries** tab. The library's **Metadata** tab sets its priority. The plugin now receives the library's files: see [How matchers are called](#how-matchers-are-called).

5. **Change and try again.** The server loads plugin code once, when it starts. After `dotnet build`, restart the server (`docker compose restart`). **Check unmatched files again** on the plugin's page queues the files without a match or with an error once more. Files the plugin already imported are not matched again; **Release this version** in the file details, or a new library, gives you fresh files.

### The plugin API

The project references the [`Pacanido.Plugins.Abstractions`](src/Pacanido.Plugins.Abstractions/Plugin.cs) package. The plugin API has its own version, `1.x`; 1.1.0 adds library settings, profiles, ownership and `MatchResult.Locked` for servers from 0.1.0-rc.12. Plugins name its major version in `pluginApi`. A plugin built against any 1.x package binds to the assembly the server provides; a plugin that uses members added in 1.1 sets `minServerVersion` to `0.1.0-rc.12` or later.

```csharp
public sealed class AcmePlugin : IPlugin
{
    public void ConfigureServices(IServiceCollection services, IPluginContext context) =>
        services.AddHttpClient("acme", client => client.Timeout = TimeSpan.FromSeconds(30));
}

public sealed class AcmeMatcher(IPluginContext context, IHttpClientFactory clients) : IMetadataMatcher
{
    public async Task<MatchResult?> MatchAsync(MatchRequest request, CancellationToken cancel)
    {
        if (!request.File.Hashes.TryGetValue("oshash", out var oshash)) return null;
        var endpoint = context.Settings.GetString("endpoint");
        using var response = await clients.CreateClient("acme").GetAsync($"{endpoint}/scenes/by-oshash/{oshash}", cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;   // the service does not know the file
        response.EnsureSuccessStatusCode();                                // other errors fail the file
        var scene = (await response.Content.ReadFromJsonAsync<JsonObject>(cancel))!;
        // ToSidecar maps the answer to a sidecar document, see "The sidecar document".
        return new MatchResult { Document = ToSidecar(scene, request.File), Confidence = MatchConfidence.Exact, Note = "Found by OSHash" };
    }
}
```

| Interface | Purpose |
| --- | --- |
| `IPlugin` | Entry point. Exactly one public implementation per plugin. Registers services and maps administration endpoints below `/admin/plugins/{id}/api/`, which only administrators reach. |
| `IMetadataMatcher` | Called once for each analyzed file in the plugin's libraries that is unassigned, handed over to it, or belongs to a video it may take over. `MatchRequest.VideoId` names the current video, `ProfileId` the library's profile and `LibrarySettings` the plugin's settings for that library. Returns a `MatchResult` with a sidecar document, its confidence and its images, or null. With several matchers, the first result that is not null counts. |
| `IScheduledTask` | Runs repeatedly while the plugin is enabled, at least a minute apart. The console shows the last run and error. |
| `IHashAlgorithm` | Computes an additional hash once per file in the plugin's libraries. Matchers see it in `MediaFileInfo.Hashes`, and versions in a result can name it. |

Each plugin gets its own service container with `IPluginContext`, logging (`ILogger<T>`) and `IHttpClientFactory`. Without own registrations for an interface, all public implementations in the plugin assembly are used; register them yourself to choose. Implementations are singletons, so keep per-file state in local variables.

`IPluginContext` provides:

| Member | Use |
| --- | --- |
| `Settings`, `GetLibrarySettings(library)` | The values the administrator entered, as declared in `plugin.json`. Read them on every call: changes apply without a restart. |
| `DataDirectory` | A directory in the data volume for caches and state. It survives updates and is part of the backup. |
| `Logger` | A logger in the server log, named `Plugin.{id}`. |
| `LibraryIds` | The libraries the plugin is enabled for. |
| `ProviderApi` | An `HttpClient` for the [metadata management API](contracts/README.md) with the plugin's own provider key and write access to its libraries. Use relative paths such as `api/provider/libraries/{library}/files`. |
| `OpenDatabase()` | A connection to the server's SQLite database. Read freely; keep plugin tables prefixed with `plugin_`. Change shared metadata through matcher results or `ProviderApi`, so that validation, ownership and client synchronization stay consistent. |
| `PluginId`, `Version`, `ServerVersion`, `Services`, `IsAdministrator(http)` | Identity, the plugin's service provider and an administrator check for own endpoints. |

A plugin runs in its own assembly load context, so it can bring dependencies in other versions than the server's. The plugin API, .NET and ASP.NET are shared with the server. Build for `net10.0` without a runtime identifier, so the same package runs on x86-64 and ARM64.

#### How matchers are called

The server calls matchers in the background, a few files at a time, after it has analyzed a file and computed its OSHash, its SHA-256 when the library uses it, and the hashes of the plugin's own hash algorithms. `MatchRequest.File` carries the file name, its directory below the media folder, size, duration, resolution, hashes and its absolute `Path` for plugins that read the file themselves.

- Return **null** when the service does not know the file. The file counts as *without match* and is not asked again until **Check unmatched files again**.
- Return `MatchConfidence.Exact` for a certain identification, for example by hash. It is imported right away unless the administrator turned that off. `Probable`, for example a match by name, always waits under **Catalog → Suggestions**; put the reason in `Note`.
- **Throw** for errors such as an unreachable service. The file is marked as failed with the exception's message, and five failures in a row stop the plugin (see [Debugging](#debugging)). Pass the `CancellationToken` on: a call is cancelled after two minutes.
- A file that already belongs to a video has `VideoId` set. The result replaces that video's metadata if the plugin may take it over, as described under [Ownership and priority](#ownership-and-priority).

### The sidecar document

A matcher describes what it found as a sidecar document, the same format that [`GET …/videos/{id}/export`](contracts/README.md#synchronization-and-portability) produces and the [import API](contracts/README.md#synchronization-and-portability) accepts. The JSON schema is [`contracts/sidecar-v1.schema.json`](contracts/sidecar-v1.schema.json). Exporting a video of your library is the quickest way to see a complete real document.

```json
{
  "video": {
    "id": "video",
    "title": "Signal study",
    "description": "A calm study of test signals.",
    "recordedOn": "2024-05-17",
    "externalId1": "sc-1042",
    "sourceId": "acme",
    "sourceUrl": "https://acme.example/scenes/1042",
    "primaryPreviewImageId": "cover"
  },
  "studios": [ { "id": "northlight", "name": "Northlight", "externalId1": "st-7" } ],
  "sources": [ { "id": "acme", "name": "Acme", "websiteUrl": "https://acme.example" } ],
  "people": [ { "id": "mara", "name": "Mara Lind", "externalId1": "pf-31", "portrait": "people/mara.jpg" } ],
  "credits": [ { "videoId": "video", "personId": "mara", "role": "Actor", "sortOrder": 0 } ],
  "genres": [ { "id": "doc", "name": "Documentary" } ],
  "tags": [ { "id": "outdoor", "name": "Outdoor" } ],
  "categories": [
    { "id": "nature", "name": "Nature" },
    { "id": "coast", "name": "Coast", "parentId": "nature" }
  ],
  "associatedIds": [ "northlight", "doc", "outdoor", "coast" ],
  "previewImages": [ { "id": "cover", "path": "cover.jpg" } ],
  "versions": [
    { "fileName": "signal-study.mkv", "relativeDirectory": "Northlight", "versionLabel": "1080p", "hashes": { "oshash": "e1cd9aff5da0dca5" } }
  ]
}
```

**Structure.**

- **IDs are local to the document.** Every `id` names an entry within this document only and must be unique across all its lists. The server maps them to its own IDs. Any text works; `"video"` is a good choice for the video.
- **`video`** needs `id` and `title` (up to 255 characters). Dates such as `recordedOn` and `publishedOn` are `yyyy-MM-dd`.
- **Records** in `people`, `studios`, `sources`, `genres`, `tags` and `categories` need `id` and `name`. A category names its parent with `parentId`, a studio its owner with `ownerPersonId`.
- **Links to the video:** studios, genres, tags and categories by listing their IDs in `associatedIds`; people with `credits` (`role` is `Actor` or `Director`, `videoId` is the video's ID); the source with `video.sourceId`.
- **Reuse.** Give people and studios stable external IDs so that the server can recognize them after a rename. Without an explicit link or a unique `externalId1` match, matching primary names require [administrator review](#how-a-match-is-imported). Alternative names never establish identity. Categories can match by `externalId1` or name under the same parent. Other kinds match by name within their kind.
- **Person details.** Include available details on every match, even for people who appeared in earlier videos. Use `description` for a biography, `websiteUrl` for a website and `customSocialUrl1` through `customSocialUrl3` for distinct social links. These fields work with every profile. [Importing a match](#how-a-match-is-imported) can fill gaps in existing records. Already imported files are not automatically matched again. To update those people independently, use the provider API with `If-Match` as in the scheduled task example below.
- **Profile fields.** `externalId1` and `externalId2` (up to 36 characters), the `custom…` fields and coded fields such as `people[].genderId` mean what the library's profile says. A plugin that writes them lists its profiles in `profiles` in `plugin.json`, ideally its own [bundled profile](#bundled-profiles). `schemaVersion`, `profileId` and `profileRevision` can be left out; the server fills them in.
- **The result replaces the description.** A result for an existing video replaces its fields, credits, links, cover and uploaded images. Always return everything you know about the video, not only what changed.

**Versions.** `versions` lists the files of the video, each found among the library's present files by one of its `hashes` (`oshash`, `sha256` or the name of a plugin hash) or by `fileName` and `relativeDirectory`. `versionLabel` names the version, for example "1080p". The matched file always belongs to the video: when `versions` does not contain it, it is added; when `versions` is left out, it is the only version. Files that belong to other videos stay where they are.

**Images.** `previewImages` lists the video's images and `video.primaryPreviewImageId` picks the cover; `people[].portrait` holds a portrait; sprite sheets go in `versions[].spriteSheets`. Each is a relative path such as `cover.jpg` (no leading `/`, no `..`), and `MatchResult.Assets` supplies the image for that path, as a URL the server downloads or as bytes. Images are JPEG, PNG or static WebP, at most 16 MiB. An image that cannot be loaded is left out and the metadata is imported anyway; the server log names it.

Building the document in C#, with people and their portraits:

```csharp
var document = new JsonObject
{
    ["video"] = new JsonObject { ["id"] = "video", ["title"] = (string?)scene["title"] ?? request.File.FileName,
        ["externalId1"] = (string?)scene["id"], ["primaryPreviewImageId"] = "cover" },
    ["people"] = new JsonArray(),
    ["credits"] = new JsonArray(),
    ["previewImages"] = new JsonArray(new JsonObject { ["id"] = "cover", ["path"] = "cover.jpg" })
};
var result = new MatchResult { Document = document, Confidence = MatchConfidence.Exact };
result.Assets["cover.jpg"] = PluginAsset.FromUrl(new Uri((string)scene["image"]!));

var order = 0;
foreach (var performer in scene["performers"]?.AsArray() ?? [])
{
    var id = "person" + order;
    var person = new JsonObject { ["id"] = id, ["name"] = (string?)performer!["name"], ["externalId1"] = (string?)performer["id"] };
    if ((string?)performer["image"] is { } image)
    {
        person["portrait"] = $"people/{id}.jpg";
        result.Assets[$"people/{id}.jpg"] = PluginAsset.FromUrl(new Uri(image));
    }
    document["people"]!.AsArray().Add(person);
    document["credits"]!.AsArray().Add(new JsonObject { ["videoId"] = "video", ["personId"] = id, ["role"] = "Actor", ["sortOrder"] = order++ });
}
return result;
```

The server validates the document like any import. When it rejects one, the file is marked as failed with the reason and the field, for example `Check the credit target, role and order. (credits)`, and the plugin's page lists it.

### Scheduled tasks and the provider API

A scheduled task runs about 30 seconds after the server starts and then again `Interval` after each run ends, at least a minute apart. The plugin's page shows the last run and error; a failing task does not stop the plugin. Tasks often use `ProviderApi`, which acts as the plugin with its own provider key, to read and change records. This task refreshes the website of every studio that has an Acme ID:

```csharp
public sealed class StudioRefresh(IPluginContext context, IHttpClientFactory clients, ILogger<StudioRefresh> log) : IScheduledTask
{
    public string Name => "Refresh studio links";
    public TimeSpan Interval => TimeSpan.FromHours(24);

    public async Task RunAsync(CancellationToken cancel)
    {
        var acme = clients.CreateClient("acme");
        var endpoint = context.Settings.GetString("endpoint");
        foreach (var library in context.LibraryIds)
        {
            // Lists return up to 500 entries; continue with &offset= for more.
            var studios = await context.ProviderApi.GetFromJsonAsync<JsonArray>(
                $"api/provider/libraries/{library}/records/studios?limit=500", cancel) ?? [];
            foreach (var studio in studios.OfType<JsonObject>())
            {
                if ((string?)studio["externalId1"] is not { } externalId) continue;
                var info = await acme.GetFromJsonAsync<JsonObject>($"{endpoint}/studios/{externalId}", cancel);
                if (info?["website"] is not JsonValue website || (string?)website == (string?)studio["websiteUrl"]) continue;

                // Record changes name the revision they are based on: pass the ETag of the GET as If-Match.
                var path = $"api/provider/libraries/{library}/records/studios/{studio["id"]}";
                using var current = await context.ProviderApi.GetAsync(path, cancel);
                current.EnsureSuccessStatusCode();
                using var patch = new HttpRequestMessage(HttpMethod.Patch, path) { Content = JsonContent.Create(new { websiteUrl = (string?)website }) };
                patch.Headers.IfMatch.Add(current.Headers.ETag!);
                using var response = await context.ProviderApi.SendAsync(patch, cancel);
                if (!response.IsSuccessStatusCode) log.LogWarning("Studio {Studio} not updated: {Status}", studio["id"], (int)response.StatusCode);
            }
        }
    }
}
```

The [provider contract](contracts/README.md) and [`contracts/openapi-v1.json`](contracts/openapi-v1.json) describe every endpoint. The same ownership rules apply to the plugin as to API keys: it changes only videos it owns, and locked videos only when it states the lock.

### Hash algorithms

A hash algorithm runs once for each file in the plugin's libraries, before the plugin's matchers see the file. Its `Name` is 2 to 32 lowercase letters and digits, not `oshash` or `sha256`; the result is text of up to 512 characters. A file gets 15 minutes. When the algorithm fails for a file, the error is recorded and matchers see that file without the hash.

```csharp
public sealed class HeadHash : IHashAlgorithm
{
    public string Name => "acmehead";

    // SHA-1 of the first MiB, as the Acme service identifies files.
    public async Task<string> ComputeAsync(Stream content, MediaFileInfo file, CancellationToken cancel)
    {
        var buffer = new byte[Math.Min(content.Length, 1 << 20)];
        await content.ReadExactlyAsync(buffer, cancel);
        return Convert.ToHexStringLower(SHA1.HashData(buffer));
    }
}
```

A matcher reads it as `request.File.Hashes["acmehead"]`, and a version in a result can name it: `"hashes": { "acmehead": "…" }`.

### Administration endpoints

`MapEndpoints` maps ASP.NET minimal API endpoints below `/admin/plugins/{id}/api/`. Only signed-in administrators reach them, and they answer `503` while the plugin is disabled. From a browser with the console's session, requests other than GET need the header `X-Pacanido-Request: admin`.

```csharp
public void MapEndpoints(IEndpointRouteBuilder endpoints, IPluginContext context)
{
    // GET /admin/plugins/org.acme.lookup/api/status
    endpoints.MapGet("/status", () => new { version = context.Version, libraries = context.LibraryIds.Count });
    // POST /admin/plugins/org.acme.lookup/api/cache/clear
    endpoints.MapPost("/cache/clear", () =>
    {
        foreach (var file in Directory.EnumerateFiles(context.DataDirectory, "*.json")) File.Delete(file);
        return Results.NoContent();
    });
}
```

### plugin.json

Every plugin has a `plugin.json` next to its assembly, at the root of the package:

```json
{
  "id": "org.acme.lookup",
  "name": "Acme lookup",
  "version": "1.0.0",
  "pluginApi": 1,
  "minServerVersion": "0.1.0-rc.12",
  "assembly": "Acme.Lookup.dll",
  "description": "Looks up files at Acme.",
  "author": "Acme",
  "sourceUrl": "https://github.com/acme/pacanido-lookup",
  "profiles": ["*"],
  "settings": [
    { "key": "endpoint", "label": "Service URL", "type": "url", "required": true, "description": "For example https://api.acme.example" },
    { "key": "apiKey", "label": "API key", "type": "secret" },
    { "key": "limit", "label": "Requests per minute", "type": "number", "default": 30 }
  ],
  "librarySettings": [
    { "key": "region", "label": "Region", "type": "choice", "options": ["eu", "us"], "default": "eu" }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `id` | Required. Lowercase, dotted, at most 100 characters, such as `org.acme.lookup`. It never changes: it identifies the plugin across updates. |
| `name` | Required. Shown in the console, up to 100 characters. |
| `version` | Required. A semantic version such as `1.2.0`. |
| `pluginApi` | Required. The major version of the plugin API, currently `1`. |
| `assembly` | Required. The file name of the main assembly, the one that contains the `IPlugin`. |
| `minServerVersion` | The oldest pacanido version the plugin runs on. Use `0.1.0-rc.12` or later for plugin API 1.1 features. |
| `description`, `author` | Shown in the console, up to 1000 and 200 characters. |
| `sourceUrl` | An http or https link to the source code. |
| `profiles` | The profiles the plugin writes; `["*"]` or no field means any. The plugin can be enabled only in libraries with one of these profiles. |
| `settings` | Settings for the whole server, on the plugin's page. Read with `context.Settings`. |
| `librarySettings` | Settings for each library, under **Configure** on the library's **Metadata** tab. Read with `request.LibrarySettings` or `context.GetLibrarySettings(library)`. |

Each setting has a `key` (letters, digits and underscores, starting with a letter, unique), a `label` and a `type`: `text`, `secret`, `url`, `number`, `boolean` or `choice` with `options`. `required`, `description` (help text below the field) and `default` are optional. Read values with `GetString`, `GetNumber` and `GetBoolean`; a value that is not set is null, or the default. Secrets are never sent back to the console. `settings` existed in plugin API 1.0; `librarySettings` and `profiles` were added in 1.1, so plugins without them keep working.

#### Bundled profiles

A plugin that writes profile fields can bring its own profile as `profiles/*.json` in the package, each `{"id":"org.acme.profile","name":"Acme","description":"…","definition":{"labels":{},"externalIds":{},"codes":{}}}`. Add the folder to the project so that it is published:

```xml
<None Include="profiles/*.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
```

See [Profiles](#profiles) above for how the server registers and revises them.

### Debugging

**The server log.** `context.Logger` writes as `Plugin.{id}`, loggers from the service container under their class names. `docker compose logs -f pacanido` follows the log. Raise the level for one plugin with the environment variable `Logging__LogLevel__Plugin.org.acme.lookup=Debug`, for your own classes with `Logging__LogLevel__Acme.Lookup=Debug`.

The **Overview** of **the plugin's page** under **Metadata sources** shows:

- the status: *Running*, *Disabled*, *Stopped after errors*, *Failed to load* with the reason, or *Installs at restart*,
- how many files were imported, wait for confirmation, had no match or failed, and the last ten failures with file name and message,
- the last run and error of each scheduled task,
- what the plugin provides: matching, tasks, hashes, endpoints.

**When the plugin stops.** An exception from `MatchAsync`, including the two-minute timeout (*Timed out.*), fails the file. Five failures in a row stop the plugin with *Stopped after 5 failures in a row* and the last error; a successful call resets the count. **Enable** starts it again. A result the server rejects fails only that file and does not count. A plugin that keeps the server from starting is skipped with `PACANIDO_SAFE_MODE=1`.

**Common problems.**

| Message or symptom | Cause |
| --- | --- |
| Not listed at all; the log says *Plugin in … skipped* | `plugin.json` is missing or invalid. The log names the field. |
| *The plugin assembly must contain exactly one public IPlugin implementation.* | No public `IPlugin`, or more than one. |
| *Could not load file or assembly …* | A dependency is missing from the directory. Load the `dotnet build` output with `EnableDynamicLoading`, or package with `dotnet publish`. |
| *The plugin needs plugin API …* or *needs pacanido … or later* | `pluginApi` or `minServerVersion` does not fit the server. |
| *Invalid hash algorithm name …* | A hash algorithm's `Name` breaks the rules under [Hash algorithms](#hash-algorithms). |
| Files show *without match* | The matcher returned null, for example because a setting is empty. Check the settings, then **Check unmatched files again**. |
| *The match uses fields of the profile …, but the library uses …* | The document uses profile fields and names another profile. List the supported profiles in `plugin.json`. |
| Results wait under Suggestions although they are exact | The video is locked or belongs to an API key or a plugin with a higher priority, or the administrator turned off automatic imports. |
| A matcher never sees a file | The file is still being analyzed or hashed, the plugin is not enabled for the library, or the file belongs to a video the plugin may not take over. |
| A hash is missing in `request.File.Hashes` | The hash algorithm failed for that file. The log has the error. |
| Code changes have no effect | The server loads plugin code at start. Restart it after each build. |

### Packaging

A package is a ZIP file with `plugin.json` at its root and the published assemblies beside it, without `Pacanido.Plugins.Abstractions.dll`. In a clone of this repository, [`scripts/package-plugin.sh`](scripts/package-plugin.sh) builds one; it needs the .NET SDK and Python 3:

```sh
sh scripts/package-plugin.sh path/to/Acme.Lookup dist
```

It runs `dotnet publish -c Release`, leaves out the plugin API assembly and debug symbols, and writes `dist/ID-VERSION.zip`. It prints the file name and the SHA-256 for the catalog. Packages are at most 256 MiB unpacked. Administrators install them under **Metadata sources → Add source → Install from a file**.

### Publishing in the catalog

Attach the package to a release of your repository and open a pull request that adds it to [`plugins/index.json`](plugins/index.json):

```json
{
  "id": "org.acme.lookup",
  "name": "Acme lookup",
  "description": "Looks up files at Acme.",
  "author": "Acme",
  "sourceUrl": "https://github.com/acme/pacanido-lookup",
  "versions": [
    { "version": "1.0.0", "pluginApi": 1, "minServerVersion": "0.1.0-rc.12",
      "url": "https://github.com/acme/pacanido-lookup/releases/download/v1.0.0/org.acme.lookup-1.0.0.zip", "sha256": "…" }
  ]
}
```

The catalog offers the newest version whose `pluginApi` and `minServerVersion` fit the server. Entries need public source code. pacanido does not host plugin packages. You can also publish your own index and ask administrators to add its URL under **Metadata sources → Add source → Install from the plugin catalog → Repositories**.
