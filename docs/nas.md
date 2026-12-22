# Install Pacanido on a NAS

Pacanido runs on any NAS with a Docker or Compose container manager and an x86-64 or ARM64 CPU. Every guide below uses the repository's [`compose.yaml`](../compose.yaml), except Unraid, which has its own templates. Menu names follow the vendors' current interfaces and may differ slightly between versions. The steps are not yet verified on every vendor's hardware. Please report differences as an issue.

## Before you start

You need three values. The guides use them in the same places.

| Value | What it is | Where it goes in `compose.yaml` |
| --- | --- | --- |
| User and group | The numeric user ID (UID) and group ID (GID) of a NAS user that can read your videos, usually the owner of the share. Run `id <name>` over SSH to find them. | Replace the `user:` line, for example with `user: "1026:100"`. |
| Media folder | The folder with your videos, as the NAS shell shows it. | Replace `./samples/library` in the media line. Keep `:/media:ro`. |
| Data folder (recommended) | An empty folder on a local disk of the NAS for the database and images. Create it first and make the user above its owner. Docker creates a missing folder as root, which the server cannot write. | Replace `data` in the line ending with `:/data`. |

If you skip the data folder, the data stays in a Docker volume. That works too, but it is not part of the NAS's usual folder backups.

If port 8080 is taken on the NAS, change `8080` in the `x-http-port` line at the top. The server and the LAN announcement for Android TV both use that value.

`PACANIDO_SETUP_CODE` stays empty unless you want a code for the first administrator. See [After the installation](#after-the-installation).

## Synology DSM (Container Manager)

1. Install **Container Manager** from the Package Center.
2. In **File Station**, create the data folder, for example `docker/pacanido` on `volume1`. In its **Properties → Permission**, give the user from above read and write access.
3. Over SSH, run `id <name>` for the user. The first user created on DSM usually has UID 1026 and GID 100 (`users`).
4. In Container Manager open **Project → Create**. Choose a name and a project folder, and select **Create docker-compose.yml** as the source.
5. Paste `compose.yaml` and change the user, media and data lines, for example:
   ```yaml
       user: "1026:100"
       ...
         - /volume1/docker/pacanido:/data
         - /volume1/video:/media:ro
   ```
6. Finish the wizard. Container Manager downloads the image and starts both services.

## QNAP QTS and QuTS hero (Container Station 3)

1. Install **Container Station** from the App Center.
2. Create the data folder in **File Station**, for example `/share/Container/pacanido`, and give the user read and write access.
3. QTS serves its own web interface on port 8080. Change the `x-http-port` line, for example to `"8090"`.
4. In Container Station open **Applications → Create**, enter a name and paste `compose.yaml`.
5. Change the user, media and data lines. Shares are under `/share`, for example `/share/Multimedia:/media:ro`.
6. Select **Create**.

## UGREEN NAS (UGOS Pro, Docker app)

1. Install the **Docker** app from the App Center.
2. Create the data folder in **Files**, for example `docker/pacanido`, and give the user read and write access.
3. Find the user's UID and GID with `id <name>` over SSH (enable SSH under **Control Panel → Terminal**).
4. In the Docker app open **Project → Create**, enter a name and paste `compose.yaml`.
5. Change the user, media and data lines to the paths the NAS shell shows, for example `/volume1/docker/pacanido` and `/volume1/Video`.
6. Deploy the project.

## TrueNAS SCALE 24.10 or later

1. Create a dataset for the data, for example `tank/apps/pacanido`. Under **Edit Permissions**, make the `apps` user (UID 568) and group (GID 568) its owner, or a user of your choice.
2. Give the same user read access to the dataset with your videos.
3. Open **Apps → Discover Apps**, then the three-dot menu, and select **Install via YAML**.
4. Paste `compose.yaml` and change the lines, for example:
   ```yaml
       user: "568:568"
       ...
         - /mnt/tank/apps/pacanido:/data
         - /mnt/tank/media/video:/media:ro
   ```
5. Save. TrueNAS starts the server and the discovery service.

## Portainer

Portainer works the same on any Docker host, including NAS devices.

1. Open **Stacks → Add stack** and choose **Web editor**.
2. Paste `compose.yaml` unchanged.
3. Under **Environment variables**, set `PUID`, `PGID`, `PACANIDO_MEDIA_SOURCE` and, recommended, `PACANIDO_DATA_SOURCE`. Set `PACANIDO_HTTP_PORT` for another port.
4. Select **Deploy the stack**.

## Unraid

Unraid uses one template per container. Until Pacanido is listed in Community Applications, add this repository as a template source:

1. Open **Docker**, select **Add Container** and add `https://github.com/datavisionzero/pacanido` under **Template repositories**. Save.
2. In a terminal, create the data folder for the default user `nobody:users` (99:100):
   ```sh
   mkdir -p /mnt/user/appdata/pacanido && chown 99:100 /mnt/user/appdata/pacanido
   ```
3. Select **Add Container** again and pick the **pacanido** template. Set the media folder and apply.
4. For Android TV discovery, also add **pacanido-discovery**. It runs in the host network and needs no settings while the server uses port 8080.

The templates are [`deploy/unraid/pacanido.xml`](../deploy/unraid/pacanido.xml) and [`deploy/unraid/pacanido-discovery.xml`](../deploy/unraid/pacanido-discovery.xml).

## After the installation

1. Within 30 minutes of the start, open `http://<NAS address>:8080` (or your port) and create the administrator. Until then, whoever opens the page first can do this. With `PACANIDO_SETUP_CODE` set, the page asks for that code instead and does not time out. After 30 minutes without a code, restart the container to open the setup again.
2. Add a library with the folder `/media` or a subfolder.
3. Open **System → Processing** to check that the data folder is writable and the media folder is readable.

If the server does not start, its log names the user and group it runs as and the folder it cannot write. See [Files and permissions on a NAS](../README.md#files-and-permissions-on-a-nas).

## Image tags

| Tag | Points at |
| --- | --- |
| `0.6.0` and other exact versions | That release only. `compose.yaml` uses an exact version, so updates are deliberate. |
| `0.6` | The latest stable 0.6.x release. Both current Unraid templates follow this line. |
| `0.5` | Stays on the earlier 0.5.x series. |
| `0.4` | Stays on the earlier 0.4.x series. |
| `0.3` | Stays on the earlier 0.3.x series. |
| `0.2` | Stays on the earlier 0.2.x series. |
| `0.1` | Stays on the earlier 0.1.x series. |
| `latest` | The latest stable server release. It can move to a new minor series. |
| `next` | The most recently published prerelease. It can be older than the stable version. |

Before upgrading from an earlier Unraid template, [back up the stopped volume and review the changes](../README.md#updates-and-compatibility). Set the **Repository** tag to `:0.6` on both containers to follow the new series.

A server cannot open a newer database schema. Back up the stopped data folder or volume before an update. Automatic updaters such as Watchtower move between versions without that backup.
