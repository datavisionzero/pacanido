"""The library catalog in the admin console: browsing, reading, creating and editing metadata, from the companion shell runner."""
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


def api(path, method="GET", data=None, etag=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    if etag is not None:
        headers["If-Match"] = f'"{etag}"'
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
trip = api(root + "/videos", "POST", {"fields": {"title": "The Big Trip"}, "locked": False,
                                       "files": [{"id": by_name["Trips/The.Big.Trip.2019.1080p.mp4"], "versionLabel": "1080p"}],
                                       "associations": [{"kind": "tags", "name": "Holiday"}]})["id"]

with sync_playwright() as playwright:
    browser = playwright.chromium.launch()
    page = like_current_chrome(browser.new_page(viewport={"width": 1440, "height": 1000}))
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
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

    # Videos and files without a video have separate lists.
    expect(page.locator(".video-table tbody tr")).to_have_count(1)
    expect(page.locator(".file-results-heading")).to_contain_text("1 video")
    expect(page.locator(".video-table tbody tr").first).to_contain_text("Holiday")
    page.get_by_role("link", name="Without video").click()
    expect(page.locator(".entry")).to_have_count(3)
    assert page.url.endswith("/unassigned"), page.url
    page.screenshot(path=str(artifacts / "catalog-list-desktop.png"), full_page=True)

    # Reading a file, then creating a video from it on its own page.
    page.get_by_role("link", name="Lake.Weekend.2021.720p.mp4").click()
    expect(page.get_by_role("heading", name="Lake.Weekend.2021.720p.mp4")).to_be_visible()
    page.get_by_role("link", name="Create video").click()
    title = page.get_by_label("Title")
    expect(title).to_have_value("Lake Weekend (2021)")
    expect(page.get_by_label("Label for Lake.Weekend.2021.720p.mp4")).to_have_value("720p")
    title.fill("Weekend at the lake")
    page.get_by_role("combobox", name="Tags").fill("Holi")
    expect(page.get_by_role("option", name="Holiday")).to_be_visible()
    page.keyboard.press("ArrowDown")
    page.keyboard.press("Enter")
    page.get_by_role("combobox", name="Tags").fill("Summer")
    expect(page.get_by_role("option", name="Add new “Summer”")).to_be_visible()
    page.keyboard.press("Enter")
    page.get_by_role("combobox", name="Add to Participants").fill("Kim")
    page.keyboard.press("Enter")
    page.get_by_label("Quality").select_option(label="Good")
    page.screenshot(path=str(artifacts / "catalog-create-desktop.png"), full_page=True)
    page.get_by_role("button", name="Create video", exact=True).click()
    expect(page.get_by_text("Video created.")).to_be_visible()
    expect(page.get_by_role("heading", name="Weekend at the lake")).to_be_visible()
    expect(page.locator(".detail")).to_contain_text("Participants")
    created = page.url.split("/video/")[1]
    video = api(root + "/videos/" + created)
    assert video["owner"] is None and video["locked"], video
    assert video["fields"]["customInteger1"] == 2, video["fields"]
    assert sorted(a["name"] for a in video["associations"]) == ["Holiday", "Kim", "Summer"], video["associations"]
    assert len(api(root + "/records/tags?q=holiday")["items"]) == 1, "The existing tag was duplicated"

    # Editing is a separate page; leaving with unsaved changes asks first.
    page.goto(base + "/#catalog/" + library + "/video/" + trip)
    expect(page.get_by_role("heading", name="The Big Trip")).to_be_visible()
    expect(page.get_by_label("Title")).to_have_count(0)
    page.get_by_role("link", name="Edit metadata").click()
    page.get_by_label("Description").fill("Three weeks in the Alps.")
    expect(page.get_by_text("Unsaved changes")).to_be_visible()
    main_menu.click()
    main.get_by_role("button", name="Catalog").click()
    expect(catalog.get_by_role("link", name="Videos")).to_have_attribute("aria-current", "location")
    expect(page.get_by_label("Description")).to_have_value("Three weeks in the Alps.")
    page.once("dialog", lambda dialog: dialog.dismiss())
    page.locator(".meta-editor > a.back").click()
    expect(page.get_by_label("Description")).to_have_value("Three weeks in the Alps.")

    # Someone else saves meanwhile: the form reports the conflict instead of overwriting it.
    current = api(root + "/videos/" + trip)
    api(root + "/videos/" + trip, "PUT", {"fields": {"title": "The Big Trip", "recordedOn": "2019-07-01"}, "locked": False,
                                         "associations": [{"recordId": a["recordId"]} for a in current["associations"]]}, current["revision"])
    page.get_by_role("button", name="Remove Holiday").click()
    page.get_by_role("button", name="Save changes").click()
    expect(page.get_by_text("The video changed while you were editing.")).to_be_visible()
    page.get_by_role("button", name="Save mine anyway").click()
    expect(page.get_by_text("Changes saved. The video is locked.")).to_be_visible()
    expect(page.locator(".detail")).to_contain_text("Three weeks in the Alps.")
    page.screenshot(path=str(artifacts / "catalog-video-desktop.png"), full_page=True)
    video = api(root + "/videos/" + trip)
    assert video["locked"] and video["owner"] is None and video["associations"] == [], video
    assert video["fields"].get("recordedOn") is None, "The form overwrites the whole video when saved anyway"

    # A field error from the server lands on the field.
    page.get_by_role("link", name="Edit metadata").click()
    page.get_by_label("Title").fill("   ")
    page.get_by_role("button", name="Save changes").click()
    expect(page.locator(".field.invalid")).to_have_count(1)
    page.get_by_role("button", name="Cancel").click()
    page.get_by_role("button", name="Discard changes").click()
    expect(page.get_by_role("link", name="Edit metadata")).to_be_visible()

    # Several videos change at once: select them, add a new studio and lock them.
    page.goto(base + "/#catalog/" + library)
    expect(page.locator(".video-table tbody tr")).to_have_count(2)
    page.get_by_label("Select all videos on this page").check()
    expect(page.get_by_role("region", name="Selection")).to_contain_text("2 videos selected")
    page.get_by_role("button", name="Edit metadata").click()
    page.get_by_role("radiogroup", name="Studios").get_by_role("radio", name="Add", exact=True).check()
    page.get_by_role("combobox", name="Studios to add").fill("Lakeside Films")
    expect(page.get_by_role("option", name="Add new “Lakeside Films”")).to_be_visible()
    page.keyboard.press("Enter")
    page.get_by_role("button", name="Apply to 2 videos").click()
    expect(page.get_by_text("2 videos changed.")).to_be_visible()
    expect(page.locator(".video-table tbody tr").first).to_contain_text("Lakeside Films")
    for id in [trip, created]:
        video = api(root + "/videos/" + id)
        assert video["locked"] and "Lakeside Films" in [a["name"] for a in video["associations"]], video
    page.get_by_label("Missing").select_option(label="No studio")
    expect(page.locator(".file-empty")).to_contain_text("Nothing matches these filters")

    filtered = page.url
    main_menu.click()
    expect(catalog).to_have_count(0)
    expect(page).to_have_url(filtered)
    main.get_by_role("link", name="Libraries").click()
    main.get_by_role("link", name="Catalog").click()
    expect(page).to_have_url(filtered)
    expect(page.get_by_label("Missing")).to_have_value("studios")

    # Duplicate records are merged from their list.
    for name in ["Hiking", "Hikes"]:
        api(root + "/records/tags", "POST", {"name": name})
    page.goto(base + "/#catalog/" + library + "/tags?q=hik")
    expect(page.locator(".record-table tbody tr")).to_have_count(2)
    page.get_by_label("Select all tags on this page").check()
    page.get_by_role("button", name="Merge").click()
    page.get_by_role("dialog").get_by_text("Hiking", exact=True).click()
    page.get_by_role("button", name="Keep Hiking").click()
    expect(page.get_by_text("1 tag merged into Hiking.")).to_be_visible()
    expect(page.locator(".record-table tbody tr")).to_have_count(1)

    # Shared records have their own read and edit pages.
    page.goto(base + "/#catalog/" + library + "/people")
    page.get_by_role("link", name="Kim").click()
    expect(page.locator(".detail")).to_contain_text("Weekend at the lake")
    page.get_by_role("link", name="Edit", exact=True).click()
    page.get_by_label("Handle").fill("kim")
    page.get_by_role("button", name="Save changes").click()
    expect(page.get_by_text("Changes saved.")).to_be_visible()
    expect(page.locator(".detail")).to_contain_text("@kim")

    page.set_viewport_size({"width": 375, "height": 812})
    page.goto(base + "/#catalog/" + library)
    expect(page.locator(".video-table tbody tr").first).to_be_visible()
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), "Mobile catalog overflows"
    page.screenshot(path=str(artifacts / "catalog-list-mobile.png"), full_page=True)
    menu = page.get_by_role("button", name="Menu", exact=True)
    expect(catalog).to_be_hidden()
    menu.click()
    catalog.get_by_role("link", name="People").click()
    expect(menu).to_have_attribute("aria-expanded", "false")
    expect(page.get_by_role("link", name="Kim")).to_be_visible()
    page.goto(base + "/#catalog/" + library + "/video/" + trip + "/edit")
    expect(page.get_by_label("Title")).to_be_visible()
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), "Mobile editor overflows"
    assert not errors, errors
    browser.close()
api("/api/logout", "POST")
print("Catalog browsing, file and video pages, creating and editing videos, conflicts, unsaved-change guard and records passed.")
