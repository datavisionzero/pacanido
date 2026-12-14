# HTTPS at home

The Android touch app requires HTTPS with a certificate trusted by Android. Use a
DNS name with a publicly trusted certificate, even when the server is accessible
only inside your home network. Never disable certificate validation.

## Docker and Cloudflare DNS

This example supports a domain whose authoritative DNS is hosted by Cloudflare.
It uses DNS-01 validation: Let's Encrypt checks a temporary public DNS TXT record,
not an inbound connection to your server. No router port forwarding is required.
The server needs outbound HTTPS and DNS for issuance and automatic renewal.

1. Assign your Docker host a stable LAN address, for example `192.168.178.50`.
   In your router's local DNS, Pi-hole or AdGuard Home, make
   `media.example.com` resolve to that address. The phone must use that resolver;
   Android Private DNS can bypass it. If necessary add a DNS-rebinding exception
   for this exact hostname. Access the app using the hostname, not the IP address.
   You do not need a public A/AAAA record for this LAN-only service.
2. Create a Cloudflare API token scoped to **only the relevant zone**, with
   `Zone / DNS / Edit` and `Zone / Zone / Read`. This credential belongs on the
   server, never in the Android app. Public certificate-transparency logs will
   expose the certificate hostname; choose a name that contains no personal data.
3. From the repository root (or developer kit), prepare the configuration:

   ```sh
   cp deploy/caddy/https.env.example .env.https
   mkdir -p .secrets
   chmod 700 .secrets
   # Save the API token with your editor in .secrets/cloudflare_api_token.
   chmod 600 .secrets/cloudflare_api_token
   ```

   Edit `.env.https`: set the hostname (without scheme or path), the host's LAN IP,
   contact email and media directory. These files are excluded from Git, and the
   token is mounted as a Compose secret. Do not paste it into commands or logs.
4. On an existing installation, back up the data volume as described in the main
   README, then stop the existing Compose service. Keep the **same directory and
   Compose project name** so the `data` volume is reused. Do not use `down -v`.
5. Start this **standalone** Compose file. Do not merge it with `compose.yaml`:
   merging would retain the old published HTTP port.

   ```sh
   docker compose --env-file .env.https -f compose.https.yaml config --quiet
   docker compose --env-file .env.https -f compose.https.yaml up --build -d
   docker compose --env-file .env.https -f compose.https.yaml logs --tail=80 caddy
   ```

   Caddy is built with a pinned Cloudflare DNS module. It persists certificates
   and ACME state in `caddy_data` and `caddy_config`. Only HTTPS port 443 is bound
   to the configured LAN IP. Pacanido's HTTP port is reachable only inside the
   Compose network on the same host. Leave router forwarding and UPnP mappings
   for this service disabled.
6. For a fresh installation, create the administrator interactively:

   ```sh
   docker compose --env-file .env.https -f compose.https.yaml exec pacanido dotnet Pacanido.dll create-admin operator
   ```

   Visit `https://media.example.com`, configure libraries and a viewer, and enter
   that same HTTPS origin in Android. Verify the certificate without `curl -k`:

   ```sh
   curl --fail https://media.example.com/api/discovery
   docker compose --env-file .env.https -f compose.https.yaml ps
   ```

   Also play a video, seek, enable subtitles, and reopen the saved session from
   the phone. Certificate issuance can take a few minutes. The setup will not
   issue a publicly trusted certificate for `localhost`, `.local` or a private IP.

Cloudflare is the supported example, not a Pacanido dependency. For another DNS
provider, use its Caddy DNS module and appropriately scoped credentials. Existing
HTTPS reverse proxies can be used without this stack.

## Tailscale alternative

This route needs no personally registered domain. Install Tailscale on the Docker
host and the phone, join both to your tailnet, and enable MagicDNS and HTTPS
certificates in Tailscale. Keep the default `compose.yaml` binding to
`127.0.0.1:8080`; use Tailscale on the **host** for this recipe.

1. Find the host's full `machine.tailnet-name.ts.net` DNS name in Tailscale.
2. Persist `PACANIDO_BASE_URL=https://machine.tailnet-name.ts.net` in the Compose
   environment and recreate the service with `docker compose up -d`.
3. Run `tailscale serve --bg http://127.0.0.1:8080` and follow any HTTPS-enablement
   instructions. Check `tailscale serve status`.
4. With Tailscale connected on Android, use the full HTTPS `.ts.net` origin in
   Pacanido. The service stays inside the tailnet; do not enable Tailscale Funnel.

This introduces a Tailscale account and an additional app on each client. The
service is reachable only by tailnet members permitted by your access rules.

## Rollback

Before changing an existing deployment, save its Compose and proxy configuration
and back up the data volume. To undo the LAN setup, stop it with the same project
name and `-f compose.https.yaml`, restore the earlier configuration and start that
configuration. Retain the data and Caddy volumes. The plain HTTP setup of
`compose.yaml` serves browsers and Android TV on the LAN; it does not restore access from the
HTTPS-only Android app. Restore a working TLS proxy before reconnecting clients.

## Public demonstration instance

`demo.pacanido.com.caddy` is the site fragment for the existing Caddy host. Its
upstream is `pacanido-demo:8080` on that host's Docker network. Set the server's
`PACANIDO_BASE_URL` to `https://demo.pacanido.com` and publish no backend port.
Set `PACANIDO_TRUSTED_PROXIES` to the address or Docker network of that Caddy
host, so that sign-in throttling applies per visitor and not to all of them at once.
The HTTPS response carries HSTS. Plain HTTP API/admin/stream requests and all HTTP
mutations return 400 without reaching the backend; browser GET/HEAD navigation
outside those routes redirects to HTTPS. Clients must start with HTTPS: a server
rejection cannot protect credentials that a faulty client has already sent over
HTTP.

Before replacing the fragment, copy the existing file to a directory outside the
imported `sites/*.caddy` glob. Validate the full candidate configuration in the
running Caddy container, then reload it. On failure restore the previous file,
validate and reload. This change does not require restarting Pacanido or touching
its database. A rollback of HSTS does not clear a browser's already cached policy;
retain valid HTTPS during rollback.

References: [Let's Encrypt DNS-01](https://letsencrypt.org/docs/challenge-types/#dns-01-challenge),
[Caddy Cloudflare module](https://github.com/caddy-dns/cloudflare),
[Tailscale Serve](https://tailscale.com/docs/reference/tailscale-cli/serve).

## Verification and demo deployment — 2026-12-02

The pinned Caddy image built successfully; the Cloudflare module and both Caddy
templates passed validation. `compose.https.yaml` passed Compose configuration
validation. Issuing a new DNS-01 certificate requires the operator's real domain
and token and was not exercised with the example values.

The public demo site was updated by SSH on host `caddy`, with the complete shared
Caddy configuration validated before a graceful reload. The backup is at
`/srv/caddy/.rollback/pacanido-https-20261202T141603Z/pacanido-demo.caddy`.
All other site fragments retained their checksums. The existing Pacanido container,
database and media were retained; its base URL was already HTTPS and it had no
published backend port.

```sh
python3 tests/https-demo.py https://demo.pacanido.com --check-http
```

This check passed from both the developer machine and the Caddy host: trusted TLS,
demo login/logout, artwork, nine video byte-range reads, one external subtitle,
HSTS, and HTTP rejection for login, discovery, admin login, video and subtitle
streams. It uses only publicly advertised demo credentials, revokes its session
and does not change library data or playback progress. Android also passed its
live HTTPS transport smoke against this instance.
