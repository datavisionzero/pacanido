"""Check the read-only export and the absence of public import and staging."""
from urllib.error import HTTPError


def check(base, library, token, api, video):
    root = "/api/provider/libraries/" + library
    export = api(base, root + "/videos/" + video + "/export", token=token)
    assert export["people"][0]["name"] == "Signal director" and export["credits"][0]["role"] == "Director"
    assert len(export["previewImages"]) == 1
    assert {v["versionLabel"] for v in export["versions"]} == {"320 px", "480 px"}
    for path in ("/imports", "/staged"):
        try:
            api(base, root + path, "POST", {}, token)
        except HTTPError as error:
            assert error.code == 404, (path, error.code)
        else:
            raise AssertionError(path)
