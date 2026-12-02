"""Check a public demo's TLS, viewer login, artwork, seeking and subtitle delivery.

Uses only the demo credentials published by /api/discovery. Does not change media
or viewer preferences. No credentials, stream tickets or response bodies are logged.
"""
import argparse
import json
from urllib.error import HTTPError
from urllib.parse import urljoin, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def check(base, check_http):
    parsed = urlsplit(base)
    assert parsed.scheme == "https" and parsed.hostname
    assert parsed.path in ("", "/") and not parsed.query and not parsed.fragment
    assert not parsed.username and not parsed.password
    base = base.rstrip("/")
    http = build_opener(NoRedirect())  # Default system trust; no insecure TLS override.
    http.addheaders = [("User-Agent", "Pacanido-HTTPS-Smoke/1.0")]
    token = None

    def request(path, method="GET", body=None, headers=None):
        url = urljoin(base + "/", path)
        assert urlsplit(url).scheme == "https", "Server supplied an insecure URL"
        h = dict(headers or {})
        if token and urlsplit(url).netloc == parsed.netloc and path.startswith("/api/"):
            h["Authorization"] = "Bearer " + token
        if body is not None:
            h["Content-Type"] = "application/json"
        try:
            return http.open(Request(url, method=method, headers=h,
                                     data=json.dumps(body).encode() if body is not None else None), timeout=20)
        except HTTPError as error:
            category = urlsplit(url).path.split("/")[1]
            raise RuntimeError(f"{method} /{category}/… returned {error.code}; URL/body omitted") from None

    def api(path, method="GET", body=None):
        with request(path, method, body) as response:
            raw = response.read()
            return json.loads(raw) if raw else None

    demo = api("/api/discovery")["demo"]
    token = api("/api/login", "POST", {k: demo[k] for k in ("username", "password")})["token"]
    try:
        library = api("/api/media/libraries")[0]["id"]
        root = "/api/media/libraries/" + library
        videos = api(root + "/videos")
        video = next(v for v in videos if v.get("coverImageId") and v.get("availableVersions", 0) > 0)
        with request(root + "/previews/" + video["coverImageId"]) as response:
            assert response.status == 200 and response.read(1024)
        files = captions = 0
        for item in videos:
            if item.get("availableVersions", 0) == 0:
                continue
            for version in api(root + "/videos/" + item["id"] + "/versions"):
                ticket = api(root + "/files/" + version["id"] + "/play", "POST")
                with request(ticket["url"], headers={"Range": "bytes=5-19"}) as response:
                    assert response.status == 206 and len(response.read()) == 15
                files += 1
                for subtitle in ticket.get("subtitles", []):
                    if subtitle.get("url"):
                        with request(subtitle["url"]) as response:
                            assert response.status == 200 and response.read(1024)
                        captions += 1
            if captions:
                break
        assert files > 0 and captions > 0, "Demo needs playable media and subtitles"
        with request("/") as response:
            if check_http:
                assert "max-age=" in response.headers.get("Strict-Transport-Security", "")
        print(f"Trusted HTTPS login, artwork, {files} ranged streams and {captions} subtitles passed.")
    finally:
        api("/api/logout", "POST")

    if check_http:
        plain = "http://" + parsed.netloc
        for method, path in [("POST", "/api/login"), ("GET", "/api/discovery"),
                             ("POST", "/admin/login"), ("GET", "/streams/not-a-ticket"),
                             ("GET", "/subtitle-streams/not-a-ticket")]:
            try:
                # Intentionally send no credentials, cookies or real stream ticket over HTTP.
                http.open(Request(plain + path, method=method), timeout=10).close()
            except HTTPError as error:
                assert error.code == 400, f"Unexpected HTTP response for {path}: {error.code}"
            else:
                raise AssertionError("Plain HTTP endpoint was accepted")
        print("HSTS and rejection of plaintext login/API/media requests passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin")
    parser.add_argument("--check-http", action="store_true", help="Require the demo Caddy transport policy")
    args = parser.parse_args()
    try:
        check(args.origin, args.check_http)
    except HTTPError as error:
        raise SystemExit(f"HTTPS smoke failed with HTTP status {error.code}; response URL/body omitted.")
