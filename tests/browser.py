"""Use two fresh Chromium contexts as separate viewer devices."""
import os
import re
from urllib.parse import parse_qs, urlparse
from playwright.sync_api import sync_playwright, expect

base=os.environ["PACANIDO_BASE_URL"]

def check_folders(page):
    # The sample library has no share, so it opens in its folders. Its files lie at the top level.
    folders = page.locator("#folders")
    section = page.locator('[data-page="folders"]')
    expect(section).to_have_attribute("aria-pressed", "true")
    expect(page.locator("#browse")).to_be_hidden()
    expect(folders.locator(".folder-path")).to_have_text("All folders")
    expect(folders.locator(".tile")).to_have_count(1)
    expect(folders.locator(".directory-status")).to_have_text("1 video shown")
    # A video that a source matched exactly carries no marker.
    expect(folders.locator(".match-marker")).to_have_count(0)
    # Supply a nested folder with a placeholder and a probable match to test the grouping and the markers.
    asked = []
    def nested(route):
        parent = parse_qs(urlparse(route.request.url).query, keep_blank_values=True).get("parent", [""])[0]
        items = [] if parent else [dict(path="Trailers", name="Trailers", videoCount=2, directVideoCount=2, hasSubdirectories=False)]
        route.fulfill(json=dict(path=parent, items=items))
    def marked(route):
        directory = parse_qs(urlparse(route.request.url).query, keep_blank_values=True)["directory"]
        asked.append(directory)
        row = route.fetch(url=re.sub(r"directory=[^&]*", "directory=", route.request.url)).json()[0]
        route.fulfill(json=[row] if directory == [""] else
                      [{**row, "generated": True, "matchConfidence": None}, {**row, "generated": False, "matchConfidence": "probable"}])
    page.route("**/directories?*", nested)
    page.route("**/videos?*", marked)
    # Choosing Folders again loads the top level.
    section.click()
    folder = folders.locator('[data-folder="Trailers"]')
    expect(folder).to_contain_text("2 videos")
    folder.click()
    expect(folders.locator(".folder-path")).to_have_text("All folders/Trailers")
    expect(folders.locator(".match-marker")).to_have_text(["Placeholder", "Probable match"])
    expect(folders.locator(".directory-status")).to_have_text("2 videos shown")
    assert asked[-1] == ["Trailers"], asked
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
    folders.get_by_role("navigation", name="Folder").get_by_role("button", name="All folders", exact=True).click()
    expect(folder).to_be_visible()
    expect(folders.locator(".tile")).to_have_count(1)
    assert asked[-1] == [""], asked
    page.unroute("**/directories?*")
    page.unroute("**/videos?*")
    # The chosen view is kept for the library, so later reloads stay in Discover.
    page.locator('[data-page="browse"]').click()
    expect(page.locator("#grid .tile")).to_have_count(1)
    expect(page.locator("#grid .match-marker")).to_have_count(0)

def check_resume_shelf(page):
    # The sample library has one video. Supply a full row to test resizing and See all.
    path = "**/continue-watching?*"
    rows = [dict(videoId=str(i), mediaFileId=str(i), title=f"Video {i}", positionMs=8000, durationMs=30000)
            for i in range(5)]
    page.route(path, lambda route: route.fulfill(json=rows))
    page.reload()
    items = page.locator("#resume-items")
    toggle = page.get_by_role("button", name="Continue watching", exact=True)
    more = page.locator("#see-all")
    for width, count in [(1280, 5), (375, 2), (768, 3)]:
        page.set_viewport_size({"width":width, "height":812})
        expect(items.locator(".tile")).to_have_count(count)
        assert items.evaluate("e => e.scrollWidth <= e.clientWidth && e.firstChild.offsetTop === e.lastChild.offsetTop")
        expect(more).to_be_visible(visible=count < len(rows))
    toggle.click()
    page.reload()
    expect(toggle).to_have_attribute("aria-expanded", "false")
    expect(items).to_be_hidden()
    expect(more).to_be_hidden()
    expect(page.locator("#grid .tile")).to_be_visible()
    toggle.press("Enter")
    more.click()
    expect(page.locator("#saved .tile")).to_have_count(len(rows))
    page.unroute(path)
    page.set_viewport_size({"width":1280, "height":720})
    page.reload()
    expect(page.locator("#resume-items .tile")).to_be_visible()
    expect(more).to_be_hidden()

def check_versions(page, tile):
    path = "**/videos/*/versions"
    def without_names(route):
        files = route.fetch().json()
        files[0]["versionLabel"] = None
        files[1]["versionLabel"] = "138fdb1a-0b66-4a64-a978-267761821445"
        route.fulfill(json=files)
    page.route(path, without_names)
    tile.click()
    expect(page.locator("#versions")).to_be_visible()
    options = page.locator("#versions option")
    expect(options).to_have_count(2)
    for i, label in enumerate(options.all_text_contents()):
        assert label.startswith(f"Version {i+1} · ") and "×" in label, label
    page.locator("#back").click()
    page.unroute(path)
    def single_version(route):
        files = route.fetch().json()
        route.fulfill(json=[file for file in files if "480 px" in file["versionLabel"]])
    page.route(path, single_version)
    tile.click()
    expect(page.locator("#watch-title")).to_be_visible()
    expect(page.locator(".version-bar")).to_be_hidden()
    expect(page.locator("video")).to_have_js_property("paused", False)
    expect(page.locator("#watch-match")).to_be_hidden()
    page.locator("#back").click()
    # The details say when a video is a placeholder or a probable match.
    detail = "**/videos/*"
    for fields, text in [(dict(generated=True, matchConfidence=None), "Placeholder made from the file name"),
                         (dict(generated=False, matchConfidence="probable"), "Probable match")]:
        page.route(detail, lambda route: route.fulfill(json={**route.fetch().json(), **fields}))
        tile.click()
        expect(page.locator("#watch-match")).to_contain_text(text)
        page.locator("#back").click()
        page.unroute(detail)
    page.unroute(path)

def check_controls(page):
    player = page.locator("media-controller")
    video = page.locator("video")
    expect(player.locator("media-control-bar #skip-forward")).to_be_visible()
    player.locator("media-play-button").click()
    expect(video).to_have_js_property("paused", True)
    video.evaluate("v => { v.currentTime = 1 }")
    expect(player.locator("#skip-forward")).to_have_js_property("mediaCurrentTime", 1)
    player.locator("#skip-forward").click()
    expect(video).to_have_js_property("currentTime", 16)
    expect(player.locator("#skip-back")).to_have_js_property("mediaCurrentTime", 16)
    player.locator("#skip-back").click()
    expect(video).to_have_js_property("currentTime", 11)
    player.locator("media-captions-menu-button").click()
    captions = player.locator("media-captions-menu")
    expect(captions).to_be_visible()
    captions.get_by_text("en", exact=True).click()
    expect(player.locator("media-captions-menu-button")).to_have_attribute("data-captions-enabled","true")
    video.press("f")
    page.wait_for_function("() => document.fullscreenElement === document.querySelector('media-controller')")
    expect(player.locator("#skip-forward")).to_be_visible()
    page.keyboard.press("j")
    expect(video).to_have_js_property("currentTime", 6)
    page.keyboard.press("f")
    page.wait_for_function("() => !document.fullscreenElement")
    player.locator("media-play-button").click()

with sync_playwright() as p:
    browser=p.chromium.launch()
    admin=browser.new_page()
    admin.on("pageerror",lambda error:print("Administration error",error,flush=True))
    admin.goto(base)
    admin.get_by_label("Username",exact=True).fill("operator")
    admin.get_by_label("Password",exact=True).fill(os.environ["PACANIDO_TEST_PASSWORD"])
    admin.get_by_role("button",name="Sign in",exact=True).click()
    admin.get_by_role("heading",name="Libraries",exact=True).wait_for()
    admin.get_by_role("link",name="Signals",exact=True).click()
    stat=lambda name: admin.locator(".stats > div").filter(has_text=name).locator("dd")
    expect(stat("Playable videos")).to_have_text("1",timeout=30000)
    expect(stat("Files assigned")).to_have_text("2 of 2")
    admin.close()
    errors=[]
    sessions=[]
    for device in range(2):
        context=browser.new_context()
        sessions.append(context)
        page=context.new_page()
        page.on("pageerror", lambda error: errors.append(str(error)))
        page.goto(base+"/player.html")
        page.get_by_label("Username",exact=True).fill(os.environ["PACANIDO_USERNAME"])
        page.get_by_label("Password",exact=True).fill(os.environ["PACANIDO_PASSWORD"])
        page.get_by_role("button",name="Sign in",exact=True).click()
        check_folders(page)
        if device==0:
            page.set_viewport_size({"width":375,"height":812})
            expect(page.locator('button[data-layout="list"]')).to_have_attribute("aria-pressed","true")
            expect(page.locator("#grid .card-secondary")).to_have_text("Signal Studio")
            expect(page.locator("#filters #card-field")).to_have_count(0)
            page.get_by_role("button", name="Profile", exact=True).click()
            page.get_by_role("button", name="Settings", exact=True).click()
            settings = page.get_by_role("dialog", name="Settings", exact=True)
            expect(settings.get_by_label("Below title")).to_have_value("studios")
            with page.expect_response(lambda r:r.url.endswith("/preferences") and r.request.method=="PUT" and r.status==204):
                settings.get_by_label("Below title").select_option("")
            expect(page.locator("#grid .card-secondary")).to_be_hidden()
            with page.expect_response(lambda r:r.url.endswith("/preferences") and r.request.method=="PUT" and r.status==204):
                settings.get_by_label("Below title").select_option("studios")
            settings.get_by_role("button", name="Close settings").click()
            expect(page.locator("#grid .card-secondary")).to_have_text("Signal Studio")
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
            page.locator('[data-page="studios"]').click()
            studio = page.get_by_role("button", name="Signal Studio 1 video 0 plays by you", exact=True)
            expect(studio.locator(".media-counts svg")).to_have_count(2)
            expect(studio.get_by_title("1 video")).to_be_visible()
            expect(studio.get_by_title("0 plays by you")).to_be_visible()
            studio.click()
            expect(page.locator("#scope strong")).to_have_text("Signal Studio")
            page.locator("#return-section").click()
            page.locator('[data-page="people"]').click()
            info=page.get_by_role("button",name="Details for Signal director")
            info.click()
            details=page.get_by_role("dialog",name="Signal director")
            expect(details).to_contain_text("@signal")
            expect(details).to_contain_text("1980")
            expect(details).to_contain_text("Creator of Signal study.")
            expect(details.get_by_role("link")).to_have_count(2)
            expect(details.get_by_role("link").last).to_have_attribute("href","https://social.example.org/signal")
            assert details.evaluate("d => d.scrollWidth <= d.clientWidth")
            page.keyboard.press("Escape")
            expect(info).to_be_focused()
            info.click()
            details.get_by_role("button",name="View videos").click()
            expect(page.locator("#scope strong")).to_have_text("Signal director")
            page.locator("#return-section").click()
            page.locator(".directory-favorite").first.click()
            expect(page.locator(".directory-favorite").first).to_have_attribute("aria-pressed","true")
            page.locator('[data-page="saved"]').click()
            page.locator('[data-section="people"]').click()
            page.locator(".saved-person").click()
            expect(page.locator("#grid .tile")).to_be_visible()
            page.locator('[data-page="browse"]').click()
            page.locator('#grid .card-more').click()
            page.locator('#quick-playlist').click()
            page.get_by_label("Playlist name").fill("Browser playlist")
            page.locator(".saved-dialog .primary").click()
            expect(page.locator(".saved-dialog")).to_have_count(0)
            page.locator('[data-page="saved"]').click()
            page.locator('[data-section="playlists"]').click()
            page.locator('.saved-playlist').click()
            expect(page.locator('.saved-play')).to_contain_text("Signal study")
            page.locator('[data-page="browse"]').click()
        else:
            expect(page.locator("#resume-shelf .tile").first).to_be_visible()
            check_resume_shelf(page)
        expect(page.locator("#grid .card-secondary")).to_have_text("Signal Studio")
        search=page.get_by_label("Search videos")
        search.fill("no matching title xyz")
        expect(page.locator("#results")).to_have_text("No matching videos.")
        page.get_by_role("button",name="Clear filters").click()
        tile=page.locator("#grid .tile").first
        expect(tile.locator("img")).to_be_visible()
        tile.click()
        favorite=page.get_by_role("button",name="Favorite",exact=True)
        if device==0:
            favorite.click()
            expect(page.locator("#watch-credits")).to_contain_text("Signal Studio")
            page.locator("#watch-playlist").click()
            expect(page.get_by_role("dialog", name="Add to playlist")).to_be_visible()
            page.keyboard.press("Escape")
            page.locator("#watch-dislike").click()
            expect(page.locator("#watch-dislike")).to_have_attribute("aria-pressed","true")
            page.locator("#watch-like").click()
            expect(page.locator("#watch-dislike")).to_have_attribute("aria-pressed","false")
            expect(page.locator("#watch-like")).to_have_attribute("aria-pressed","true")
            rating=page.get_by_role("group", name="Your rating")
            four=rating.get_by_role("button", name="4 stars")
            four.click()
            expect(rating.locator(".filled")).to_have_count(4)
            four.click()
            expect(rating.locator('[aria-pressed=true]')).to_have_count(0)
            rating.get_by_role("button", name="0 stars").click()
            expect(rating.get_by_role("button", name="0 stars")).to_have_attribute("aria-pressed","true")
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        else:
            expect(page.locator("#watch-rating [aria-pressed=true]")).to_have_accessible_name("0 stars")
            expect(page.locator("#watch-like")).to_have_attribute("aria-pressed","true")
        expect(favorite).to_have_attribute("aria-pressed","true")
        page.wait_for_function("() => document.querySelector('#versions').options.length === 2")
        page.locator("#versions").select_option(value=page.locator("#versions option").filter(has_text="480 px").get_attribute("value"))
        page.locator("#play").click()
        page.wait_for_function("() => !document.querySelector('video').paused && document.querySelector('video').currentTime>0")
        if device==0:
            check_controls(page)
            page.evaluate("document.querySelector('video').currentTime=8")
            page.wait_for_function("() => document.querySelector('video').currentTime>=8.25")
            with page.expect_response(lambda r:r.url.endswith("/progress") and r.request.method=="PUT" and r.status==204):
                page.evaluate("document.querySelector('video').pause()")
        else:
            assert page.locator("video").evaluate("v=>v.currentTime")>=8
            assert page.locator("video track").count()==1
            page.locator("#back").click()
            page.locator('[data-page="saved"]').click()
            page.locator('[data-section="history"]').click()
            expect(page.locator("#saved .tile").first).to_contain_text("Last played")
            page.locator('#profile-button').click()
            page.locator('#open-settings').click()
            page.locator('#blur-previews').check()
            page.locator('#seek-forward').select_option('10')
            page.keyboard.press('Escape')
            expect(page.locator("#skip-forward")).to_have_attribute("seekoffset", "10")
            expect(page.locator("#skip-forward svg[slot=icon] text")).to_have_text("10")
            expect(page.locator('#saved .thumb img').first).to_have_css('filter', 'blur(20px)')
            page.locator('[data-page="browse"]').click()
            check_versions(page, tile)
    assert not errors, errors
    browser.close()
print("Chromium administration login, folder view, match markers, Direct Play and cross-device version resume passed.")
