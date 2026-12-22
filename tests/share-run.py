"""First loop with a disposable share: placeholders, a publication through the Contribution API,
a scheduled index update or a manual remote recheck, and the adopted records in the media API and the web player.
Started by tests/share-run.sh inside the network of the two containers."""
import json
import os
import secrets
import time
from http.cookiejar import CookieJar
from urllib.error import HTTPError
from urllib.request import HTTPCookieProcessor, Request, build_opener

from playwright.sync_api import expect, sync_playwright

share = os.environ["METASHARE_BASE_URL"]
server = os.environ["PACANIDO_BASE_URL"]
password = os.environ["PACANIDO_TEST_PASSWORD"]
web = build_opener(HTTPCookieProcessor(CookieJar()))
plain = build_opener()
hashes = {entry["oshash"]: file for file, entry in json.load(open("/samples/manifest.json")).items() if "oshash" in entry}


def call(opener, url, method="GET", body=None, headers=None, expect_status=None):
    request = Request(url, method=method, data=None if body is None else json.dumps(body).encode(),
                      headers={"Content-Type": "application/json", **(headers or {})})
    try:
        with opener.open(request, timeout=30) as response:
            status, text = response.status, response.read()
    except HTTPError as error:
        status, text = error.code, error.read()
    assert status in expect_status if expect_status else status < 300, f"{method} {url} returned {status}: {text[:400]!r}"
    return json.loads(text) if text else None


def wait(check, message, seconds=180):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if value := check():
            return value
        time.sleep(1)
    raise AssertionError("Timed out: " + message)


# The share: its first administrator, one key for the server and one for the publishing client.
login = {"username": "operator", "password": secrets.token_urlsafe(24)}
call(web, share + "/api/web/setup", "POST", {"setupCode": os.environ["METASHARE_SETUP_CODE"], "shareName": "Disposable",
                                              "administrator": login})
csrf = {"X-Metashare-CSRF": call(web, share + "/api/web/session", "POST", login)["csrfToken"]}


def key(name, permissions):
    return call(web, share + "/api/web/account/api-keys", "POST", {"name": name, "permissions": permissions}, csrf)["secret"]


reader = key("Server", ["read", "confirm"])
publisher = {"Authorization": "Bearer " + key("Publisher", ["read", "contribute"])}

# The server: a library over the two sample files, bound to the share.
token = call(plain, server + "/api/login", "POST", {"username": "operator", "password": password})["token"]
admin = lambda path, method="GET", body=None, status=None: call(
    plain, server + path, method, body, {"Authorization": "Bearer " + token}, status)
state = admin("/admin/status")
library = admin("/admin/libraries", "POST", {"name": "Shared", "folders": [state["mediaRoot"]]})["id"]
admin(f"/admin/libraries/{library}/grants/user/{state['users'][0]['id']}", "PUT", {"enabled": True})
media = f"/api/media/libraries/{library}"


def videos():
    return {v["title"]: v for v in admin(media + "/videos")}


# Without a source every file becomes a playable placeholder named after its file.
placeholders = wait(lambda: len(found := videos()) == 2 and found, "two placeholders")
assert set(placeholders) == {"signal-320", "signal-480"}, placeholders
assert all(v["generated"] for v in placeholders.values())
ids = {v["id"] for v in placeholders.values()}
for video in placeholders.values():
    assert admin(f"{media}/videos/{video['id']}")["generated"]
    assert len(admin(f"{media}/videos/{video['id']}/versions")) == 1

source = admin("/admin/metadata-sources", "POST", {"endpoint": share + "/api/", "name": "Disposable", "apiKey": reader,
                                                   "libraries": []})["id"]
binding = {"sourceId": source, "endpoint": share + "/api/"}
# A completed scan or a generated preview can advance the catalog during a review.
# Re-read and validate the test library and destination before confirming a new preview.
for _ in range(3):
    preview = admin(f"/admin/libraries/{library}/metashare/preview", "POST", binding)
    review = preview["review"]
    mode = review["matchMode"]
    assert review["enablesMatching"] and mode in ("remote", "index"), review
    assert review["sourceId"] == source and review["endpoint"] == binding["endpoint"]
    assert review["impact"]["videos"] == 2 and review["impact"]["linked"] == 0
    assert review["observations"] == {"enabled": False}
    if mode == "index":
        assert review["indexIntervalMinutes"] == 15
    bound = admin(f"/admin/libraries/{library}/metashare", "PUT", {**binding, "confirmation": preview["confirmation"]},
                  status=(200, 412))
    if bound.get("code") != "stale_review":
        break
else:
    raise AssertionError("The binding review did not stabilize")
assert bound["bound"] and bound["ready"], bound
reports = f"/admin/libraries/{library}/references/{source}/match-observations"
assert not admin(reports)["enabled"]


# The share knows neither hash yet, so both stay placeholders.
grant = lambda: next(p for p in admin(f"/admin/libraries/{library}/metadata-sources")["sources"] if p["id"] == source)
wait(lambda: grant()["unmatched"] == 2, "both hashes looked up without a match")
assert all(v["generated"] for v in videos().values())

# A client publishes both files as one video each, with a shared studio and person.
items = [{"ref": "studio", "type": "studio", "action": "create", "document": {"name": "Harbor Pictures"}},
         {"ref": "person", "type": "person", "action": "create", "document": {"name": "Rowan Example"}}]
titles = {"signal-320.mp4": "Signal study", "signal-480.webm": "Signal study, wide"}
for oshash, file in hashes.items():
    items.append({"ref": "video-" + oshash, "type": "video", "action": "create", "versions": [{"oshash": oshash}],
                  "document": {"title": titles[file], "studioIds": ["studio"],
                               "credits": [{"personId": "person", "role": "Actor"}]}})
published = call(plain, share + "/api/contributions/v1/proposals", "POST", {"items": items},
                 {**publisher, "Idempotency-Key": secrets.token_hex(16)})
assert published["outcome"] == "published", published

# Only Remote lookup needs a manual recheck. An index must pick up the change on its own.
if mode == "remote":
    admin(f"/admin/metadata-sources/{source}/recheck", "POST", {})
adopted = wait(lambda: set(found := videos()) == set(titles.values()) and found,
               "the published titles", seconds=930 if mode == "index" else 180)
assert {v["id"] for v in adopted.values()} == ids, "A match keeps the placeholder's video"
assert not any(v["generated"] for v in adopted.values())


def complete():
    details = [admin(f"{media}/videos/{video}") for video in ids]
    people = admin(f"{media}/records/people")
    studios = admin(f"{media}/records/studios")
    if len(people) != 1 or len(studios) != 1:
        return False
    assert (people[0]["name"], studios[0]["name"]) == ("Rowan Example", "Harbor Pictures")
    return all(not d["generated"] and d["matchConfidence"] == "exact" and
               {a["recordId"] for a in d["associations"]} == {people[0]["id"], studios[0]["id"]} for d in details)


wait(complete, "studio and person on both videos")
status = admin(f"/admin/libraries/{library}/metashare")
assert status["ready"] and {s["state"]: s["count"] for s in status["states"]} == {"current": 4}, status

# Only an explicit opt-in in the binding preview should send observations.
problems = []
with sync_playwright() as p:
    browser = p.chromium.launch()
    page = browser.new_page()
    page.on("pageerror", lambda e: problems.append(str(e)))
    button = lambda name: page.get_by_role("button", name=name, exact=True)
    page.goto(server + f"/#libraries/{library}/general")
    page.get_by_label("Username", exact=True).fill("operator")
    page.get_by_label("Password", exact=True).fill(password)
    button("Sign in").click()
    option = page.get_by_role("checkbox", name="Send match observations to " + binding["endpoint"])
    button("Preview the binding again").click()
    expect(option).not_to_be_checked()
    option.check()
    button("Cancel").click()
    assert not admin(reports)["enabled"]
    button("Preview the binding again").click()
    expect(option).not_to_be_checked()
    option.check()
    button("Confirm binding").click()
    expect(button("Turn off observations")).to_be_visible(timeout=15000)
    # The member who published these files cannot count as another member.
    reported = wait(lambda: (result := admin(reports))["lastAt"] and not result["pending"] and result,
                    "observations for both files")
    assert reported["enabled"] and reported["results"] == {"own_match": 2}, reported
    button("Turn off observations").click()
    expect(button("Enable observations…")).to_be_visible()
    assert not admin(reports)["enabled"]

    # The web player shows what the media API returns.
    page = browser.new_page()
    page.on("pageerror", lambda e: problems.append(str(e)))
    page.goto(server + "/player.html")
    page.get_by_label("Username", exact=True).fill("operator")
    page.get_by_label("Password", exact=True).fill(password)
    page.get_by_role("button", name="Sign in", exact=True).click()
    expect(page.locator("#library")).to_be_visible()
    for title in titles.values():
        expect(page.get_by_text(title, exact=True).first).to_be_visible()
    browser.close()
assert not problems, problems

# On a single-member share the publisher is also the only reviewer. Use the share's
# direct moderation to remove one incorrect version, as its administrator would.
hash320 = next(h for h, name in hashes.items() if name == "signal-320.mp4")
remote = published["recordIds"]["video-" + hash320]
batch = share + "/api/contributions/v1/records/batch"
record, = call(plain, batch, "POST", {"items": [remote]}, {**publisher, "Prefer": "include-read-proof"})["items"]
version, = record["versions"]
assert record["status"] == "published" and version["oshash"] == hash320
original = adopted[titles["signal-320.mp4"]]["id"]
admin(f"{media}/videos/{original}/feedback", "PATCH", {"favorite": True, "rating": 4})
removed = call(web, share + f"/api/web/moderation/videos/{remote}/versions/{version['id']}/remove",
               "POST", {"reason": "The sample file belongs to a different video.", "expectArchival": True}, csrf)
assert removed["archivedVideoIds"] == [remote], removed
# Only a reader with a previous proof can distinguish archival on the change feed.
unavailable, = call(plain, batch, "POST", {"items": [remote]}, publisher)["items"]
assert unavailable == {"id": remote, "status": "missing"}, unavailable
if "readProof" in record:
    proof = {field: record[field] for field in ("id", "revision", "changeToken", "readProof")}
    archived, = call(plain, share + "/api/contributions/v1/records/changes", "POST", {"items": [proof]}, publisher)["items"]
    assert archived == {"id": remote, "status": "archived"}, archived
if mode == "index":
    returned = wait(lambda: (v := videos().get("signal-320")) and v["generated"] and v,
                    "withdrawal from the next index update", seconds=930)
    assert returned["matchConfidence"] is None
    feedback = admin(f"{media}/videos/{returned['id']}/feedback")
    assert feedback["favorite"] and feedback["rating"] == 4, feedback
    assert set(videos()) == {"signal-320", titles["signal-480.webm"]}
else:
    # Without a new index publication, the server has no authority to release a file.
    assert videos()[titles["signal-320.mp4"]]["id"] == original
print(f"Disposable share run passed ({mode}, two matches, observations, web player and share correction).")
