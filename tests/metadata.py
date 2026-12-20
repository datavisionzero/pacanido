"""Check that source records are visible to readers and feedback stays private."""
from urllib.error import HTTPError
from sample import api


def check(base, library, provider, viewer, video):
    catalog = "/api/provider/libraries/" + library
    media = "/api/media/libraries/" + library
    person, = api(base, catalog + "/records/people", token=provider)
    path = "/records/people/" + person["id"]
    details = api(base, catalog + path, token=provider)
    assert details["name"] == "Signal director"
    assert details["customBoolean1"] is False and details["customInteger1"] == 0
    assert api(base, media + path, token=viewer)["name"] == details["name"]
    movie = api(base, catalog + "/videos/" + video, token=provider)
    assert any(a["recordId"] == person["id"] and a["role"] == "Director" for a in movie["associations"])
    assert movie["generated"] is False and movie["matchConfidence"] == "exact"
    for endpoint, method in ((path, "PATCH"), (path, "DELETE"), ("/records/people", "POST"),
                             ("/videos/" + video + "/associations/" + person["id"], "PUT")):
        try:
            api(base, catalog + endpoint, method, {"name": "Changed"}, provider)
        except HTTPError as error:
            assert error.code in (404, 405), (endpoint, error.code)
        else:
            raise AssertionError(endpoint)
    assert api(base, catalog + path, token=provider) == details
    file = api(base, catalog + "/files", token=provider)[0]["id"]
    try:
        api(base, catalog + "/files/" + file + "/removal", "DELETE", token=provider)
    except HTTPError as error:
        assert error.code == 404
    else:
        raise AssertionError("A provider removed a file")


def check_studios(base, library, viewer, newcomer):
    media = f"/api/media/libraries/{library}"

    def page(query, token=viewer):
        return api(base, media + "/records/studios?" + query, token=token)

    studio, = page("sort=playCount&limit=1")
    assert studio["name"] == "Signal Studio" and "playCount" not in studio
    for user, plays in ((viewer, 1), (newcomer, 0)):
        stats, = page("sort=playCount&include=studioStats", user)
        assert (stats["playCount"], stats["videoCount"]) == (plays, 1)
    assert page("sort=videoCount&limit=1") == [studio]
    assert page("sort=name&offset=1&limit=1") == []

    feedback = media + f"/studios/{studio['id']}/feedback"
    assert api(base, feedback, token=viewer)["favorite"] is False
    for clear in (False, None):
        api(base, feedback, "PATCH", {"favorite": True}, viewer)
        assert api(base, feedback, token=viewer)["favorite"] is True
        assert [s["name"] for s in page("favorite=true")] == ["Signal Studio"]
        assert page("favorite=true", newcomer) == []
        api(base, feedback, "PATCH", {"favorite": clear}, viewer)
        assert page("favorite=true") == []

    for path, body, status in (
        (feedback, {"favorite": True, "watched": True}, 400),
        (feedback.replace("/studios/", "/people/"), {"favorite": True}, 404),
    ):
        try:
            api(base, path, "PATCH", body, viewer)
        except HTTPError as error:
            assert error.code == status
        else:
            raise AssertionError(f"Expected HTTP {status}")
    assert page("favorite=true") == []
