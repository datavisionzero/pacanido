"""The library catalog in the admin console: browsing and reading videos, files, source answers and records, from the companion shell runner."""
import json
import re
import os
import time
import urllib.request
from pathlib import Path
from urllib.error import HTTPError
from playwright.sync_api import sync_playwright, expect
from current_chrome import like_current_chrome

base = os.environ["PACANIDO_BASE_URL"]
password = os.environ["PACANIDO_TEST_PASSWORD"]
artifacts = Path(os.environ.get("PACANIDO_BROWSER_ARTIFACTS", "/artifacts"))
artifacts.mkdir(parents=True, exist_ok=True)
token = None


def api(path, method="GET", data=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    request = urllib.request.Request(base + path, method=method, headers=headers, data=None if data is None else json.dumps(data).encode())
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            body = response.read()
            return json.loads(body) if body else None
    except HTTPError as error:
        raise AssertionError(f"{method} {path} returned {error.code}: {error.read()[:300]!r}")


def wait_for(get, predicate, description, timeout=180):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        value = get()
        if predicate(value):
            return value
        time.sleep(1)
    raise AssertionError(description)


token = api("/api/login", "POST", {"username": "operator", "password": password})["token"]
api("/admin/profiles", "POST", {"id": "org.example.home", "name": "Home videos", "definition": {
    "labels": {"videos.customInteger1": "Quality", "credits.Actor": "Participants"},
    "codes": {"videos.customInteger1": {"1": {"meaning": "Poor"}, "2": {"meaning": "Good"}}}}})
library = api("/admin/libraries", "POST", {"name": "Home", "folders": ["/media"], "profileId": "org.example.home"})["id"]
root = "/admin/libraries/" + library
files = wait_for(lambda: api(root + "/files?limit=100"), lambda r: r["total"] == 4 and all(i["analysisStatus"] == "ready" for i in r["items"]),
                 "The fixture was not scanned and analyzed")["items"]
by_name = {item["relativePath"]: item["id"] for item in files}
# No source is connected, so the file name source gives every file a placeholder video.
videos = wait_for(lambda: api(root + "/catalog?filter=videos&limit=100"), lambda r: r["total"] == 4 and all(v["generated"] for v in r["items"]),
                  "The files did not get their placeholder videos")["items"]
by_title = {video["title"]: video for video in videos}
assert "Lake Weekend (2021)" in by_title and "The Big Trip (2019)" in by_title, sorted(by_title)
lake, trip = by_title["Lake Weekend (2021)"], by_title["The Big Trip (2019)"]
lake_file = by_name["Loose/Lake.Weekend.2021.720p.mp4"]
assert [version["id"] for version in lake["versions"]] == [lake_file], lake["versions"]
profile = api(root + "/videos/" + lake["id"])["profile"]

with sync_playwright() as playwright:
    browser = playwright.chromium.launch()
    page = like_current_chrome(browser.new_page(viewport={"width": 1440, "height": 1000}))
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    # The catalog only reads: any other request to the catalog routes of the library fails the test.
    writes = []
    page.on("request", lambda request: writes.append(request.method + " " + request.url)
            if request.method != "GET" and re.search(r"/admin/libraries/[^/]+/(catalog|videos|files|records)", request.url) else None)
    page.goto(base)
    page.get_by_label("Username").fill("operator")
    page.get_by_label("Password", exact=True).fill(password)
    page.get_by_role("button", name="Sign in", exact=True).click()
    # The catalog is its own page in the main navigation; the old library tab address leads there.
    page.goto(base + "/#libraries/" + library + "/catalog")
    expect(page).to_have_url(re.compile("#catalog/" + library + "$"))
    catalog = page.get_by_role("navigation", name="Catalog lists")
    main_menu = page.get_by_role("button", name="Main menu", exact=True)
    main = page.get_by_role("navigation", name="Main navigation")
    expect(main).to_have_count(0)
    expect(catalog.get_by_role("link", name="Videos")).to_have_attribute("aria-current", "page")
    expect(catalog.get_by_role("link", name="Suggestions")).to_have_count(0)

    # Every file has a video. Placeholders are marked and counted, and the list has nothing to select or change.
    rows = page.locator(".video-table tbody tr")
    expect(rows).to_have_count(4)
    expect(page.locator(".file-results-heading")).to_contain_text("4 videos")
    lake_row = rows.filter(has_text="Lake Weekend (2021)")
    expect(lake_row).to_contain_text("Placeholder")
    expect(lake_row).to_contain_text("Folder and file names")
    filters = page.get_by_role("group", name="Show")
    expect(filters.get_by_role("button", name=re.compile("^Placeholders"))).to_contain_text("4")
    expect(filters.get_by_role("button", name=re.compile("^Probable matches"))).to_contain_text("0")
    expect(filters.get_by_role("button", name=re.compile("^Locked"))).to_have_count(0)
    expect(page.locator(".catalog input[type=checkbox]")).to_have_count(0)
    page.screenshot(path=str(artifacts / "catalog-list-desktop.png"), full_page=True)
    filters.get_by_role("button", name=re.compile("^Probable matches")).click()
    expect(page).to_have_url(re.compile(r"filter=probable"))
    expect(page.locator(".file-empty")).to_contain_text("Nothing matches these filters")
    page.get_by_role("button", name="Clear filters", exact=True).click()
    expect(rows).to_have_count(4)
    filters.get_by_role("button", name=re.compile("^Placeholders")).click()
    expect(filters.get_by_role("button", name=re.compile("^Placeholders"))).to_have_attribute("aria-pressed", "true")
    expect(rows).to_have_count(4)
    catalog.get_by_role("link", name="Without video").click()
    assert page.url.endswith("/unassigned"), page.url
    expect(page.locator(".file-empty")).to_contain_text("Every file belongs to a video")

    # A video is read, not edited: its owner, why it is a placeholder and what each source answered for its file.
    catalog.get_by_role("link", name="Videos").click()
    page.get_by_role("link", name=re.compile("Lake Weekend")).click()
    expect(page).to_have_url(re.compile("/video/" + lake["id"] + "$"))
    expect(page.get_by_role("heading", name="Lake Weekend (2021)")).to_be_visible()
    detail = page.locator(".detail")
    expect(detail).to_contain_text("Owner: Folder and file names")
    expect(detail).to_contain_text("Placeholder")
    expect(detail).to_contain_text("no source has recognized this file yet")
    expect(detail).to_contain_text("1 playable version")
    # The labels of the library's profile name its fields and credit roles.
    expect(detail).to_contain_text("Participants")
    expect(detail).to_contain_text("Quality")
    answers = detail.locator(".version-matches")
    expect(answers).to_contain_text("Folder and file names")
    expect(answers).to_contain_text("Matched")
    expect(detail.locator("input, select, textarea")).to_have_count(0)
    for name in ["Edit metadata", "Lock", "Delete video", "Hand over", "Release version"]:
        expect(detail.get_by_role("link", name=name)).to_have_count(0)
        expect(detail.get_by_role("button", name=name)).to_have_count(0)
    page.screenshot(path=str(artifacts / "catalog-video-desktop.png"), full_page=True)
    # The former edit address shows the same page.
    page.goto(base + "/#catalog/" + library + "/video/" + trip["id"] + "/edit")
    expect(page.get_by_role("heading", name="The Big Trip (2019)")).to_be_visible()
    expect(page.get_by_label("Title")).to_have_count(0)
    main_menu.click()
    main.get_by_role("button", name="Catalog").click()
    expect(catalog.get_by_role("link", name="Videos")).to_have_attribute("aria-current", "location")

    # A file has its own page with its video, its hash and the answer of every source.
    page.goto(base + "/#catalog/" + library + "/file/" + lake_file)
    expect(page.get_by_role("heading", name="Lake.Weekend.2021.720p.mp4")).to_be_visible()
    detail = page.locator(".detail")
    expect(detail).to_contain_text("Version of a video")
    expect(detail.get_by_role("link", name="Lake Weekend (2021)")).to_have_attribute("href", re.compile("/video/" + lake["id"] + "$"))
    expect(detail.locator(".version-matches")).to_contain_text("Matched")
    expect(detail).to_contain_text("OSHash")
    for name in ["Create video", "Add to existing video"]:
        expect(detail.get_by_role("link", name=name)).to_have_count(0)
        expect(detail.get_by_role("button", name=name)).to_have_count(0)
    expect(detail.locator("input, select, textarea")).to_have_count(0)

    # Filters stay in the address and return with the Catalog menu item.
    page.goto(base + "/#catalog/" + library)
    expect(rows).to_have_count(4)
    page.get_by_label("Missing").select_option(label="No studio")
    expect(page).to_have_url(re.compile(r"missing=studios"))
    expect(rows).to_have_count(4)
    page.get_by_label("Search").fill("weekend")
    expect(rows).to_have_count(1)
    expect(page.locator(".file-results-heading")).to_contain_text("1 video matching “weekend”")
    expect(page).to_have_url(re.compile(r"q=weekend"))
    filtered = page.url
    main_menu.click()
    expect(catalog).to_have_count(0)
    expect(page).to_have_url(filtered)
    main.get_by_role("link", name="Libraries").click()
    main.get_by_role("link", name="Catalog").click()
    expect(page).to_have_url(filtered)
    expect(page.get_by_label("Missing")).to_have_value("studios")

    # Shared records come with the metadata of a source. Without one their lists are empty and offer nothing to add.
    page.goto(base + "/#catalog/" + library + "/tags")
    expect(page.locator(".file-empty")).to_contain_text("No tags yet")
    expect(page.locator(".file-empty")).to_contain_text("Sources add them with their metadata.")
    expect(page.get_by_role("link", name=re.compile("^New"))).to_have_count(0)
    expect(page.get_by_role("button", name=re.compile("^(New|Merge|Delete)"))).to_have_count(0)

    # A record's page is read-only as well. The fixture has no source, so the console gets a person from here.
    person = {"id": "p1", "name": "Kim", "handle": "kim", "alternativeNames": ["Kimmy"], "videoCount": 1, "relatedName": None}
    page.route(re.compile(r"/admin/libraries/[^/]+/records/people\?"), lambda route: route.fulfill(
        json={"items": [person], "total": 1, "offset": 0, "limit": 50, "profile": profile}))
    page.route(re.compile(r"/admin/libraries/[^/]+/records/people/p1$"), lambda route: route.fulfill(
        json={"record": {key: person[key] for key in ["id", "name", "handle", "alternativeNames"]}, "videoCount": 1,
              "credits": [{"role": "Actor", "count": 1}], "parent": None, "owner": None, "children": [], "studios": [], "profile": profile}))
    page.route(re.compile(r"/admin/libraries/[^/]+/catalog\?record=p1"), lambda route: route.fulfill(
        json={"items": [lake], "total": 1, "offset": 0, "limit": 12, "summary": {}, "folders": [], "owners": [], "record": None, "profile": profile}))
    page.goto(base + "/#catalog/" + library + "/people")
    expect(page.locator(".record-table tbody tr")).to_have_count(1)
    expect(page.locator(".record-table input[type=checkbox]")).to_have_count(0)
    page.get_by_role("link", name=re.compile("Kim")).click()
    expect(page.get_by_role("heading", name="Kim", exact=True)).to_be_visible()
    detail = page.locator(".detail")
    expect(detail).to_contain_text("@kim")
    expect(detail).to_contain_text("Participants · 1")
    expect(detail).to_contain_text("Lake Weekend (2021)")
    expect(detail.locator("input, select, textarea")).to_have_count(0)
    for name in ["Edit", "Delete"]:
        expect(detail.get_by_role("link", name=name, exact=True)).to_have_count(0)
        expect(detail.get_by_role("button", name=name, exact=True)).to_have_count(0)

    page.set_viewport_size({"width": 375, "height": 812})
    page.goto(base + "/#catalog/" + library)
    expect(rows.first).to_be_visible()
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), "Mobile catalog overflows"
    page.screenshot(path=str(artifacts / "catalog-list-mobile.png"), full_page=True)
    menu = page.get_by_role("button", name="Menu", exact=True)
    expect(catalog).to_be_hidden()
    menu.click()
    catalog.get_by_role("link", name="People").click()
    expect(menu).to_have_attribute("aria-expanded", "false")
    expect(page.get_by_role("link", name=re.compile("Kim"))).to_be_visible()
    page.goto(base + "/#catalog/" + library + "/video/" + trip["id"])
    expect(page.get_by_role("heading", name="The Big Trip (2019)")).to_be_visible()
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), "Mobile video page overflows"
    assert not writes, writes
    assert not errors, errors
    browser.close()
api("/api/logout", "POST")
print("Catalog lists and filters, placeholder videos, read-only video, file and record pages, source answers and the mobile layout passed.")
