# pacanido plugins

Plugins are .NET assemblies that run inside the pacanido server. They can identify new files and fill in their metadata from external services, run scheduled tasks, compute additional file hashes and add administration endpoints. Administrators install them in the console under **Plugins**, from the catalog or as a package file. Plugins are free; the catalog lists them and links to their source code.

A plugin has the same access as the server: the data volume, the database, the media folders and the network. Install only plugins you trust, ideally open source ones whose code you can read.

## Using plugins

1. **Plugins → Catalog** lists the plugins of the configured indexes. The default index is [`plugins/index.json`](plugins/index.json) in this repository. Other indexes can be added below the list, for example your own.
2. **Install** downloads the package and checks it against the SHA-256 in the index. **Install from a file** on the Installed tab accepts a package directly.
3. Installations, updates and removals take effect when the server starts again. Use **Restart server**. The supplied Compose files set `restart: unless-stopped`, so Docker brings the server back on its own.
4. Open the plugin, enter its settings and select the libraries it should work in.
5. In each library, the **Plugins** tab orders the enabled plugins by priority and holds their settings for that library.

## Ownership and priority

Every video belongs to exactly one plugin or API key. The owner alone changes the video; a takeover moves the whole video, with all its versions, to another owner and replaces its metadata with the new owner's result.

- A plugin takes over unlocked videos without an owner and videos of plugins below it in the library's order. Videos of plugins above it, of API keys and locked videos are left alone: the plugin's result waits under **Plugins → Suggestions**, and accepting it takes the video over.
- **Locked** videos keep manual corrections. The lock is set and removed in the file details of the console, or by an API key or plugin that states it explicitly.
- A video loses its owner when its plugin is removed or its API key is disabled. **Hand over** on the library's Plugins tab asks a plugin to take all videos without an owner; it replaces their metadata when it recognizes them and leaves the others as they are.
- **Release this version** in the file details detaches a file from its video, so the plugins match it again.

## The file name plugin

The built-in plugin `org.pacanido.filenames` (**Folder and file names**) creates a video for every file that no other plugin recognizes. It is installed with the server, always comes last in a library's order and waits until every other enabled plugin has answered for a file. Enable it on the library's Plugins tab after checking the **Preview**.

- **Templates** describe how the path below the media folder becomes fields: file name only, studio / title, folder as title, category / subcategory / title, date and title, or a custom pattern such as `{studio}/**/{date} {title}` with the placeholders `{studio}`, `{title}`, `{category}`, `{subcategory}`, `{date}`, `{tag}` and `{ignore}`. `*` stands for one folder, `**` for any number. Paths that do not fit receive at least a title from the file name.
- **Title cleanup** turns `The.Big.Trip.2019.1080p.BluRay.x264-GROUP.mkv` into "The Big Trip (2019)": dots and underscores become spaces in names without spaces, release markers are removed and a leading date becomes the recording date. **Keep the year** controls "(2019)".
- **Combine versions** makes files in one folder with the same cleaned title one video; the removed markers, such as 1080p or Extended, label the versions.
- Folder levels the template does not use are ignored or added as tags, and each media folder can use its own template.

The file name plugin writes standard fields only, so it suits every profile. It never takes over videos without an owner on its own; use **Hand over** for that.

## Profiles

A profile names the metadata standard of a library: labels, the meaning of custom fields and external IDs, and the codes of coded fields. Profiles live in the catalog under **Plugins → Profiles**: the built-in `org.pacanido.standard`, profiles that plugins bring along, and profiles the administrator uploads or downloads from a URL. Each library uses one profile, selected in its settings. It can change while no record uses custom fields, coded fields or external IDs.

A plugin bundles profiles as `profiles/*.json` in its package, each `{"id":"org.acme.profile","name":"Acme","description":"…","definition":{"labels":{},"externalIds":{},"codes":{}}}`. They are registered when the server starts, even while the plugin is disabled, and a new package version revises them. A new revision may add codes and labels but must keep the meaning of existing codes and external ID sources. The manifest field `profiles` lists the profiles the plugin writes; `["*"]` or no field means any. A plugin can be enabled only in libraries whose profile it supports.

## Matching

A plugin that matches metadata checks each new file once, after the server has analyzed and hashed it. Exact matches are imported right away; turn off **Import exact matches automatically** to confirm each one under **Plugins → Suggestions**. Probable matches always wait there. **Check unmatched files again** queues the files without a match or with an error once more, for example after changing the settings.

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

## How a match is imported

A matcher returns a sidecar document. The server turns it into one atomic import through the metadata management API, with the plugin acting as its own provider:

- **Profile.** The document is written in the library's profile. A plugin that names profiles in its manifest is enabled only where one of them is selected.
- **Versions.** Each entry in `versions` is looked up by hash, or by `fileName` and `relativeDirectory`, among the library's present files. If one of them already belongs to a video, the plugin takes that video over, as described under *Ownership and priority*, and its result replaces the video's metadata, links and uploaded images; unassigned files become versions of it, files of other videos stay where they are. If the plugin may not take it over, the result waits as a suggestion. Without `versions`, the matched file is the only version.
- **Lock.** `MatchResult.Locked` set to true or false states the lock and lets the plugin change a locked video it owns; null leaves locked videos alone.
- **Records.** People, studios and categories with the same `externalId1` are reused, as are records of the same kind with the same name. Everything else is created.
- **Images.** Preview images, portraits and sprite sheet images are downloaded or taken from the result, staged and attached in the same import. An image that cannot be loaded is left out; the metadata is imported anyway.

Validation, revisions and the synchronization journal are the same as for external providers. Clients see the import in `changes` like any other edit.

## Writing a plugin

Install the template and create a project:

```sh
dotnet new install plugins/Template
dotnet new pacanido-plugin -n Acme.Lookup --pluginId org.acme.lookup
```

The project references the [`Pacanido.Plugins.Abstractions`](src/Pacanido.Plugins.Abstractions/Plugin.cs) package with `ExcludeAssets="runtime"`, because the server provides that assembly. The package is attached to each server release; add the folder where you saved it as a NuGet source. The plugin API has its own version, `1.x`; 1.1.0 adds library settings, profiles, ownership and `MatchResult.Locked` for servers from 0.1.0-rc.12. Plugins name its major version in `pluginApi`.

```csharp
public sealed class AcmePlugin : IPlugin
{
    public void ConfigureServices(IServiceCollection services, IPluginContext context) => services.AddHttpClient();
    public void MapEndpoints(IEndpointRouteBuilder endpoints, IPluginContext context) =>
        endpoints.MapGet("/status", () => new { ok = true });   // GET /admin/plugins/org.acme.lookup/api/status
}

public sealed class AcmeMatcher(IPluginContext context, IHttpClientFactory http) : IMetadataMatcher
{
    public async Task<MatchResult?> MatchAsync(MatchRequest request, CancellationToken cancel) { /* … */ return null; }
}
```

| Interface | Purpose |
| --- | --- |
| `IPlugin` | Entry point. Exactly one public implementation per plugin. Registers services and maps administration endpoints below `/admin/plugins/{id}/api/`, which only administrators reach. |
| `IMetadataMatcher` | Called once for each analyzed file in the plugin's libraries that is unassigned, handed over to it, or belongs to a video it may take over. `MatchRequest.VideoId` names the current video, `ProfileId` the library's profile and `LibrarySettings` the plugin's settings for that library. Returns a `MatchResult` with a sidecar document, its confidence and its images, or null. |
| `IScheduledTask` | Runs repeatedly while the plugin is enabled, at least a minute apart. The console shows the last run and error. |
| `IHashAlgorithm` | Computes an additional hash once per file in the plugin's libraries. Matchers see it in `MediaFileInfo.Hashes`, and versions in a result can name it. |

Each plugin gets its own service container with `IPluginContext`, logging and `IHttpClientFactory`. Without own registrations for an interface, all public implementations in the plugin assembly are used. `IPluginContext` provides the settings, the settings for each library (`GetLibrarySettings`), a data directory in the data volume, the server log, the enabled libraries, a database connection and `ProviderApi`, an `HttpClient` for the metadata management API with the plugin's own provider key. Change shared metadata through matcher results or `ProviderApi`, so that validation and synchronization stay consistent. Keep plugin tables prefixed with `plugin_`.

A plugin runs in its own assembly load context, so it can bring dependencies in other versions than the server's. The plugin API, .NET and ASP.NET are shared with the server. Build for `net10.0` without a runtime identifier, so the same package runs on x86-64 and ARM64.

### plugin.json

```json
{
  "id": "org.acme.lookup",
  "name": "Acme lookup",
  "version": "1.0.0",
  "pluginApi": 1,
  "minServerVersion": "0.1.0-rc.10",
  "assembly": "Acme.Lookup.dll",
  "description": "Looks up files at Acme.",
  "author": "Acme",
  "sourceUrl": "https://github.com/acme/pacanido-lookup",
  "profiles": ["*"],
  "settings": [
    { "key": "endpoint", "label": "Service URL", "type": "url", "required": true },
    { "key": "apiKey", "label": "API key", "type": "secret" },
    { "key": "limit", "label": "Requests per minute", "type": "number", "default": 30 }
  ],
  "librarySettings": [
    { "key": "region", "label": "Region", "type": "choice", "options": ["eu", "us"], "default": "eu" }
  ]
}
```

Setting types are `text`, `secret`, `url`, `number`, `boolean` and `choice` with `options`. Secrets are never sent back to the console. `settings` apply to the whole server; `librarySettings` are entered on each library's Plugins tab and reach the matcher as `MatchRequest.LibrarySettings`. Both fields and `profiles` are additions to plugin API 1, so existing plugins keep working.

### Packaging and testing

`sh scripts/package-plugin.sh path/to/project OUTPUT` publishes the project and writes `ID-VERSION.zip` with `plugin.json` at its root, without the plugin API assembly. It prints the file name and SHA-256. For development, point the server at a build directory: `PACANIDO_PLUGIN_PATHS=/path/to/bin/Debug/net10.0`, several separated like `PATH`.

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
    { "version": "1.0.0", "pluginApi": 1, "minServerVersion": "0.1.0-rc.10",
      "url": "https://github.com/acme/pacanido-lookup/releases/download/v1.0.0/org.acme.lookup-1.0.0.zip", "sha256": "…" }
  ]
}
```

The catalog offers the newest version whose `pluginApi` and `minServerVersion` fit the server. Entries need public source code. pacanido does not host plugin packages.
