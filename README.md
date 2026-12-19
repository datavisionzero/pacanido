<h1><img src="design/bildfenster/pacanido-panel.png" alt="pacanido Server" width="320"></h1>

A self-hosted video catalog and Direct Play server. Pacanido 0.4.4 includes a .NET 10 server, SQLite storage, a React administration console, a browser player and a sample metadata provider. See the [0.4.x compatibility policy](#updates-and-compatibility) and [product vision](VISION.md).

**Using a metadata service?** [Connect a source](#metadata-sources) to search its catalog, match files by hash or work offline.

**Running a metadata service?** [Implement the Metadata Source API](contracts/metadata-source-v1.md) to make your catalog available to pacanido users. You can start with two HTTP endpoints.

## Install Pacanido

The [GitHub release](https://github.com/datavisionzero/pacanido/releases/tag/v0.4.4) includes the developer kit and offline image archives. From the repository root or the extracted developer kit, start the published Linux image for x86-64 or ARM64:

```sh
docker compose up -d
```

On a NAS, paste [`compose.yaml`](compose.yaml) into the container manager as a new project or stack and change the media folder line to the folder with your videos. [Install Pacanido on a NAS](docs/nas.md) has step-by-step guides for Synology, QNAP, UGREEN, TrueNAS, Portainer and Unraid, and describes the image tags.

The server runs as user and group 1000:1000 unless you set `PUID` and `PGID`. See [Files and permissions on a NAS](#files-and-permissions-on-a-nas).

To build the image locally from the repository root:

```sh
docker build -t ghcr.io/datavisionzero/pacanido:0.4.4 .
docker compose up -d
```

Open http://localhost:8080, or the host's LAN address with port 8080, within 30 minutes of the server start and create the administrator with a passphrase of at least 15 characters. Until an administrator exists, whoever opens the console first can create it. After 30 minutes the setup closes; restart the container to open it again. To require a code instead, set `PACANIDO_SETUP_CODE` in the container environment. The console then asks for this value and the setup does not close. You can also create the administrator at the console with `docker compose exec pacanido dotnet Pacanido.dll create-admin operator`.

Sign in and add a library named **Signals** with the mounted folder **/media**. To name the videos after their folders and files, open the library's **Metadata** tab, choose **Enable…** next to **Folder and file names**, check the preview and enable it. For the sample provider below, create a viewer account and an API key with read and write access to Signals; copy the key when it appears. Under access, give the viewer read access to Signals. The administrator has separate library grants.

The default mount contains two versions of the same 24-second clip (H.264/AAC in MP4 and VP9/Opus in WebM). For another media collection set `PACANIDO_MEDIA_SOURCE` to its host directory. Compose publishes port 8080 on all host interfaces, so other devices on the LAN can reach the server. Set `PACANIDO_HTTP_PORT` for another host port, or `PACANIDO_HTTP_BIND_IP=127.0.0.1` to keep the server on this machine. For the Android phone app and other HTTPS clients, follow [HTTPS at home](deploy/caddy/README.md). Android TV also supports the private LAN address directly.

### Files and permissions on a NAS

The server writes only to its data folder (`/data`) and reads the media folder (`/media`). It runs as the user and group given by `PUID` and `PGID` (default 1000:1000) and never as root. Set them to a NAS user that can read your videos, usually the owner of the share. Run `id <name>` on the NAS to find the numbers. Common values are 1026:100 for the first user on Synology, 99:100 on Unraid and 568:568 for TrueNAS apps. If the videos are readable only by a second group, add it with `group_add`.

By default the data lives in a Docker volume, which works with any `PUID` and `PGID`. To keep it with your other NAS data and backups, set `PACANIDO_DATA_SOURCE` or change the data line in `compose.yaml` to a folder such as `/volume1/docker/pacanido`. Create the folder before the first start and make `PUID:PGID` its owner. Docker creates a missing folder as root, which the server cannot write. Keep the data folder on a local disk of the NAS, not on an NFS or SMB mount, because the SQLite database does not work reliably on network file systems.

If the data folder is not writable, the server stops and its log names the user and group it runs as. **System → Processing** in the admin console shows whether the data folder is writable, whether the media folder is readable and which user and group the server runs as. After changing `PUID` or `PGID` for an existing data folder or volume, give the new user its files, for example with `sudo chown -R 1026:100 /volume1/docker/pacanido`. For a Docker volume, run `docker run --rm -u 0 -v pacanido_data:/data --entrypoint chown ghcr.io/datavisionzero/pacanido:0.4.4 -R 1026:100 /data`; the volume name has the Compose project name as prefix.

### Connect Android TV over HTTP on your LAN

Give the Docker host a stable private IPv4 address, for example 192.168.1.50. The standard `compose.yaml` needs no further settings. From a second device on the same LAN, open `http://192.168.1.50:8080/api/discovery` and check for the server ID. Use `http://192.168.1.50:8080` for manual entry.

Without `PACANIDO_BASE_URL` the server returns relative links for video and subtitles and builds pairing links from the address each client used, so the same server works under its LAN IP, a host name and a VPN address. Set `PACANIDO_BASE_URL` only when clients must receive one fixed absolute address. To listen on a single interface, set `PACANIDO_HTTP_BIND_IP` to its address.

This mode needs no domain, certificate or Tailscale. Login and session credentials travel in cleartext. Use a trusted LAN, restrict inbound TCP 8080 to your LAN subnet at the firewall, and leave router port forwarding for this port disabled. For a server behind an existing HTTPS proxy, keep its upstream private and add the LAN-only HTTP listener at the proxy. To serve both schemes, leave `PACANIDO_BASE_URL` empty, preserve the request host and configure the trusted proxy to forward the request scheme. The backend then returns relative media links and uses the incoming origin for pairing.

### Advertise the server to Android TV

`compose.yaml` also starts a small `discovery` service that announces the server on the LAN, so Android TV lists it without an address. It runs in the host network, because multicast does not leave Docker's bridge network, and needs no settings: it announces the host's IPv4 address of the default route, the port from `PACANIDO_HTTP_PORT` and the host name as the server label. It checks the server every ten seconds, withdraws the announcement when the server does not answer and logs why. Set `PACANIDO_DISCOVERY_NAME` for another label, `PACANIDO_DISCOVERY_IP` to choose the interface on a host with several networks, or `PACANIDO_DISCOVERY=off` to disable it. On Docker Desktop and other hosts without a host network, the service only logs that it found no LAN address; clients can still connect by address.

`compose.https.yaml` starts the same service. It announces HTTPS on `PACANIDO_LAN_IP` with `PACANIDO_HOST` as the certificate's DNS name, which must resolve to the proxy from both the host and the TV.

Clients on the same multicast-capable LAN can browse `_pacanido._tcp`. Allow mDNS (UDP 5353) on the LAN interface. To check from a second Linux device, run `avahi-browse -rt _pacanido._tcp`. The [client contract](contracts/README.md#lan-server-discovery) describes endpoint selection and pairing.

## Import the sample and play it

Set `PACANIDO_PROVIDER_KEY` in your shell to the key you copied. Request `GET /api/provider/libraries` with this key as a Bearer credential to select a library by name and obtain its UUID and `writable` grant. A valid key without grants returns an empty list. On a newly created writable library run:

```sh
python3 examples/provider.py http://localhost:8080 LIBRARY_UUID
```

The example registers its profile, waits for the scanner's 60-second stability check, looks up both OSHashes, creates the video, assigns both files and uploads a preview. Open **Open library player**, sign in as the viewer, select a version and play it. Pause and open the same version in another signed-in browser to resume.

The original sample clips, artwork, subtitles and sidecar are freely redistributable under the repository's MIT license. [The sample manifest](samples/manifest.json) lists sizes and SHA-256 values, with OSHash for both clips. The server image includes FFmpeg and FFprobe. After installation the running server and browser use local assets.

## Automated verification

```sh
docker build -t pacanido:0.4.4 .
sh tests/docker-playback.sh
```

This creates an isolated container with a temporary writable layer and the sample media mounted read-only. It tests access grants, the sample provider, two versions, a byte-range request, resume from another login, logout revocation, demo playback, the scheduled demo reset, isolation from the regular user's playlist and disabling demo mode. Allow about two minutes. Test passwords are generated for each run.

On a dedicated demo server, set `PACANIDO_DEMO_ADMIN_PREVIEW=true` to let the active demo account view the administration console. This exposes the server-wide status, including account names, folder paths and processing errors, to demo visitors. The console offers a one-click demo login. Administrator privileges are still required for configuration changes.

## Browse and edit the catalog

Select **Catalog** in the administration console and choose the library. The catalog has separate lists for videos, files without a video, all files, and the people, studios, categories, genres, tags and sources of the library. The video list shows each video's studios, people, tags and owner; filter it by locked, unowned or unplayable videos and by missing studios, people, tags, genres, categories or source, and search titles, file names, paths and hashes. Select videos with their checkboxes, or every video that matches the filters, to add, replace or remove studios, people, tags, genres and categories, set or clear the source, and lock or unlock them in one step. In the lists of people, studios and the other records, select entries to delete them or to merge duplicates into the one you keep. Each video, file, person, studio, category, genre, tag and source has a read-only page; **Edit metadata** or **Edit** opens a separate form. Saving keeps the video's owner and locks the video by default, so plugins and API keys do not overwrite the correction. A file without a video can become a new video or a version of an existing one.

## Browse and play videos

Open **/player.html** and sign in with a viewer account. Select a library in the header. On a phone the four main sections move to the bottom of the screen.

- **Discover** shows unfinished videos above the catalog. Search by title, open **Filters** or sort by recent playback to see when you last played each video. Switch between grid and list using the two layout buttons.
- Open **Profile → Settings → Video cards** and use **Below title** to show studios, genres, categories, tags, dates or one custom field. **Studio** is the default. **Off** hides the line. The server saves this choice per viewer and library. Missing values leave the line out. The number in the corner of a preview indicates multiple available versions.
- **Studios** and **People** open filtered video lists. The filmstrip shows the number of videos in a studio. The person with a play symbol shows your play count, both in **Studios** and on video cards sorted by **Most played**. Use the heart to save a person. **My library** includes unfinished videos, history, favorite videos and people, and personal playlists.
- Use the three dots on a card to change favorites, add the video to a playlist or remove it from Continue watching. Use the icons beside the video title to rate, react, save a favorite or add to a playlist. Select the same rating again to clear it. The version picker appears below the video when multiple versions are available. Select a linked credit to find related videos.
- Under **Profile → Settings**, you can also change the seek steps and blur video previews. These two settings and the layout stay in this browser. Use J or Left Arrow to go back, L or Right Arrow to skip ahead, K or Space to pause or play, M to mute and F for fullscreen.

## Browse and clean up library files

Select **Catalog** in the administration console, then **All files**. Search paths and filter by media folder, availability, assignment or processing errors. File details show hashes, size, analysis and catalog assignment. Administrators can preview available, analyzed files directly, including files that are not assigned to a catalog video; playback support depends on the browser and the file's codecs.

**Clean up missing files** previews obsolete database entries before asking for confirmation. Cleanup only removes confirmed-missing, unassigned entries without protected references or playback data. Unavailable folders and scans in progress block their entries from cleanup. If the candidates change, refresh the preview before confirming. Source files on the media share are never deleted. This is a manual operation; updating the server does not run cleanup.

## Updates and compatibility

The current stable server series is **0.4.x**. Version 0.4.4 keeps database schema 25 on upgrades from 0.4.2 and 0.4.3. A direct upgrade from 0.3.0 migrates schema 23 to 25. The public media and provider APIs and plugin API 1.1.0 stay compatible. Patch releases in this series fix bugs and security issues. Larger features go into the next minor series.

- **Data.** You can upgrade directly from any stable 0.4.x version to a later 0.4.x version. The server migrates the database at startup. Downgrades require a backup from before the update.
- **Media and provider APIs.** Clients written against the [public HTTP contract](contracts/openapi-v1.json) shipped with the first stable version of this series continue to work throughout 0.4.x. Existing operations, required inputs and field meanings stay compatible. Clients should ignore additional optional response fields. The [sidecar schema](contracts/sidecar-v1.schema.json) remains at version 1.
- **Plugins.** Plugins built against the documented [plugin API](PLUGINS.md) supported by 0.4.4 remain compatible throughout 0.4.x. Plugin-specific requirements still apply.
- **Separate interfaces.** The [Metadata Source API](contracts/metadata-source-v1.md#compatibility-and-releases) remains a draft. The [editor contract](contracts/editor.md) and [SDKs](sdk/README.md) have their own versions. Internal administration routes outside the editor contract can change. Check the release notes before changing minor series.

To update Compose, [back up the stopped data volume](#backup-and-restore), change both server and discovery image tags to the same exact version, then run `docker compose pull` and `docker compose up -d`. Preserve the existing volume and media paths. To roll back, stop the new server, restore the complete backup and start the previous image.

## Backup and restore

Stop the service with `docker compose stop`. Copy the entire contents of the named volume mounted at `/data` before restarting. The SQLite database, server ID and uploaded artwork are stored there. Back up the source video and subtitle folders separately. To restore, stop the destination service, restore the data volume and mount the media at the same paths inside the container. Set the destination client-facing URL before starting the service.

Open the database only through the server. The server replaces SQLite's `NOCASE` collation and `lower()` with Unicode-aware versions, and the unique indexes on user and library names are built with them. The `sqlite3` tool and other SQLite programs use the ASCII-only built-ins, so for names with non-ASCII letters they report those indexes as corrupt, and writes made with them can corrupt the indexes. Back up by copying the stopped volume as described above, not with `sqlite3 .backup`.

## Developer interfaces

### Choose a metadata integration

| What you want to build | Interface | How it connects |
| --- | --- | --- |
| A service that offers metadata to pacanido users | [Metadata Source API v1 draft](contracts/metadata-source-v1.md) | pacanido calls your HTTPS service. |
| An application that reads or updates a pacanido library | [Provider API](contracts/README.md#provider-workflow) | Your application calls pacanido with a provider key. |
| A .NET extension for matching, hashing or scheduled tasks | [Plugin API](PLUGINS.md#writing-a-plugin) | Your code runs inside the pacanido server. |

### Implement the Metadata Source API

Start with [discovery and a single lookup](contracts/metadata-source-v1.md#getting-started-in-5-minutes), or offer just a searchable collection such as people. Each service advertises its own capabilities. Administrators can connect it without installing a plugin or restarting the server.

Use the [OpenAPI document](contracts/metadata-source-v1.json) with its [sidecar schema](contracts/sidecar-v1.schema.json). [Run the Python example](examples/metadata-source/README.md) and [check your service](contracts/metadata-source-v1.md#implement-and-test-a-service) with the [conformance tests](tests/metadata-source-contract.py).

### Editor, provider and media clients

Native administrators can use the [editor API](contracts/editor.md) to review catalog edits and reconcile changes on read-only media shares. The [editor contract](contracts/editor-v1.json) is served at `/openapi/editor-v1.json`.

The live OpenAPI document is at `/openapi/v1.json`. The [checked-in API contract](contracts/openapi-v1.json) and [portable document schema](contracts/sidecar-v1.schema.json) accompany each release kit. A provider presents its key as a Bearer credential. Native media clients use a separate, revocable user credential. See the [SDK compatibility and examples](sdk/README.md).

Every video belongs to one plugin or API key, which alone changes it unless another takes it over explicitly; locked videos keep manual corrections. Providers can discover granted libraries, read per-library `/scan-status`, synchronize a compact file inventory with `/snapshot?view=hashes` and `/changes?view=hashes`, and look up records by exact `externalId1` or `externalId2`. Independent `fileMissing` and `folderReachable` flags distinguish obsolete file versions from disconnected media folders. See [the provider contract](contracts/README.md) for counts, filters and cursor handling.

Use `examples/export-sidecar.py` to write a video document and download its referenced artwork. Use `examples/import-sidecar.py` to stage the assets, match the files by OSHash and validate an import. Pass `--bindings` for explicit reuse or update decisions and `--commit` to apply a plan. The destination library must already have the matching profile.

## Metadata sources

Building a service? See the [Metadata Source API guide](contracts/metadata-source-v1.md).

Open **Metadata sources → Add source → Connect an API source**. Enter the base URL and any key supplied by the service operator, then select the libraries. Each connection is independent and starts immediately. Choose its priority on each library's **Metadata** tab. Review matches under **Catalog → Suggestions** or opt into automatic imports for exact matches. Only connect services you trust. Protect the data volume and backups because the server stores recoverable service keys there.

To replace a plugin in one library, open **Libraries → [library] → Metadata**, choose **Configure** next to the plugin and then **Switch to API…**. Choose an existing connection or enter the API endpoint and key. For a new connection, check the automatic import option, which starts with the plugin's setting. Existing connections keep their own import policy. Choose **Verify and switch** to check the service and enable remote lookup at the plugin's priority. This sends supported file hashes to the service.

The plugin stays installed for other libraries. Switching removes its settings for this library only. Resolve any open suggestions from that plugin in this library first. Matching runs in the background. Existing videos keep their metadata until a match is accepted. Locked videos stay locked. If verification fails, the library keeps its original configuration.

If only the primary name matches a person or studio, review the suggestion before reusing the record. An alternative name never establishes a link. If different person IDs in one API result would map to the same person by name, the match waits under **Catalog → Suggestions**. Accepting it creates separate records for the people who lack an ID match. Check the existing records first to avoid duplicates.

Choose **File matching** for each source on its **Libraries** tab. **Connect an API source** starts with **Reference only** selected. Existing connections keep their previous behavior. The available modes depend on the service.

| Mode | What to sync first | Requests during matching and import |
| --- | --- | --- |
| Reference only | Optional collections for the editor | None. Automatic matching is off. |
| Remote lookup | Nothing | Sends supported OSHash and SHA-256 values individually or in batches. May request artwork by ID during import. |
| Local hash index | Hash index | Compares hashes locally. Fetches a complete video by ID only for a unique match. This reveals the selected video to the service. Skips artwork. |
| Offline copy | Videos and versions | None. Uses the last completed copy, including any cached covers and portraits. |

Open the source and use **Libraries → Local reference catalog → Save and sync now** for the selected collection. For offline artwork, enable covers for videos and sync **People** with portraits. Changing to offline pauses active downloads and makes all schedules for that source and library manual. To update the copy, explicitly start a sync while connected. Connection checks, live searches, previews and syncs still contact the service. Sync sends collection names, limits and cursors, plus separate requests for optional artwork. Other libraries and sources retain their own settings.

A local miss never triggers remote hash lookup. If the service only indexes SHA-256, enable SHA-256 in the library. Matching requires one unambiguous version and agreement on every shared hash. When the index and fetched video disagree, refresh the index. Publishing changed records rechecks eligible files and replaces outstanding suggestions. Applied or dismissed results, locks and source priorities are preserved.

Remote lookup asks the service once for each file. A service may learn a file's hash later, so each source has the setting **Check files without a match again**: never, every week or every month. It applies to libraries that use Remote lookup and starts with never. A local hash index and an offline copy notice new hashes with every synchronization, so prefer them for a catalog that often lists videos before their files. **Check unmatched files again** asks at once.

Open a connection to verify its credentials and refresh capabilities on its **Overview**. **Browse → Service catalog** previews available records: it sends search terms to the service and leaves your library unchanged.

For a service advertising `sync`, choose a collection under **Local reference catalog** in the card of each library on the **Libraries** tab. Select manual, hourly, daily or weekly updates and choose **Save and sync now**. Repeat for each collection you want. People and videos can include portraits and covers if the service supports artwork. **Browse → Local records** works with the service offline. Use a partial name, an exact source or external ID, or a full video file hash. These records stay out of library lists and playback.

Each update keeps the last complete copy available. Pause to preserve progress and suspend the schedule. Resume to continue from the last saved page, or request a fresh snapshot to start over. The size shown counts JSON and image bytes, including pending pages. Allow extra space for indexes, large updates and backups. The SQLite database includes these copies, schedules and cursors. Clearing a collection frees space for reuse within SQLite.

Disabling the whole source suspends downloads and keeps local copies. Removing its library access clears that library's copies and schedules. Removing the source clears them for every library. Existing library metadata remains available.

In the video editor or when creating a video for an unassigned file, expand **Find metadata in a source**. Select a local copy or a live service, then choose a collection. Only a live query sends search terms to the service. Select **Review** to compare identities, field values and credits. Choose whether to create a record or reuse a possible match. Existing shared fields are kept unless you explicitly select replacements. Previews show available portraits and covers. Choosing **Use in draft** leaves the library untouched until you save the video. Reopen the search if a selection expires or another editor changes a selected record.

A service can list a video before anyone has a file of it. Such a video shows **No file version**: you can find it, review it and use its metadata in a draft, and no file is matched to it automatically. When the service later adds a version, the link stays. A file matching that version joins the linked video. If that video is locked or belongs to another owner, the match waits under **Catalog → Suggestions**.

An imported match links its service video to the library video in the same way. A file that matches another version of that service video later becomes a version of the same library video instead of a second video. If the file name plugin gave that file a video of its own in the meantime, that video is merged into the linked one, which keeps its favorites, ratings, playlist entries and playback history. Matches imported by earlier versions carry no link. Use the service video in the editor of such a video if you expect further versions.

Each link keeps the service identity and remote record ID through local changes and merges. Deleting the source or a cached record leaves existing library records and their history intact. Native editors can [link published IDs and reconcile source links](contracts/editor-sources.md#link-a-published-contribution) when the server advertises `sourceLinks`.

See [local matching and selective fetch](contracts/metadata-source-v1.md#local-matching-and-selective-fetch) for the index and offline formats, and the [roadmap](ROADMAP.md) for the scenarios covered by integration tests.

### Alternative titles, names and studio logos

Open a video, person or studio in **Catalog**, choose **Edit** and select **Add alternative**. The first title or name stays the primary display and sort value. Search finds each matching record once. Different people and studios may share alternative names. Select the intended record by identity when reviewing imports.

Open a studio to upload, replace or remove its logo. Selecting a file saves it immediately. Pacanido checks the studio revision and validates static JPEG, PNG and WebP files up to 16 MiB. The [editor contract](contracts/editor-catalog.md) describes changes and the [media API](contracts/README.md#browsing-and-playback) serves the local images.

Schema 25 backs up an older database before migration and builds local search tables from the existing catalog and cached reference documents. Keep the database and assets together in a protected backup. The database includes private Metashare credentials.

### Library mode and Metashare synchronization

New and upgraded libraries start in **Personal** mode. To follow published records, connect a Metashare API source with a separate server Read key. You can leave the library selection empty during connection setup. Open **Libraries → your library → Settings → Library mode**, select **Metashare** and the exact source, then preview and confirm. The share must report Contribution API 1.0.0-draft.3, 1.0.0 or a later 1.x release. Ask the operator to update an older share first. Preview downloads the published profile automatically when the share offers it to the server key. Otherwise supply the official pacanido JSON export for a new or revised custom profile. Review the publisher revision, existing values, affected libraries and any additional submission requirements before confirming.

The server checks linked videos and shared records even while the Mac editor is closed. It downloads published changes and artwork after alignment, preserves local work and exposes differences for review. The editor owns submissions and the member key. Returning to Personal stops these checks and retains metadata and comparison history. Lookup and match observation settings remain independent. See the [editor integration and recovery guide](contracts/editor-metashare.md).

**Currently unavailable** means the server cannot confirm publication. Only an explicit archive status displays **Archived**. The catalog keeps the local record, links, artwork and edits. The record view shows the last successful read and the next scheduled library check. A loss of Read access pauses synchronization. Restore access and review the connection again. A Read key can identify a retained archive only after the share supplied a proof to that key while the record was visible. A new key requires a new visible read.

### Automatic match observations for Metashare

This is off by default. Give the pacanido connection its own Metashare key with **Read** for lookup. To share file observations, grant that key **Confirm** as well. Keep the editor’s personal key in the editor.

1. In **Libraries → your library → Metadata**, choose **Configure** on the connected Metashare source. Select **Remote lookup**.
2. Under **Metashare match observations**, check the destination and choose **Enable observations**. Confirm once for this library and connection. An older service or a key without permission leaves observations off. Ordinary lookup continues.
3. Return here for the permission check, pending count and last batch results. **Turn off observations** stops pending reports. It cannot retract observations already received by the share. Disabling the connection, removing library access or leaving Remote lookup also clears consent.

The server checks existing files and new matches even when no editor is installed. It can repeat OSHash lookups for the initial pass. For each matching file it verifies the published version and reports only the share’s video ID, version ID and OSHash. Both probable and exact matches qualify. This evidence counts toward trust and means a file was present. It makes no claim of personal review. Import, suggestions, ownership and locks keep their usual rules.

Metashare counts a member once per association across keys, copies, libraries, clients and prior confirmations. The supplier cannot add a vote. For a wrong match, report it in Metashare with a reason and optionally the correct video. A reported conflict stays excluded from automatic observations. See the [editor interface and recovery rules](contracts/editor-sources.md#automatic-match-observations).

## Plugins

Plugins add metadata matching against external services, scheduled tasks, additional file hashes and administration endpoints. They are .NET assemblies that run inside the server. Open **Metadata sources → Add source** in the admin console. Choose **Install from the plugin catalog** or **Install from a file** to install a plugin. To [update a plugin](PLUGINS.md#updating-a-plugin), choose **Check for updates** or **Manage → Settings → Update from file**. Restart the server from the console to apply the changes. The reference plugin looks up new files by hash at a web service of your choice and imports the sidecar document it returns. See [PLUGINS.md](PLUGINS.md) for using, writing and publishing plugins.

Plugin packages and plugin data live in the data volume and are part of its backup.

## Reverse proxy

[The Nginx configuration](deploy/nginx.conf) forwards requests to the Compose service on port 8080. Run the proxy on the same Docker network and set `PACANIDO_BASE_URL` to the external URL. For TLS deployments configure the certificate and key at the proxy. Set `PACANIDO_TRUSTED_PROXIES` to the proxy's address or network (comma-separated addresses or CIDR ranges) so that the server reads the client address from `X-Forwarded-For`; without it every client shares the proxy's address and sign-in throttling applies to all of them together. Only list proxies that overwrite this header, and keep the backend port unreachable from other hosts. `compose.https.yaml` sets it for the bundled Caddy proxy. Admin session cookies use the Secure flag when the base URL starts with HTTPS. A session ends after 90 days without use. The browser player keeps its session in the browser's local storage until sign-out, so reloading the page or receiving a new player version does not require signing in again. The proxy acceptance test uses HTTP and verifies seeking through a real range request after a restore.

For a complete LAN HTTPS configuration, use [the Caddy guide](deploy/caddy/README.md) and `compose.https.yaml` **instead of** the HTTP Compose file. The Android touch app requires a trusted HTTPS connection, including artwork, media and subtitles. A self-signed certificate is not trusted automatically.

## Store assets

Use the [pacanido Server wordmark](design/bildfenster/pacanido.svg) on dark backgrounds. The gold “Server” distinguishes it from the Android and TV apps. For square icons and compact navigation, use the [shared play mark](design/bildfenster/bildfenster.svg) on its own.

NAS templates and app catalogs refer to the square icon at `https://raw.githubusercontent.com/datavisionzero/pacanido/main/design/bildfenster/bildfenster-512.png` and to the templates in [`deploy/unraid`](deploy/unraid). Keep these paths stable. Release images carry OCI labels with title, description, source, license, version and commit. Stable releases update the minor tag (for example `0.4`) and `latest`. Only prereleases move `next`. See [image tags](docs/nas.md#image-tags).

## Builds and tests

To test Metashare, pacanido and the native Mac Editor together, follow the [local integration guide](tests/joint/README.md). The [verification record](tests/joint/evidence.md) lists the tested revisions, results and limits of each run.

| GitHub Actions workflow | When it runs | What it does |
| --- | --- | --- |
| Test | Pull requests and pushes to `main` | Runs .NET unit and migration tests, metadata source conformance and integration tests, a Docker build, OpenAPI checks and an editor integration test with read-only media. |
| Nightly acceptance | Daily at 01:17 UTC on `main`, or manually | Builds both release archives. Runs the complete package suite with real scanner delays, migration and restart tests. |
| Package release | Manually for a selected ref, or called by Nightly and Release | Packages AMD64 and ARM64 in parallel. Checks catalog integration, file and plugin integration, Chromium with proxy restore and SDKs against the packaged AMD64 image. Keeps both archives for seven days. |
| Release | Explicitly dispatched on `main` for an existing tag | Reuses a verified pair of packages or calls Package release. Checks the main Test result, publishes nine verified assets and calls Publish release images. |
| Publish release images | Called by Release, or manually for recovery | Checks the published assets, versions and revisions and pushes both platforms to GHCR. |

### Publish a release

1. Run `sh scripts/set-version.sh VERSION` and review the diff, including the compatibility table and acceptance record. Put any upgrade instructions and protocol changes in `docs/releases/vVERSION.md` before committing. For Metadata Source API changes include the protocol version, capabilities, migration steps and a link to the [protocol release notes](contracts/metadata-source-v1.md#protocol-release-notes) at the release tag.
2. Get the version commit onto `main` through the usual process. Push an annotated tag `vVERSION` on that exact commit. No packaging or publication runs on a push or pull request. The Android emulator test for the Kotlin SDK remains a separate manual workflow.
3. To **publish**, run `gh workflow run release.yml --ref main -f tag=vVERSION` while that commit is the tip of `main`. To **test only**, run `gh workflow run package.yml --ref vVERSION`. Neither command deploys to any server.

Release looks for a successful Nightly on `main` or a manually dispatched Package release on `main` or the tag. Both unexpired artifacts must come from the same run in this repository at the exact commit. If none qualify, or with `-f rebuild=true`, Release builds and tests fresh packages. A version bump changes the commit and therefore requires a new package run.

Publication waits for the successful **Test** push run on the same commit. It verifies both SHA-256 manifests, OpenAPI documents, image architectures and OCI labels. The draft gets generated notes, links to the checks and any version-specific notes. Release verifies GitHub's uploaded asset digests before making it public. Only stable versions update the minor series and `latest`. Prereleases update `next`.

For a transient failure use **Re-run failed jobs** on the same run (`gh run rerun RUN_ID --failed`). A partial draft can resume with matching files. Conflicting assets stop publication. If only GHCR failed, rerun the images job or dispatch `publish-images.yml` for the published tag. After a code change start a fresh run and keep published tags immutable.

### Acceptance performance

The package jobs use independent BuildKit caches per architecture. The first build of each ISO week starts cold. Changes to dependency locks or the Dockerfile refresh the cache from matching layers within the week. These caches and the acceptance matrix are confined to the scheduled and explicitly dispatched workflows. At most three acceptance jobs run at once per workflow. For local checks, `sh tests/acceptance.sh IMAGE integration` runs both the `catalog` and `files` groups in sequence.

For fresh synthetic media, release jobs backdate the observation timestamp inside disposable containers before analysis. The real scanner, hashes, playback and ownership checks still run. Local tests default to the full interval. Set `PACANIDO_FAST_FIXTURES=1` to reproduce the accelerated suites. Nightly and the reverse-proxy restore test keep the normal interval. Run `python3 tests/release-pipeline.py` for offline checks of the release gates.

## Package a release locally

On an x86-64 Linux host with Docker, .NET 10, FFmpeg (including FFprobe), Python 3 and the Python `jsonschema` package, run `sh scripts/package-pilot.sh` from a clean checkout. It exports the committed tree, runs unit tests, builds the server image and plugin packages, checks the sample hashes and schema, and compares both live OpenAPI documents with the contracts. It writes the image archive, developer kit, plugin packages, API documents and checksums to `dist/pilot` (or `PACANIDO_RELEASE_DIRECTORY`), which must be empty or absent.

Use `sh scripts/package-pilot.sh --acceptance` to run the nightly suites against the exact image before packaging. To test an existing local image separately, run `sh tests/acceptance.sh IMAGE` and optionally append `integration`, `browser` or `sdk`.

Use `docker load -i dist/pilot/pacanido-image.tar.gz` to install the packaged image locally, then `docker tag pacanido:0.4.4 ghcr.io/datavisionzero/pacanido:0.4.4` so that Compose starts it with `docker compose up -d` instead of downloading it.

Run `sh scripts/package-arm64.sh` to export the ARM64 release image with Buildx. It uses a temporary builder and writes a separate archive and checksum. The full acceptance suite runs on Linux x86-64. ARM64 packaging checks the .NET runtime, FFprobe and first administrator creation.

Password screening runs locally. The embedded SHA-256 denylist contains entries at least 15 characters long from the [NCSC common breached password list distributed by SecLists](https://github.com/danielmiessler/SecLists/blob/master/Passwords/Common-Credentials/100k-most-used-passwords-NCSC.txt). Its coverage is limited to that corpus.
