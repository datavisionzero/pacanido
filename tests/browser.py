"""Use two fresh Chromium contexts as separate viewer devices."""
import os
from playwright.sync_api import sync_playwright, expect

base=os.environ["PACANIDO_BASE_URL"]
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
    sessions=[]
    for device in range(2):
        context=browser.new_context()
        sessions.append(context)
        page=context.new_page()
        page.goto(base+"/player.html")
        page.get_by_label("Username",exact=True).fill(os.environ["PACANIDO_USERNAME"])
        page.get_by_label("Password",exact=True).fill(os.environ["PACANIDO_PASSWORD"])
        page.get_by_role("button",name="Sign in",exact=True).click()
        if device==0:
            page.set_viewport_size({"width":375,"height":812})
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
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
    browser.close()
print("Chromium administration login, Direct Play and cross-device version resume passed.")
