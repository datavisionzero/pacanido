"""Check request validation, status codes and continuation rules shared by the list endpoints."""
import json
from urllib.error import HTTPError


def check(base, api, library, provider, viewer, video):
    media = "/api/media/libraries/" + library
    catalog = "/api/provider/libraries/" + library

    def rejected(path, token, status, code, method="GET", body=None):
        try:
            api(base, path, method, body, token)
        except HTTPError as error:
            detail = json.loads(error.read() or b"{}")
            assert error.code == status and detail.get("code") == code, (path, error.code, detail)
        else:
            raise AssertionError(path + " was accepted")

    # Invalid list parameters are rejected instead of being ignored or read as zero.
    for query, code in (("rating=abc", "invalid_filter"), ("reaction=meh", "invalid_filter"),
                        ("favorite=null", "invalid_filter"), ("limit=abc", "invalid_field")):
        rejected(media + "/videos?" + query, viewer, 400, code)
    rejected(media + "/playlists?offset=x", viewer, 400, "invalid_field")
    assert api(base, media + "/videos?rating=null&limit=1", token=viewer) is not None
    rejected(media + "/records/people?sort=playCount", viewer, 400, "invalid_sort")
    rejected(media + "/records/people?include=studioStats", viewer, 400, "invalid_include")
    rejected(media + "/records/studios?include=everything", viewer, 400, "invalid_include")
    rejected(catalog + "/records/studios?sort=playCount", provider, 400, "invalid_sort")
    assert api(base, media + "/records/people?sort=name", token=viewer) is not None

    # A missing playlist is not found rather than forbidden.
    rejected(media + "/playlists/00000000-0000-0000-0000-000000000000", viewer, 404, "unknown_playlist")

    for method, suffix in (("POST", ""), ("PATCH", "/" + video), ("DELETE", "/" + video)):
        try:
            api(base, catalog + "/videos" + suffix, method, {"title": "Changed"}, provider)
        except HTTPError as error:
            assert error.code in (404, 405), (method, error.code)
        else:
            raise AssertionError("A provider changed a video")

    # Snapshot pages continue from the last item and match the offset continuation.
    full = api(base, catalog + "/snapshot?limit=500", token=provider)
    assert full["nextAfter"] is None
    items, after = [], None
    while True:
        page = api(base, catalog + "/snapshot?limit=2&cursor=%d" % full["cursor"] + (f"&after={after}" if after else ""), token=provider)
        items += page["items"]
        # A page reached through after continues only through after.
        assert after is None or page["nextOffset"] is None
        after = page["nextAfter"]
        if after is None:
            break
    assert [(i["kind"], i["id"]) for i in items] == [(i["kind"], i["id"]) for i in full["items"]]
    rejected(catalog + "/snapshot?after=files/x&offset=2", provider, 400, "invalid_field")
    rejected(catalog + "/snapshot?after=broken", provider, 400, "invalid_field")
    print("List validation, status codes, read-only video access and snapshot continuation passed.")
