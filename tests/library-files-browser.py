"""Exercise the file UI and real cleanup in a disposable server from the companion shell runner."""
import json
import os
import re
import time
import urllib.request
from pathlib import Path
from playwright.sync_api import sync_playwright, expect
from current_chrome import like_current_chrome

base = os.environ["PACANIDO_BASE_URL"]
password = os.environ["PACANIDO_TEST_PASSWORD"]
token = None


def api(path, method="GET", data=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    request = urllib.request.Request(base + path, method=method, headers=headers,
                                     data=None if data is None else json.dumps(data).encode())
    with urllib.request.urlopen(request, timeout=30) as response:
        body = response.read()
        return json.loads(body) if body else None


def wait_for(get, predicate, description, timeout=180):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        value = get()
        if predicate(value):
            return value
        time.sleep(1)
    raise AssertionError(description)


token = api("/api/login", "POST", {"username": "operator", "password": password})["token"]
library = api("/admin/libraries", "POST", {"name": "Field recordings", "folders": ["/media"]})["id"]
root = "/admin/libraries/" + library
# Without a source the file name source gives every file a placeholder video.
files = wait_for(lambda: api(root + "/files?limit=100"),
                 lambda result: result["total"] == 52 and result["summary"]["hashed"] == 52 and all(item["videoId"] for item in result["items"]),
                 "The sample library did not finish analysis, hashing and matching")
print("Initial scan, hashes and placeholder videos ready.", flush=True)
folder = files["folders"][0]["id"]
# Preserve the folder identity while changing its root, just like narrowing a NAS library.
api(root + "/folders/" + folder, "PUT", {"path": "/media/current", "exclude": []})
wait_for(lambda: api(root + "/files?limit=100"),
         lambda result: result["summary"]["missing"] == 52 and result["summary"]["available"] == 52,
         "The changed folder did not retain the old paths as missing")
# Ensure the confirmation scan is later than the missing timestamp.
time.sleep(1)
api(root + "/scan", "POST")
wait_for(lambda: api(root + "/files?status=available&limit=100"),
         lambda result: all(item["analysisStatus"] == "ready" and item["oshash"] and item["videoId"] and item["generated"] for item in result["items"]),
         "The current paths did not finish analysis and matching")
# The old paths belong to placeholder videos that have no file left. The cleanup counts such a video under
# videos and removes it with its file rows and viewer data. Only a missing file without a video counts under eligible.
plan = wait_for(lambda: api(root + "/cleanup"),
                lambda result: result["blocked"] == 0 and result["protected"] == 0 and result["videos"] > 0,
                "Cleanup did not confirm the obsolete paths and their videos")
videos_before = api(root + "/catalog?filter=videos&limit=1")["total"]


def removal(entries, videos):
    parts = [f"{n} {one if n == 1 else many}" for n, one, many in [(entries, "entry", "entries"), (videos, "video", "videos")] if n]
    return "Remove " + " and ".join(parts)

print("Changed-root fixture ready for browser checks.", flush=True)
artifacts = Path(os.environ.get("PACANIDO_BROWSER_ARTIFACTS", "/artifacts"))
artifacts.mkdir(parents=True, exist_ok=True)
with sync_playwright() as playwright:
    browser = playwright.chromium.launch()
    page = like_current_chrome(browser.new_page(viewport={"width": 1440, "height": 1000}))
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    page.goto(base)
    page.get_by_label("Username").fill("operator")
    page.get_by_label("Password", exact=True).fill(password)
    page.get_by_role("button", name="Sign in", exact=True).click()
    page.get_by_role("link", name="Field recordings", exact=True).click()
    page.get_by_role("link", name="Catalog", exact=True).click()
    page.get_by_role("link", name="All files", exact=True).click()
    expect(page.get_by_role("heading", name="Every file, in one place")).to_be_visible()
    expect(page.locator(".file-results-heading")).to_contain_text("104 files")
    expect(page.locator(".file-table tbody tr")).to_have_count(50)
    page.get_by_role("button", name="Next", exact=True).click()
    expect(page.locator(".file-pagination")).to_contain_text("51–100 of 104")
    page.get_by_role("button", name="Previous", exact=True).click()
    expect(page.locator(".file-pagination")).to_contain_text("1–50 of 104")

    page.get_by_label("Search files", exact=True).fill("Signal 01")
    expect(page.locator(".file-results-heading")).to_contain_text("2 files")
    page.get_by_role("combobox", name="Status", exact=True).select_option("available")
    expect(page.locator(".file-table tbody tr")).to_have_count(1)
    expect(page.locator(".file-table tbody tr")).to_contain_text("Placeholder")
    file_button = page.get_by_role("button", name="Inspect Trailers/Signal 01.webm", exact=True)
    file_button.click()
    dialog = page.get_by_role("dialog", name="File details")
    expect(dialog).to_be_visible()
    # The drawer only reads: it names the video and its owner and leads to the answers of the sources.
    expect(dialog).to_contain_text("Has a video")
    expect(dialog.locator(".file-badges")).to_contain_text("Placeholder")
    expect(dialog).to_contain_text("Folder and file names")
    expect(dialog.get_by_role("link", name="Show source answers")).to_have_attribute("href", re.compile(r"^#catalog/[^/]+/file/[^/]+$"))
    for name in ["Lock video", "Unlock video", "Release this version"]:
        expect(dialog.get_by_role("button", name=name)).to_have_count(0)
    expect(dialog).to_contain_text("OSHash")
    expect(dialog).to_contain_text("/media/current/Trailers/Signal 01.webm")
    with page.expect_response(lambda response: "/content" in response.url and response.status in [200, 206]):
        dialog.get_by_role("button", name="Preview file", exact=False).click()
    expect(dialog.locator("video")).to_be_visible()
    page.wait_for_function("() => document.querySelector('dialog video').readyState >= 2")
    page.screenshot(path=str(artifacts / "library-file-detail-desktop.png"), full_page=True)
    page.keyboard.press("Escape")
    expect(file_button).to_be_focused()

    page.get_by_label("Search files", exact=True).fill("does-not-exist")
    expect(page.get_by_role("heading", name="No files match these filters")).to_be_visible()
    page.get_by_role("button", name="Clear filters", exact=True).click()
    expect(page.locator(".file-results-heading")).to_contain_text("104 files")
    page.screenshot(path=str(artifacts / "library-files-desktop.png"))
    page.set_viewport_size({"width": 375, "height": 812})
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), "Mobile page overflows"
    page.screenshot(path=str(artifacts / "library-files-mobile.png"))

    cleanup_button = page.get_by_role("button", name="Clean up missing files", exact=True)
    cleanup_button.click()
    cleanup = page.get_by_role("dialog", name="Clean up missing files")
    counts = cleanup.locator(".cleanup-counts > div")
    expect(counts.filter(has_text="Ready to remove").locator("dd")).to_have_text(str(plan["eligible"]))
    expect(counts.filter(has_text="Videos without a file").locator("dd")).to_have_text(str(plan["videos"]))
    remove = cleanup.get_by_role("button", name=removal(plan["eligible"], plan["videos"]), exact=True)
    expect(remove).to_be_disabled()
    expect(cleanup).to_contain_text("Files on your NAS are never deleted")
    # The dialog says what goes with a video that has no file left.
    expect(cleanup).to_contain_text("favorites, ratings, playlist entries and history")
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), "Mobile cleanup overflows"
    page.screenshot(path=str(artifacts / "library-cleanup-mobile.png"), full_page=True)
    # Cancel must leave every entry intact and restore keyboard focus.
    cleanup.get_by_role("button", name="Cancel", exact=True).click()
    expect(cleanup_button).to_be_focused()
    assert api(root + "/files")["total"] == 104
    cleanup_button.click()
    cleanup.get_by_role("checkbox").check()
    remove.click()
    expect(cleanup).not_to_be_visible()
    expect(page.get_by_text("without a file").first).to_contain_text("NAS files were unchanged")
    expect(page.locator(".file-results-heading")).to_contain_text("52 files")
    result = api(root + "/files?limit=100")
    assert result["total"] == 52 and result["summary"]["missing"] == 0
    # The videos without a file went with their file rows; every remaining file still has its video.
    assert api(root + "/catalog?filter=videos&limit=1")["total"] == videos_before - plan["videos"]
    assert all(item["videoId"] for item in result["items"])
    assert all(item["available"] and item["oshash"] for item in result["items"])
    cleanup_button.click()
    expect(cleanup).to_contain_text("There are no entries ready to remove")
    expect(cleanup.get_by_role("checkbox")).to_have_count(0)
    cleanup.get_by_role("button", name="Close", exact=True).click()
    # Browser session and bearer token are independent; revoke the fixture token too.
    assert not errors, errors
    browser.close()
api("/api/logout", "POST")
print("File browsing, pagination, search, file preview, match markers, responsive drawers and confirmed cleanup of files and videos without a file passed.")
