"""Use two fresh Chromium contexts as separate viewer devices."""
import os
from playwright.sync_api import sync_playwright, expect

base=os.environ["PACANIDO_BASE_URL"]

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
        if device==0:
            page.set_viewport_size({"width":375,"height":812})
            expect(page.locator('button[data-layout="list"]')).to_have_attribute("aria-pressed","true")
            expect(page.locator("#grid .card-secondary")).to_be_hidden()
            with page.expect_response(lambda r:r.url.endswith("/preferences") and r.request.method=="PUT" and r.status==204):
                page.locator("#card-field").select_option("studios")
            expect(page.locator("#grid .card-secondary")).to_have_text("Signal Studio")
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
            page.locator('[data-page="studios"]').click()
            expect(page.locator(".directory-item").filter(has_text="Signal Studio")).to_contain_text("1 video")
            page.locator(".directory-link").filter(has_text="Signal Studio").click()
            expect(page.locator("#scope strong")).to_have_text("Signal Studio")
            page.locator("#return-section").click()
            page.locator('[data-page="people"]').click()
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
            page.locator("#watch-like").click()
            expect(page.locator("#watch-like")).to_have_attribute("aria-pressed","true")
            page.locator("#watch-rating").select_option("0")
            expect(page.locator("#watch-rating")).to_be_enabled()
        else:
            expect(page.locator("#watch-rating")).to_have_value("0")
            expect(page.locator("#watch-like")).to_have_attribute("aria-pressed","true")
        expect(favorite).to_have_attribute("aria-pressed","true")
        page.wait_for_function("() => document.querySelector('#versions').options.length === 2")
        page.locator("#versions").select_option(value=page.locator("#versions option").filter(has_text="480 px").get_attribute("value"))
        page.get_by_role("button",name="Play",exact=True).click()
        page.wait_for_function("() => !document.querySelector('video').paused && document.querySelector('video').currentTime>0")
        if device==0:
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
            expect(page.locator('#saved .thumb img').first).to_have_css('filter', 'blur(20px)')
    assert not errors, errors
    browser.close()
print("Chromium administration login, Direct Play and cross-device version resume passed.")
