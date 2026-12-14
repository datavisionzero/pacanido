# pacanido product vision

pacanido is a free, open-source video server that people can host at home with Docker. It gives multiple users and applications a shared source of truth for the metadata in their video libraries. Plex and Jellyfin are inspirations. With pacanido, the emphasis is on open interfaces and on giving applications room to describe collections that do not fit a movie or TV show catalog.

The name **pacanido** (pronounced “Pa-ka-ni-do”) combines the South American *paca* with *nido*, the Spanish word for “nest.” The friendly sound and the image of a nest reflect the idea of keeping a video collection at home.

## The server and its clients

External applications use two APIs that share the same library metadata model.

| API | Authentication | Purpose |
| --- | --- | --- |
| Metadata management | Named API keys | Inspect catalog records, media file information, and hashes in the libraries granted to the key. Keys with write access can manage shared metadata, upload artwork, and associate files with videos. pacanido validates submissions against the library's profile. |
| Media access and user feedback | User login | Browse authorized libraries, retrieve artwork, and play a selected file version. Clients can manage personal video playlists, watched status, and playback history, and record favorites, likes, dislikes, and star ratings for videos and people. |

An API key identifies the external application making a request. The library's profile, which the administrator selects, identifies the metadata standard that all submissions follow. Playback clients authenticate as a user, and pacanido derives ownership of personal feedback from that login.

### Metadata sources

An administrator adds an external metadata source by entering its base URL, an API key if required, and the libraries that may use it. pacanido discovers the service's protocol version, authentication, supported profiles and capabilities. The built-in client works without installing software or restarting the server. Two connections to the same service have separate identities, credentials, priorities, suggestions, error counts and synchronization positions.

The [open metadata source protocol](contracts/metadata-source-v1.md) is the preferred integration for external catalogs. Services can implement it in any language. The protocol defines how to request data. The library profile defines what that data means. The contract, examples and compatibility tests should be usable independently of the server. [ROADMAP.md](ROADMAP.md) tracks which capabilities are available.

Each library can choose how it uses a source.

- **Remote matching.** Send supported file hashes individually or in batches. The administrator can review matches before import. File contents, names and directory paths stay local.
- **Local hash index.** Compare hashes on the server and request only the video ID of an unambiguous match. The service learns which record was requested.
- **Offline copy.** Match and import from a complete video catalog with optional cached artwork. Updates are manual. Neither matching nor import contacts the service.
- **Reference only.** Keep a source available in the editor with automatic matching turned off.
- **Catalog and editor.** Select which people, studios, categories, genres, tags, video sources, videos, versions, hashes and images to synchronize. Search the local catalog or query a service directly, even for an unrecognized file. A catalog video needs no file version or hash: it can be found and used by hand, and starts matching files once the service adds a version under the same ID. A service can specialize in a single collection such as people.

A synchronized catalog lives separately from library records. Administrators control the collections, update schedules and optional artwork for each source and library. A completed copy remains searchable offline while an update is in progress. Only complete updates become visible. Choosing a person in the editor creates or reuses a library record and links it to the video. Keep the source identity and stable external record ID so subsequent updates can be reviewed and namesakes remain distinct. Incremental synchronization must preserve manual corrections and existing links when a source changes or disappears.

Plugins remain available for local files, additional hash algorithms, scheduled work, administration endpoints and integrations with proprietary services. The built-in folder and file name plugin provides the last fallback. Administrators can install trusted .NET packages from the [plugin catalog](PLUGINS.md). A separate adapter service can also translate a proprietary API into the open protocol.

The existing metadata management API lets applications call pacanido with a named key and explicit library grants. For the source protocol, pacanido calls the external service with credentials issued by that service. All imports follow the same validation, revision, ownership and synchronization rules. A provider is a configured metadata source or an application with a pacanido API key.

### Playback

The MVP supports **Direct Play** for home streaming on a fast local network. After checking library access, pacanido serves the original video file over HTTP(S). Clients can use HTTP byte-range requests to seek within the file. The client player decodes the selected media tracks, so playback depends on its support for the file's container and codecs. Server-side transcoding is a lower priority.

### Choosing a file version

Continue watching opens the selected MediaFile at its saved position for the user. If that version is unavailable, the client offers the other available versions. Each alternative resumes from its own saved position or starts at the beginning.

For ordinary playback, the client starts a single available, playable version directly. When multiple versions are available, the client initially offers a choice using the version label, duration, resolution, and available languages. It remembers an explicit selection per user, video, and device and lets the user choose another version. Resume positions for each MediaFile follow the user across devices.

If the client cannot play the selected version, it explains the reason when known and offers available alternatives. The API supplies per-file availability and technical track data for this choice.

### Playback authorization

Video listings expose the number of versions currently available for Direct Play on the server. Clients can filter for videos with at least one such version and check codec support locally. If playback cannot start, the media API returns a machine-readable reason such as a missing file, an unreachable folder, or pending analysis. The client can offer available alternatives. Absolute server paths and internal diagnostic details are reserved for administration.

To start playback, the signed-in app requests a specific MediaFile. After checking library access and file availability, pacanido returns a playback session ID for progress reports and a time-limited URL for the player. Starting a session does not count as a play. The client must report more than ten seconds of actual playback.

The URL grants read access to that file version and supports repeated byte-range requests for seeking and resuming. Each external subtitle URL is likewise limited to its selected track. The player can use these URLs without receiving the user's password or the app's long-lived session credential.

If a URL expires during a pause, the authorized app can renew access and resume at the same position. Signing out the device or revoking library access causes the next file request to be denied, even if the URL has time remaining.

## Libraries and metadata

An administrator creates a library with a server-wide unique display name and at least one media folder. Its stable `libraryId` preserves client references, playlists, grants, and file associations across renames. Discovery starts immediately, with technical analysis and default OSHash processing in the background. The administrator selects the library's profile when creating it. Metadata sources and API keys can be enabled for the library at any time.

New libraries are initially visible only in the administration app. The administrator grants access explicitly to users and providers for each library, even when libraries share a media folder.

A Library can draw videos from several folders. Each Library is a self-contained metadata collection. Videos in the same Library can share people, studios, tags, and categories. All associations stay within that Library.

| Class | Purpose |
| --- | --- |
| Profile | Identifies the library's metadata standard and describes its field labels, identifier meanings, and code mappings for playback clients. |
| Video | A single catalog entry. In the MVP, one Video can have multiple playable file versions with shared descriptive metadata. |
| Person | A person whose credits can span several videos in the library. |
| Credit | A person's participation in a video in a specific role. The initial roles are Actor and Director. A person can hold both roles on the same video. |
| Studio | A production organization clients can use to group videos. |
| Source | A reusable origin for videos in a library, such as YouTube. |
| Genre | A genre used to classify videos within a library, such as documentary. |
| Tag | A label clients can use to group videos across categories. |
| Category | A classification with two available levels, a main category and a subcategory. |
| MediaFile | A discovered video file. Once a provider associates it with a Video, clients can select it as a file version for Direct Play. |
| FileHash | A hash computed for a particular MediaFile using one of the library's selected algorithms. |
| PreviewImage | A still image for a Video. A Video can have several preview images. |
| SpriteSheet | A grid of thumbnails for a particular MediaFile, with a mapping from playback times to tiles so clients can preview a position while seeking. |

The API uses stable field names and credit roles across libraries. For example, the profile for a library named “Urlaubsfilme” can label the people credited as `Actor` on a Video as “Teilnehmer”. A playback client can use that heading when listing those people and still query the credits by the standard `Actor` role.

Each Video, Person, and Studio record has five custom string fields of up to 255 characters each and five custom boolean fields. Person has fifteen custom integer fields. Video and Studio each have five custom integer fields.

### Library profile

A profile describes a metadata standard: the display label of each field, relationship, and credit role, the meaning of custom fields and external ID slots, and the numeric codes of coded fields. For example, a profile can label `Person.orientationId` as “Department” and define code `2` as “Production”. Each library uses exactly one profile. The administrator selects it when creating the library; the standard profile is preselected.

The server keeps a catalog of profiles from three sources:

| Source | How a profile arrives |
| --- | --- |
| Built-in | Shipped with pacanido. The standard profile `org.pacanido.standard` labels the standard fields and defines no custom fields or codes. |
| Plugin | A plugin package can contain profiles. Installing or updating the plugin registers them or their new revisions. |
| Administrator | The administrator uploads a profile file in the administration app or enters an HTTP or HTTPS URL from which the server downloads it. For a profile loaded from a URL, the administrator can check the URL for a newer revision. |

A profile file contains the permanent profile ID, a display name, an optional description, and the definition with labels, external ID sources, and code tables. The publisher chooses the ID, such as `org.example.archive`, so a standard keeps the same ID on every server and in portable JSON. Profiles are managed in the administration app only; the metadata management API reads them but cannot register or change them.

Submissions do not name the profile. pacanido validates every write against the library's profile, for example that a coded field uses an active code. A metadata source declares the profiles it supports, or that it writes only standard fields and suits any profile. The administration app offers a source for a library only when it supports the library's profile.

The administrator can change a library's profile as long as no record in the library uses a custom field, a coded field, or an external ID, because only these values depend on the profile's meanings. Titles, descriptions, dates, studios, tags, and the other standard fields keep their meaning under every profile, so a library filled only by the file name plugin remains free to change. When a change is blocked, the app reports how many records are affected.

Through the media access API, a signed-in client can retrieve the assigned profile ID and its machine-readable definitions for any library the user can read. This gives playback clients the labels and value mappings they need to display that library's metadata.

Clients display the profile label when supplied and fall back to the English default label for a standard field. A client may omit undocumented custom fields from its default view.

### Profile revisions

Each profile has a revision that increases whenever its definition changes. A revision can change display labels, add previously unused codes, and deprecate codes. Deprecated codes remain resolvable for existing records. Assigning a new meaning to an existing code or changing the source system of an external ID slot requires a new profile ID, and pacanido rejects such a revision.

Only the source that registered a profile can revise it: a plugin through its updates, the administrator through a new upload or a refreshed URL. An upload that uses the ID of a built-in or plugin profile is rejected. Removing a plugin keeps its profiles and their library assignments.

Each library using the profile reports its new revision through its change cursor. Clients can refresh cached labels and mappings without reloading the catalog.

### Video ownership

A video has at most one owner. This can be a metadata source or an application with an API key. pacanido records this owner with the video and returns it in both APIs. Only the owner writes the video's shared metadata, credits, associations, and preview images. Providers do not combine their fields on one video. People, studios, tags, and other shared records have no owner; any provider with write access to the library can edit them.

Each library lists its enabled sources in an order of priority that the administrator sets. The built-in file name fallback always comes last. An API connection starts with manual review enabled. Probable matches always require confirmation. When automatic import is enabled for exact matches, the following ownership rules apply.

| The file … | Outcome |
| --- | --- |
| belongs to no video | The source creates a video and becomes its owner. |
| belongs to a video of a source with lower priority | The source takes over the video. |
| belongs to a video of a source with the same or higher priority, of an API key, or to a locked video | The result waits as a suggestion. When the administrator applies it, the source takes over the video. |

Sources therefore check unassigned files and the files of videos owned by sources with lower priority, once per file. When an administrator adds a lookup source to a library that the file name fallback has already filled, the lookup source takes over every video it recognizes. The others keep their basic entries.

A takeover replaces the video's shared metadata with the new owner's document. Fields it leaves out are cleared. Its source, studios, genres, tags, categories, credits, and preview images replace the previous ones. The video keeps its ID, all its file versions, the images generated by the server, and all personal data: ratings, favorites, viewing history, resume positions, and playlist entries. Records created by the previous owner stay in the library and can be deleted once unreferenced. The new owner takes the video with all its versions. A version that belongs to another title can be released and is then matched again as an unassigned file.

An owner can rewrite its videos at any time, for example during a scheduled refresh or after a file was renamed. An application with an API key writes only to videos it owns and to unassigned files. It takes over a video of another owner only when its request explicitly sets `takeover`.

When the owning source is removed or the API key is revoked, its videos keep their metadata and have no owner. Any source except the file name fallback can take them over. The administrator can hand individual videos, or all videos without an owner in a library, to a source of the library, including the file name fallback. The source takes over a video with its next result for one of the video's files. If it finds nothing, the video stays as it is and the app reports this.

### Locked videos

A lock protects manual corrections. The administrator can lock a video in the administration app. A provider can lock a video it writes by sending `locked: true`, for example an application for manual editing.

A locked video is never taken over automatically, and no provider can change it implicitly. A write to a locked video is rejected unless the request states the lock explicitly. With `locked: false`, the write removes the lock and applies the change. With `locked: true`, it applies the change and keeps the lock. Plugins state the lock in their results the same way. An explicit takeover of a locked video requires the same statement. The administrator can remove a lock in the administration app at any time.

### Editing in the administration app

The administration app has a Catalog page with a list for each kind of entry in a library: videos, files without a video, all files, people, studios, categories, genres, tags and sources. Files no source recognized are listed on their own, so they are not hidden. The video list can be searched and filtered by folder, owner, lock, availability and missing metadata such as a studio or tags. The administrator can select several videos and add, replace or remove their links, set their source, and lock or unlock them at once; like every administrator edit, such a change keeps the owners and locks the videos unless the administrator chooses otherwise. Selected records can be deleted together or merged into one of them, which takes over their videos, credits, studio owners and subcategories. Videos, files, people, studios, categories, genres, tags, and sources each have a read-only page. Editing is a separate page that the administrator opens deliberately.

The editor covers every field of a video, its links and credits, the cover among its existing preview images, and the version labels. Shared records are edited on their own pages, and a change applies to every video that uses them. Each save replaces the whole video or record and checks its revision. When someone else saved in the meantime, the app reports the conflict instead of overwriting it. An administrator's edit keeps the video's owner and locks the video unless the administrator clears the lock, so the owner does not overwrite the correction with its next result. The administrator can also create a video for a file without a video. Such a video has no owner. Uploading images is not part of the editor; duplicate records are merged from their list.

### Built-in file name plugin

pacanido ships the plugin `org.pacanido.filenames`. It works like an installed plugin but cannot be removed, only disabled for a library. It creates a video for each file from its folder and file names, so that files no other source recognizes still appear in the catalog. It writes only standard fields and suits every profile.

The administrator configures it for each library, with optional settings for individual media folders:

| Setting | Meaning |
| --- | --- |
| Template | How the path relative to the media folder maps to fields: file name only, studio and title, folder as title, category and subcategory, date and title, or a custom pattern with placeholders such as `{studio}/**/{title}`. Paths that do not fit receive at least a title. |
| Title cleanup | Removes the extension, replaces dots and underscores with spaces in names without spaces, removes release markers such as resolution, source, codec, and release group, and keeps or removes a year. A leading full date becomes `recordedOn`. |
| Further folders | Ignores folder levels that the template does not use, or adds them as tags. |
| Versions | Combines files in one folder with the same cleaned title into one video. The removed markers, such as `1080p` or `Extended`, become the version labels. |

Before it is enabled, the app previews the result for sample files of the library. For each file, the plugin waits until the library's other sources have answered, so that recognized videos do not first appear under their file names.

### Retrying metadata creation

A provider may send an `Idempotency-Key` when creating a metadata record. The key identifies one intended creation within the scope of the provider, library, and operation. For 24 hours after successful creation, an identical retry returns the original record ID. Concurrent identical requests with the same key create a single record. Reusing the key with different content during this period produces a conflict.

After the retention period, the provider can check the library before retrying. Providers remain responsible for identifying duplicates submitted as independent operations.

### Partial metadata updates

When a profile defines a value table for a field, new assignments must use an active code from that table. Providers can add a code before using it. Existing deprecated codes remain readable and do not prevent edits to unrelated fields. Free numeric fields such as a year need no value table.

Before writing, providers can submit a record to the management API for validation without storing it. Validation applies the same rules as a write, including profile compatibility, required fields, length limits, and library-scoped references. Each error identifies the affected field and the reason. A subsequent write validates again against current state.

Providers address an existing record by its pacanido ID. Only the owner of a video can update it, as described under video ownership. Omitted fields keep their stored values. A supplied value replaces the stored value, including explicit `false` and `0`. An explicit `null` clears an optional field. If any required field is explicitly set to `null`, the server rejects the entire update before applying any changes.

Providers add and remove individual associations. Adding a tag to a video preserves all its other tags. Repeating the same addition leaves a single association.

Reading a shared metadata record returns its current revision as an ETag. Providers must send that ETag in `If-Match` when updating or deleting the record. The server rejects the entire operation if the expected revision is missing or stale. The provider can then read the current record and decide whether to reapply the change. Personal feedback and playback activity leave shared metadata revisions unchanged.

### Deleting shared metadata

Reusable metadata records survive removal of their last association. Providers can query unreferenced records and explicitly delete them. All associations count, including studio ownership when checking whether a Person is in use.

Permanently deleting a Video removes its playlist entries, ratings, viewing history, and other personal feedback. The playlists and their other entries survive. A temporarily missing file preserves this data. Providers can use the merge operation to retain personal references when resolving duplicates.

Deleting a genre, tag, or studio removes its associations and preserves the videos. Deleting a person removes their credits and clears studio owner references. A provider must move or explicitly delete all subcategories before deleting their parent category.

### Merging duplicate videos

An authorized provider can explicitly merge a source Video into a target Video in the same library. The provider decides which records are duplicates and can prepare the target's shared metadata through the regular metadata API before merging. The merge requires the expected revisions of both records and proceeds only if both still match. The target retains its ID.

The merge reassigns the source's file versions, playback sessions, and playlist entries to the target. Resume positions remain attached to their file versions, and playlist entries keep their positions. The server reconciles feedback separately for each user. A favorite on either record is preserved. For conflicting star ratings, reactions, or manually set watched status, the user's most recent explicit choice wins. The provider receives no personal feedback values.

The merge is atomic: the source is removed only once all transfers succeed. The library change cursor reports the updated target and the deleted source ID.

### External reference IDs

Video, Person, Studio, and Category each have two optional text fields, `externalId1` and `externalId2`, in addition to their pacanido ID and any custom fields. Metadata providers can supply their own identifiers through the API. Each field accepts up to 36 characters, the length of a standard hyphenated GUID. Values are opaque strings, so identifiers such as `00042` and `creator-7` retain their original spelling.

### Video fields

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | Yes | Stable UUID assigned by pacanido. |
| `libraryId` | Yes | The owning library, fixed at creation. |
| `title` | Yes | Display title, 1 to 255 characters after trimming leading and trailing whitespace. Videos in the same library may share a title. |
| `createdAt` | Yes | Server-assigned time when the catalog record was created. Later metadata edits preserve this timestamp. |
| `description` | No | Free text describing the content. |
| `recordedOn` | No | Calendar date when the video was recorded. |
| `publishedOn` | No | Calendar date when the video was published. |
| `sourceId` | No | Reference to the video's primary Source in the same library, shared by all file versions. |
| `primaryPreviewImageId` | No | Provider-selected cover image shared by all users. It can reference any uploaded or generated preview image belonging to this Video. |
| `sourceUrl` | No | HTTP or HTTPS URL of the original video page. |
| `externalId1`, `externalId2` | No | Two provider reference strings of up to 36 characters each. |

These fields and the fifteen custom fields are shared across file versions. Each MediaFile has its own duration, resolution, codecs, and hashes. Source and Genre records belong to the same library as the videos that reference them. For a YouTube video, the Source can identify YouTube, the Studio can identify the channel, and `sourceUrl` can link to the individual upload.

### Source fields

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | Yes | Stable UUID assigned by pacanido. |
| `libraryId` | Yes | The owning library, fixed at creation. |
| `name` | Yes | Display name, 1 to 255 characters after trimming leading and trailing whitespace. Source names are unique within each library under case-insensitive comparison. |
| `description` | No | Free text explaining the origin or which videos the library associates with it. |
| `websiteUrl` | No | HTTP or HTTPS address of the source itself, such as the website of a video platform. |

A Video can reference at most one Source. Its `sourceId` and `sourceUrl` can be supplied independently. For example, a home recording can have a known source without a public video page.

### Genre fields

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | Yes | Stable UUID assigned by pacanido. Renaming a genre preserves its video associations. |
| `libraryId` | Yes | The owning library, fixed at creation. |
| `name` | Yes | Display name, 1 to 255 characters after trimming leading and trailing whitespace. Genre names are unique within each library under case-insensitive comparison. |
| `description` | No | Free text explaining when this genre applies. |

Each library defines its own flat list of genres. A Video can have zero or more genres. JSON imports resolve genres by name in the destination library using the same comparison and reuse matching genres.

### Tag fields

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | Yes | Stable UUID assigned by pacanido. Renaming a tag preserves its identity and video associations. |
| `libraryId` | Yes | The owning library, fixed at creation. |
| `name` | Yes | Display name, 1 to 255 characters after trimming leading and trailing whitespace. Names are unique within each library under case-insensitive comparison. Display preserves the supplied letter case. |
| `description` | No | Free text explaining when the tag applies. |

Videos and tags have a many-to-many relationship within a library. Clients can query the relationship in either direction. Any video count is derived from these associations.

API clients reference tags by ID. The JSON metadata format also supports importing a tag by name. Imports apply the same name comparison in the destination library and reuse a matching tag.

### Studio fields

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | Yes | Stable UUID assigned by pacanido. Renaming a studio preserves its video associations. |
| `libraryId` | Yes | The owning library, fixed at creation. |
| `name` | Yes | Display name, 1 to 255 characters after trimming leading and trailing whitespace. Studio names are unique within each library under case-insensitive comparison. Display preserves the supplied letter case. |
| `handle` | No | A short identifier for the studio, such as a channel handle. |
| `description` | No | Free text describing the studio. |
| `websiteUrl` | No | The studio's official website, as an HTTP or HTTPS URL. |
| `customSocialUrl1` | No | An HTTP or HTTPS link to a social profile or channel on any platform. |
| `customSocialUrl2` | No | A second social profile or channel URL under the same rules. |
| `customSocialUrl3` | No | A third social profile or channel URL under the same rules. |
| `ownerPersonId` | No | Reference to the Person who owns the studio, within the same library. |

A studio can have one recorded owner. A person can own several studios. For example, a library can represent a creator's YouTube channel as a Studio and link it to the creator's Person record. Credits describe that person's participation in individual videos independently of channel ownership.

A video can belong to zero, one, or several studios, so a co-production appears under each participating studio. JSON imports can resolve a studio by name in the destination library using the same name comparison as the API.

The three social links are additional to the five custom string, five custom boolean, and five custom integer fields. All are optional. An unset boolean or integer remains distinguishable from an explicit `false` or `0`.

### Person fields

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | Yes | Stable UUID assigned by pacanido. Credits and studio ownership refer to this ID. |
| `libraryId` | Yes | The owning library, fixed at creation. |
| `name` | Yes | Display name, stage name, or pseudonym, 1 to 255 characters after trimming leading and trailing whitespace. |
| `handle` | No | A short identifier used by the person. A channel represented by a Studio can have its own handle. |
| `description` | No | A short biography or description of the person in this library. |
| `genderId` | No | Integer code for gender. |
| `birthDate` | No | Date of birth as a calendar date. |
| `countryId` | No | Integer code for country. |
| `orientationId` | No | Integer code for a classification defined in the provider profile, such as department, religion, or worldview. |
| `websiteUrl` | No | A personal or official website, as an HTTP or HTTPS URL. |
| `customSocialUrl1`, `customSocialUrl2`, `customSocialUrl3` | No | Three independently optional HTTP or HTTPS links to social profiles on any platform. |

pacanido stores and returns the integer values in `genderId`, `countryId`, and `orientationId`. Playback clients can resolve their meanings and display labels through the library's provider profile.

Clients can supply one optional profile image per person. Each Person also supports the two external reference IDs and the twenty-five custom fields described above. All are optional.

People in the same library may share a display name. JSON imports can use a name to find candidates, but must never merge people based on the name alone. Each Credit records the person's role in a specific video.

### Category fields

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | Yes | Stable UUID assigned by pacanido. Renaming a category preserves its video associations. |
| `libraryId` | Yes | The owning library, fixed at creation. |
| `name` | Yes | Display name, 1 to 255 characters after trimming leading and trailing whitespace. |
| `parentId` | No | Empty for a main category. A subcategory references a main category in the same library. |
| `description` | No | Free text describing which videos belong in the category. |
| `externalId1`, `externalId2` | No | Two provider reference strings of up to 36 characters each. |

Main category names are unique within their library. Subcategory names are unique within their parent. Both rules use case-insensitive comparison and preserve the display spelling.

A video can belong to any number of categories at either level. When querying a main category, clients can choose to include videos assigned to its subcategories without storing a second assignment to the main category.

JSON imports resolve a category within the destination library by an ordered list of names, such as `["Sports"]` or `["Sports", "Training"]`. A name such as `"Film/TV"` is a single path element.

### Credit fields

| Field | Required | Meaning |
| --- | --- | --- |
| `videoId` | Yes | The Video to which the credit applies, across all its file versions. |
| `personId` | Yes | A Person in the same library as the video. |
| `role` | Yes | The person's role in this video. The MVP supports `Actor` and `Director`. |
| `sortOrder` | No | A nonnegative integer that orders credits within the same video and role. Lower values appear first, followed by credits without a value. |

The combination of `videoId`, `personId`, and `role` identifies a Credit. Submitting that combination again updates the existing credit. A person who appears in a video and directs it has one credit for each role.

## Media analysis, preview images, and hashes

When the scanner discovers a video file, it creates only a MediaFile. Metadata providers can list unassigned files through the API and associate each file with a new or existing Video. Providers usually match on the file's available hashes. The API also exposes the library folder ID, the directory path relative to that folder, and the filename.

Metadata providers are responsible for identifying and resolving duplicate catalog records. Within an authorized library, a provider with write access can read, create, update, and delete library metadata and manage file-to-video associations, within the limits of video ownership.

Playback clients see files only after assignment to a Video. A cataloged video stays visible as unavailable if all its versions are missing. Its favorites, ratings, and playlist entries are preserved.

### Library scans

The pilot scanner recognizes .mp4, .m4v, .mkv, .mov, .webm, .avi, .mpg, .mpeg, .ts, and .m2ts extensions case-insensitively. The extension triggers inspection. `ffprobe` identifies the container and tracks. If the file contains only audio, processing reports a missing video track.

The scanner walks each root recursively. Roots within a library must be distinct and cannot overlap. Separate libraries may deliberately use the same folder and maintain independent catalog records, metadata, and access grants.

Administrators select library roots using a folder browser limited to the media directories mounted in the container. The browser shows directory names and whether they are readable. Each root can exclude specific subdirectories by relative path, including their descendants. Files already indexed under a newly excluded path follow the same availability and retention rules as files in a removed library folder. The scanner skips symbolic links by default. Administrators can mount additional directories and select them as explicit roots.

Adding or moving a root or changing its exclusions triggers a scan of the affected root. If a library scan is already running, pacanido queues a single follow-up pass covering all affected roots with the latest configuration. Further configuration changes update that pending pass.

Creating a library starts its first scan automatically. Administrators can select **Scan now** in the web app or set a recurring interval for each library. The default interval is one hour. The pilot uses manual and scheduled scans for ongoing discovery. Continuous filesystem monitoring is deferred.

Only one scan runs per library at a time. Selecting **Scan now** during a scan displays its progress. The web app reports file discovery separately from queued analysis, hashing, and preview generation, so administrators can see when newly discovered files are available to providers.

If a folder is unreachable, the scanner continues with the remaining folders and preserves the unavailable folder's inventory. The web app identifies the affected folder and shows when it was last scanned successfully, if a scan has succeeded before.

### Background job recovery

By default, one CPU- or I/O-intensive background job runs at a time across the server, including full-file hashing and sprite sheet generation. Administrators can adjust concurrency or pause intensive work. Lightweight discovery, API access, and Direct Play remain available.

When a library folder is unreachable, its jobs wait until a scan confirms access again. Processing continues for reachable folders. For a file-specific failure, the administration app shows the file, processing step, and reason. An administrator can retry that step individually. A corrected file is processed again after its stability check. A preview failure leaves independent hashing jobs and playback of a successfully analyzed file available.

After a container restart, pacanido retries interrupted steps. It publishes only complete results, including all images and the corresponding time map for a sprite sheet together.

### MediaFile fields

The scanner registers a newly discovered file immediately. Providers can read its folder and filename while stability is pending and can filter for files ready for processing. Before starting analysis or hashing, a background worker checks that file size and modification time match across two observations 60 seconds apart in the pilot. The worker schedules this check independently of the library scan interval.

After computing a result, the worker checks the file again before publishing it. If size or modification time has changed, it discards the result and retries after a fresh stability check. A new version becomes eligible for Direct Play once the file is stable and technical analysis succeeds. Optional full-file hashes and sprite sheets can finish later. Automated importers can copy a file under a temporary name with an unrecognized extension and rename it to its final video filename when the copy completes.

| Field | Meaning |
| --- | --- |
| `id` | Stable UUID assigned at discovery. |
| `libraryId`, `folderId` | The library and configured root folder containing the file. |
| `relativeDirectory`, `fileName` | Directory relative to the root (empty at the root) and filename including its extension. |
| `videoId`, `versionLabel` | Optional provider-managed video association and display name for this version. |
| `sizeBytes`, `fileModifiedAt` | Observed file size in bytes and filesystem modification time. |
| `availability` | API status: `available`, `missing`, or `folderUnavailable`. |
| `analysisStatus` | Technical analysis status: `pending`, `ready`, or `failed`. Providers can discover files in all three states. |
| `durationMs`, `container`, `streams` | Duration in milliseconds, container format, and detected tracks. The scanner maintains these technical properties as information becomes available. |

Each embedded audio and subtitle track has its own entry in `streams`, including tracks whose language is unknown. Each entry identifies the stream index, type, and codec, and exposes the language and track title when present. The API preserves distinctions between tracks in the same language, including default and forced flags when reported. Video tracks include their resolution when available. Clients can use this inventory to offer compatible tracks for the selected file version during Direct Play.

### Track selection

Users can save optional preferred audio and subtitle languages through the user API for use across devices. Subtitle modes are off, forced only, and preferred language. Off disables forced subtitles as well. Forced only selects a supported forced track in the desired subtitle language when available.

On first playback, the client selects a playable audio track in the preferred language, favoring the default track among matches. Otherwise it selects a playable default track, then the first playable track. Tracks with unknown languages remain available for manual selection.

An explicit track choice, including turning subtitles off, is saved per user and MediaFile. When playback resumes on another device, the client restores that choice if supported and otherwise applies automatic selection.

### External subtitles

The pilot accepts external SRT and WebVTT in UTF-8 with or without a byte order mark. If decoding fails, the affected track is marked invalid. Playback of the video and other valid tracks remains available.

The scanner discovers SRT and WebVTT files alongside each MediaFile. For example, `Interview.srt`, `Interview.de.srt`, and `Interview.en.forced.vtt` can accompany `Interview.mkv`. If both `Interview.mkv` and `Interview.mp4` exist, the shared stem is ambiguous. Including the full video filename, as in `Interview.mkv.de.srt`, identifies the intended version. The scanner attaches a subtitle file only when the match is unambiguous.

The media access API lists embedded and external subtitle tracks together. It exposes each track's origin (`embedded` or `external`), format, and any known language and forced flag. Tracks with unknown language remain selectable. For an external track, the signed-in player retrieves the subtitle file through a separate URL subject to the video's library access rules.

Library scans detect added, changed, and removed subtitle files independently of metadata providers. Replacing a subtitle file preserves the video's MediaFile ID and file hashes.

### File identity and availability

Providers can query confirmed missing files by the time their current absence was first confirmed and query files in unreachable folders separately. A provider with write access can explicitly remove a confirmed missing MediaFile from the catalog. Before removal, the API indicates whether version-specific playback data exists and keeps individual users and positions private. Removal preserves the Video, its other file versions, and personal video ratings. The pilot retains missing records until explicitly removed.

Each MediaFile has a stable ID. When a file moves or is renamed within its library, the scanner updates its path and preserves its video association, technical metadata, and sprite sheets if it can establish identity unambiguously. One sufficient match is a previously recorded cryptographic hash of the entire file matching exactly one missing path and one new path in the library. Full-file hashing is optional per library. A filename, OSHash, or perceptual hash alone is insufficient for automatic reassociation. An uncertain match leaves the old record missing and the new file unassigned for provider review.

| Scan result | Catalog behavior |
| --- | --- |
| Copy at a second path | Keep a separate MediaFile for each existing path, even when their contents match. A provider can associate both with one Video. |
| Timestamp change at the same path | Recheck the file. If identity is confirmed, retain the MediaFile and its playback history. If the contents have changed or identity remains uncertain, mark the old record missing, preserve its association and history, and register the current file as a new, unassigned MediaFile for provider review. |
| File absent after a successful directory scan | Mark the MediaFile missing, retain its video association, and disable Direct Play for that version. Restore availability if the file returns and its identity is confirmed. |
| Library folder unreachable | Report the folder as unavailable and preserve its last known inventory. |

MVP metadata API deletions affect the catalog only. Deleting a Video releases its MediaFile associations. The files remain on disk and their records become available for a provider to assign again.

### Media analysis tools

The MVP Docker image includes the FFmpeg command-line tools `ffprobe` and `ffmpeg`. When a library scan finds a new or changed media file, the .NET backend runs `ffprobe` as a separate process and reads its JSON output. Clients can query the technical metadata for each file version through the API, including the container, duration, resolution, codecs, and available video, audio, and subtitle tracks.

### File hashes

OSHash (`oshash`), the OpenSubtitles hash, is enabled by default. The scanner makes discovered files available to providers immediately. A background worker progressively computes OSHash for every available MediaFile in each enabled library, including previously scanned files without a result and files awaiting assignment to a Video. It saves each result, resumes outstanding work after a restart, and recomputes stale results when a file changes. An unchanged file with a current result needs no further hashing.

The backend computes OSHash in .NET from the file size and the first and last 64 KiB. Full-file SHA-256 (`sha256`) is disabled by default and can be enabled per library for exact content matching. A FileHash records the `mediaFileId`, algorithm identifier, and hash value as text. The API exposes a separate `pending`, `ready`, or `failed` status for each enabled algorithm on each file. A lookup by algorithm and value returns all matching files in the authorized library.

The pilot ships OSHash and optional SHA-256. Perceptual video hashing is deferred until an integration partner supplies compatibility requirements and sample files. Support for a future fingerprint algorithm requires a versioned sampling and processing definition and verification against the partner's samples. Providers perform similarity matching against their own catalogs.

### Image storage and delivery

For covers, portraits, and sprite sheets, the pilot accepts JPEG, PNG, and static WebP. The API publishes its accepted formats and returns a specific error for an unsupported upload format.

pacanido stores uploaded and generated image files in an asset directory on a persistent Docker volume. Video folders can be mounted read-only. SQLite stores an ImageAsset record for each image file with its stable ID, server-assigned storage path, image format, pixel dimensions, byte size, and origin (`uploaded` or `generated`). The original upload filename is optional metadata. A consistent backup includes the SQLite database and asset directory together.

Preview images belong to a Video and are available across its file versions. A profile image belongs to a Person. A SpriteSheet belongs to a specific MediaFile. For generated images, pacanido also records the source MediaFile so a change to that version can trigger targeted regeneration.

Video listings include the effective cover image reference and its pixel dimensions. An explicit selection takes precedence. If none is set or the selected image is deleted, pacanido uses the oldest remaining uploaded preview, then the oldest generated preview. With no available preview, the client can display a placeholder. The video detail API exposes all preview images. Sprite sheets are reserved for seeking.

An upload identifies the target object and requires library write access. An image of a video also requires ownership of the video. Before accepting the file, pacanido checks its actual image format, byte size, and pixel dimensions. Clients retrieve images through API URLs independent of the storage path. The API checks library read access and supplies an `ETag` for conditional requests.

For video previews and person portraits, clients can request the original or a rendition bounded to 320 or 1280 pixels on its longest edge. pacanido preserves the aspect ratio and only scales down. Clients choose any crop for their layout. The server generates each rendition on first request, caches it, and refreshes it when the source image is replaced. All sizes require the same library access. Sprite sheets retain their original pixel dimensions so their tile coordinates remain valid.

### Sprite sheets and generation

A logical SpriteSheet can span multiple image files. Its time map associates each playback interval with an image file and a tile rectangle within that image. Providers upload the images and time map for the selected file version. For generated sheets, pacanido uses `ffmpeg` to extract frames and produces the images and time map together. Clients retrieve either kind through the same API.

Administrators can enable automatic video preview generation and sprite sheet generation independently for each library. Background jobs use `ffmpeg` to produce the configured previews. Scans and regeneration may replace generated assets only. Uploaded images and sprite sheets survive both operations.

Standard preview generation is enabled by default. Sprite sheet generation is disabled by default. Unassigned files do not trigger image generation. When the first file is assigned to a Video that has no preview image, pacanido queues a still from that version if preview generation is enabled.

Enabling a processing feature later queues eligible existing files for background processing. Disabling it stops new jobs for that feature. Existing images and hashes remain available through the API.

## Personal feedback and playlists

Through a signed-in client, users can mark a Video as watched and create and manage their own playlists of videos. Each playlist belongs to one user and one library. The API accepts only videos from that library as entries. Entries reference the Video so users can choose a playable file version at playback time.

For each Video or Person, a user can independently mark it as a favorite, give it a like or a dislike, and assign a whole-star rating from 0 to 5. Users can clear a rating or change or clear their reaction. Within each library, clients can list favorite videos and people and filter both by the user's reaction or rating, including unrated items. An explicit zero-star rating remains distinct from an unset rating. Disliked items remain visible by default.

Each user can see and modify only their own feedback and playlists. Playlist reads and writes require both ownership by the signed-in user and access to the playlist’s library, including requests made directly by playlist ID. Feedback and playlist changes leave the shared library metadata intact.

Users can create an empty named playlist, rename it, and append, move, or remove individual entries. Each occurrence has its own `entryId`, so a user can deliberately include the same Video more than once. Retrying an append after a connection failure creates only one entry for that request. Deleting a playlist removes its entries and preserves the videos and viewing history.

The owner can remove all duplicates from a playlist in one API operation. In the current playlist order, the operation keeps the first entry for each Video ID and removes every later occurrence of that ID. The surviving entries retain their IDs and relative order. All playlist edits, including duplicate removal, use the playlist's revision. An edit based on a stale revision returns a conflict so the client can reload the current list.

## Viewing history and discovery

Clearing viewing history closes the user's existing playback sessions for that Video. Late reports from those sessions cannot recreate cleared history. A newly started session can record fresh history.

Users can clear their own viewing history for a Video across all its versions. This resets played intervals, play counts, resume positions, and automatically derived watched status. An explicit manual watched or unwatched choice is preserved, as are favorites, ratings, reactions, and playlist entries.

Playback clients report played intervals per user, session, and MediaFile. A session counts as one play only after more than 10 seconds of actual playback. Pauses and skipped sections add no time. Retried reports count once. Total viewing time includes genuine replays, while coverage counts each part of a file's timeline once across sessions.

During playback, clients report the current position and newly played intervals every 15 seconds. They report immediately on pause, seek, stop, and completion. Seeking closes the interval at the position before the jump. When a client opens its continue-watching view, it fetches the latest resume positions and file versions from the API.

Resume positions follow the order of playback actions across devices. A delayed report can contribute played intervals while a newer resume position remains in effect. A later deliberate backward seek and pause can set an earlier timeline position as the new resume point.

During a connection interruption, the client keeps unacknowledged reports for the user and playback session that produced them. Buffered playback contributes played intervals until playback pauses or the buffer runs dry. After reconnecting, the client retries each outstanding report with its original report ID. The server applies each report once, including when the original acknowledgment was lost. The client sends pending reports only under the originating account and discards that account's pending reports on explicit sign-out.

A Video is automatically marked watched for the user when coverage reaches 90% of any one version. Each version has its own resume position. A new version starts at the beginning, and a version played to the end starts over on replay. Manually marking a Video watched or unwatched preserves its history and play count. After a manual reset to unwatched, previously recorded intervals alone cannot mark it watched again.

The API exposes watched status, play count, total viewing time, and the time of the last playback for each user and video. Clients can use these to surface unseen videos or frequently replayed favorites within the same library. The MVP uses a single library type.

## Administration and access

### Accounts and sign-in

The pilot uses local accounts with a username and password as the sole sign-in factor. Account creation and recovery work without email. A future notification feature can use separately configured recipients for administrative alerts.

The operator creates the first administrator with an interactive command inside the Docker container. The command prompts for the password with input hidden. Administrators create subsequent accounts in the web app.

Passwords must contain at least 15 characters. The sign-in flow supports passphrases and password managers. When a password is set or changed, pacanido rejects common passwords and passwords known to be compromised. ASP.NET Core Identity stores and verifies passwords using its versioned, salted password hasher.

The server throttles failed sign-in attempts by both account and source address, with short, increasing delays. Unknown usernames and incorrect passwords produce the same sign-in error.

### Demo mode

Demo mode is off by default. An administrator can enable it in the web app, select the libraries to showcase, and set the reset interval (24 hours by default). While enabled, the web app labels the instance **DEMO**. The sign-in page displays the shared demo username and password, explains that visitors share activity until the next reset, and shows when that reset is due. Server discovery exposes the demo status and next reset time so external clients can display them too.

Visitors use the displayed credentials with the ordinary user sign-in flow. The dedicated demo account can browse and play videos in the selected libraries and try personal features such as playlists and ratings. Only administrators control its credentials and library grants. The account has no administrative or provider privileges.

At each reset, the server returns the demo account to its initial state with empty playlists, feedback, and viewing history and default playback preferences. It revokes demo sessions so queued reports from before the reset cannot restore old activity. Visitors can immediately sign in again with the displayed credentials. The reset affects only the dedicated demo account. The schedule survives restarts, and an overdue reset completes before demo access resumes. Disabling demo mode removes the public credentials from the sign-in page, closes demo sessions, and disables demo sign-in. Enabling it again starts a fresh demo period.

### User access and account lifecycle

Revoking a user's library grant takes effect on the next request, including requests for images and streams. Continue-watching and favorites hide entries from that library, and its playlists become inaccessible in full. Viewing history, ratings, and playlists are retained and become visible again if the grant is restored.

Deactivating an account revokes all its web and device sessions and blocks new sign-ins. Personal data is retained. After reactivation, the user signs in again.

Permanent account deletion requires confirmation and removes the user's grants, sessions, viewing history, feedback, favorites, and playlists. The shared catalog and other users' data are preserved. The last active administrator can be deactivated or deleted only after another active administrator is in place.

### Native app sign-in

The MVP supports two ways for a native client to start a user session on the user's pacanido server:

- **Direct sign-in.** Users can enter their username and password in the app itself, for example on a phone or tablet. The app submits credentials to the configured HTTP or HTTPS server address. The same sign-in throttling and error handling apply.
- **Device authorization.** A client such as a TV app displays the server's verification address and a short-lived, single-use code. It may also display a QR code. The user opens the address on another device, signs in, and confirms the device name and code before the server grants the session. The HTTPS flow follows the OAuth Device Authorization Grant (RFC 8628). The pilot also supports the same pairing experience on a configured local HTTP server.

Both flows grant access to the signed-in user's libraries and personal feedback. Apps persist a revocable session credential in protected device storage so users stay signed in across restarts. Users can revoke individual device sessions. A shared device can hold separate sessions for multiple accounts and uses the selected account's session for playback and feedback.

### Web sessions and recovery

The React web app uses `HttpOnly` and `SameSite` session cookies and protects state-changing requests against CSRF. Cookies carry the `Secure` attribute for HTTPS deployments, including when TLS terminates at a reverse proxy. A deployment configured for plain HTTP supports web sessions without that attribute.

To initiate account recovery, an administrator confirms their own password and generates a short-lived, single-use code in the web app. The administrator hands the code to the user, who redeems it to set a new password. A successful password reset revokes all existing web and native device sessions for that account.

If an administrator loses access, the operator can reset that account's password through the local container console, including when it is the only administrator account. Recovery requires no permanent emergency account or master password.

### Library access and API keys

Administrators can change a library folder's path while preserving its `folderId`. The next scan checks files at the new location using the file identity rules. Recognized files retain their video associations and users' resume positions.

Removing a folder from a library stops scans for that folder and marks its file versions unavailable. Catalog entries, associations, and viewing history are preserved. Versions in other available folders remain playable.

Before permanently deleting a library, the web app shows the affected video and file version counts and asks for confirmation. Deletion removes the library's catalog, managed image assets, and associated user data. Deleting the library also deletes all personal playlists belonging to it. Its profile remains in the profile catalog. Changing a folder path, removing a folder, and deleting a library all preserve original videos, external subtitles, and sidecars on disk.

The MVP web app lets administrators manage users, grant library access, configure library folders and processing settings, and manage named API keys. Administrators grant read-only or read/write access separately for each library. The same key can therefore authorize updates in one library and only reads in another. Personal feedback requires the corresponding user's login.

The web app displays the full key once at issuance. Afterward it shows a short key identifier and the time of last use. Replacing a key immediately invalidates the previous key. Administrators grant a key its libraries in the same dialog that creates it, and can revoke an individual library grant or disable the key. These changes apply from the next request and preserve previously submitted metadata. The videos of a disabled key have no owner.

Administrators browse and correct the catalog in the web app (see "Editing in the administration app"). External client applications provide video browsing for users and playback. Administration through the API is planned for a later release, once the administrative interface has stabilized.

## Open formats and developer tools

At pilot launch, the project will publish the OpenAPI specification and SDKs for Swift, TypeScript, .NET, and Kotlin.

Both APIs launch at v1. Until the 1.0 release, v1 can still change incompatibly; the release candidates do not fix it. Optional fields may be added within a major version. Removing fields or changing their meanings requires a new major version. Each SDK declares the API major version it supports. The portable JSON format has an independent schema version.

### Pilot client API

Authenticated clients and providers can query the API version, supported media formats, and available hash algorithms in machine-readable form. For each authorized library they can also retrieve the hash algorithms enabled there.

Title and person-name searches match case-insensitive substrings within an authorized library. People with the same name appear as separate results with their IDs and any available profile images. When filtering videos by both person and role, the same Credit must match both criteria.

Clients can filter records by exact values of custom fields described by the library profile, including an explicit filter for an unset value. Boolean false, integer zero, and an unset field are distinct. Sorting videos by `createdAt` descending provides a recently added view independent of recording dates, publication dates, and later edits.

Clients can filter videos by studio, source, genre, category, tag, and credited person. Values within a filter are combined with OR. Different filters and title search criteria are combined with AND. Signed-in users can also filter by their own watched status, favorites, and star ratings. Video lists support sorting by title, recording date, publication date, last playback, and play count. All result lists support pagination.

A continue-watching query returns the signed-in user's in-progress file versions in descending order of last playback activity. Each result includes the video, version label when available, preview image when available, resume position, and duration of that version. Two in-progress versions of one Video appear separately and may be grouped by the client. Users can hide an individual version from this view while retaining its history, watched status, and resume position. Deliberately playing and pausing that version again brings it back into the view.

Each library exposes a change cursor for clients and providers that maintain a local catalog. Given a previous cursor, the API returns shared catalog records created or updated since that cursor, identifies deleted records, and supplies the next cursor. Personal feedback, playlists, and playback activity remain accessible only through the signed-in user's API.

For an initial sync, the API provides a paginated snapshot of the authorized library catalog and a change cursor for that same point in time. All snapshot pages reflect that state. After applying the final page, the client uses the cursor to retrieve changes made during the initial sync. Clients that query the server directly can use the ordinary search and listing endpoints.

A client saves the next cursor only after applying the corresponding changes locally. It can safely replay a page by updating records by stable ID and ignoring deletions already applied. If the server can no longer supply a complete sequence from a cursor, it explicitly requests a fresh initial sync for that library.

Providers can filter the initial file listing and subsequent changes by assignment and by availability of a selected hash. For example, a provider can request unassigned files with a ready OSHash. A filename-based provider can omit the hash condition. Hash completion, changes in file availability, and video assignments are MediaFile changes. A filtered cursor reports files entering or leaving its result set as well as updates to matching files, so providers can poll for work and resume from their saved cursor.

Reading a candidate leaves it available to other providers. If two providers try to assign the same file, the first successful assignment changes its revision and the server rejects a later assignment based on the old revision.

### Portable JSON metadata and sidecars

Each published format version includes a public JSON Schema and a complete example export. Providers can validate structure, types, and required fields locally. The destination server checks library-specific rules, including profile compatibility and allowed codes.

Each export includes the `profileRevision` used alongside its `profileId`. If the destination profile is older, preflight validation reports both revisions so the administrator can update the profile in the destination catalog. A newer compatible revision can accept an older export. A document from another profile can be imported when it uses no custom fields, coded fields, or external IDs.

One JSON document describes one Video and all its file versions. It includes a `schemaVersion` for the document format, the source library's `profileId`, the video's descriptive metadata, and its file versions. Each file entry carries its filename, relative directory path, and available hashes with their algorithm names. The export covers shared library metadata only. Viewing history, ratings, favorites, and playlists remain private to each user.

The document includes the metadata records referenced by the video. Document-local identifiers connect these records, so a credit can refer unambiguously to one of two people with the same name. Relative paths reference accompanying image files. Sprite sheet references and their time maps belong to the corresponding file version.

The API exports the current metadata for a Video as JSON. A client can save it as a sidecar, for example `interview.pacanido.json`, with a companion directory for images. To import it, a provider matches records and scanned files in the destination library and submits metadata through the metadata management API under the usual profile, access, and ownership rules. The importing provider becomes the owner of the video. Sidecar import is explicit. Library scans leave sidecars untouched, which supports read-only media folders and preserves subsequent API edits.

Provider tools can preview which records they plan to create, reuse, or update for each Video and show unresolved matches. An operator can resolve ambiguous matches, such as two people with the same name. The metadata validation API checks the proposed plan. The provider remains responsible for duplicate resolution.

Providers can import shared metadata and associate the versions already discovered in the destination library. They report unmatched versions as missing from the destination. Only the scanner creates MediaFile records. If a referenced portrait, preview image, or sprite sheet is missing, the preview identifies the asset. The operator can supply it or explicitly continue without it, preserving existing destination artwork.

### Applying an import plan

One Video is the atomic unit of import. The provider submits its metadata, selected related records and credits, and file associations in one plan. The plan includes the observed revisions of existing records it will modify. If any revision is stale, the server identifies the affected record and rejects the whole plan. It checks all assignments before committing the changes together.

Providers may stage portraits, previews, and sprite sheets before committing. Staged assets become visible with their catalog associations only upon a successful commit. The server cleans up unlinked staged uploads after 24 hours and preserves assets already in use.

A successful import returns a mapping from each document-local identifier to its pacanido ID. Replaying the same import with its original `Idempotency-Key` within the 24-hour retention period returns the same mapping. For a collection, provider tools track success or failure per Video, continue with independent imports, and let the operator retry outstanding items.

## Pilot installation and operation

Clients accept both HTTP and HTTPS server addresses. The operator configures the client-facing base URL. The administration app displays it as text and as a QR code containing only the address. Device sign-in generates its own short-lived code. Both APIs, sign-in, and playback support the configured scheme. The server uses the external base URL for pairing, artwork, subtitle, and playback links. The documented reverse proxy setup is tested for byte-range seeking. HTTPS is recommended for internet-facing installations because plain HTTP leaves credentials and media traffic unencrypted in transit.

An installed server supports local sign-in, browsing, Direct Play, and personal feedback during an internet outage when its local address remains reachable. Stored metadata, artwork, and profile definitions remain available. Individual external providers may need internet access.

Each installation has a stable server ID stored in the backed-up data directory. Clients can recognize the installation after an address change. If a saved address presents a different server ID, the client requires a fresh sign-in before sending stored credentials.

The administration app offers a setup check for write access to the data directory, read access to media folders, and availability of `ffprobe` and `ffmpeg`. It distinguishes a reachable empty folder from an unreachable folder.

The project publishes Docker images for x86-64 and ARM64 and a Compose example pinned to a release tag. An initial deployment needs a persistent data volume and a read-only media folder. The operator chooses when to upgrade.

For each library, the administration app shows the number of discovered files, files assigned to a Video, and playable videos, alongside provider access status. It also displays the server version, folder availability, pending jobs, and recent processing errors. Diagnostics stay local. Routine logs omit passwords, API keys, playback URLs, and personal ratings. The operator chooses which diagnostic excerpts to share.

Before a release first migrates the database schema, pacanido creates a consistent SQLite backup. If migration fails, it reports the cause and blocks application writes against the new schema. Upgrades that also rewrite managed images or other persistent data require a full data directory backup before upgrading.

### Pilot acceptance

Implementation is complete when a reproducible release candidate passes the pilot acceptance run on a fresh x86-64 installation. ARM64 remains a release image target outside the pilot acceptance criteria. The candidate includes release artifacts and the compatibility table. Public publication is a separate release step once registry destinations and package names have been chosen.

The project publishes a freely redistributable sample library with two versions of one clip, an external subtitle file, a portrait, and a complete JSON export. Each sample file has a published byte size, OSHash, and SHA-256 reference value where the algorithm applies. Each supported perceptual hash algorithm also ships with versioned test vectors.

Each Swift, Kotlin, TypeScript, and .NET SDK includes two end-to-end examples. A provider finds a file by OSHash and associates its metadata. A signed-in user finds the video, starts Direct Play, and reports playback progress.

Both APIs return stable error codes and English explanations. Field validation errors include the field path. All SDKs preserve the original server error code so applications can handle it directly.

For every pilot release, the acceptance run exercises each SDK's examples against the Docker release image using the public APIs. A published compatibility table identifies the server, OpenAPI specification, JSON Schema, and SDK versions tested together.

On a fresh installation, an administrator configures a library folder. An independent metadata provider discovers a file by OSHash, associates it with a Video, and supplies a preview image. A user signs in to a separate reference client, plays the video, and resumes the same version on a second device at the saved position. Both integrations use the public APIs. The project includes a runnable example provider and a minimal browser player for this test. The installation guide walks an operator from a fresh deployment through first playback with these tools. End-user catalog browsing and media management are supplied by external applications.

The demo acceptance run enables demo mode, signs in with the displayed credentials, and verifies that the visitor can play a video and is denied administrative access. It records progress and creates a playlist, advances through a scheduled reset, and verifies that a fresh demo sign-in starts with empty history and playlists while a regular user's playlist survives. Disabling demo mode must reject both an existing demo session and a new demo sign-in.

## Backup and restore

The persistent pacanido data directory is the backup unit. It contains the SQLite database, all managed images and sprite sheets, and the server configuration needed for recovery. Operators back up the original videos separately.

For a consistent backup, stop the container, copy the entire data directory, and restart the container. The pilot documents this procedure and leaves scheduling to the operator.

To restore on another host, restore the data directory with the container stopped and mount the video folders at their original paths inside the container. Host paths may differ. After startup, existing users can sign in, open their playlists, and resume the same file versions at their saved positions. The restored catalog preserves provider metadata, file IDs, and video associations.

## Technology and language

The server uses a .NET 10 backend. SQLite is the only supported database for the MVP. The administrative web app uses React and has a simple, uncluttered design with dark mode. The repository uses English throughout. The initial interface is English-only, with multilingual support outside the MVP.
