"""Player keeps its session across a reload and returns to sign-in once the server ends it.
Also fails on any Content-Security-Policy violation or page error in the player and recovery pages."""
import json
import os
from urllib.request import Request, urlopen
from playwright.sync_api import sync_playwright, expect

base = os.environ["PACANIDO_BASE_URL"]
password = os.environ["PACANIDO_TEST_PASSWORD"]

def api(path, method="GET", body=None, token=None):
    headers = {"Content-Type": "application/json"}
    if token: headers["Authorization"] = "Bearer " + token
    with urlopen(Request(base + path, method=method, headers=headers, data=None if body is None else json.dumps(body).encode())) as r:
        data = r.read()
        return json.loads(data) if data else None

problems = []
with sync_playwright() as p:
    browser = p.chromium.launch()
    context = browser.new_context()
    page = context.new_page()
    page.on("pageerror", lambda e: problems.append("pageerror: " + str(e)))
    page.on("console", lambda m: problems.append("console: " + m.text) if m.type == "error" and "Content Security Policy" in m.text else None)

    page.goto(base + "/player.html")
    page.get_by_label("Username", exact=True).fill("operator")
    page.get_by_label("Password", exact=True).fill(password)
    page.get_by_role("button", name="Sign in", exact=True).click()
    expect(page.locator("#library")).to_be_visible()
    profile = page.get_by_role("button", name="Profile")
    switch = page.locator("#libraries")
    expect(switch).to_be_disabled()
    expect(page.locator("#logout")).to_be_hidden()
    profile.click()
    expect(page.locator("#profile-name")).to_have_text("operator")
    expect(page.get_by_role("link", name="Administration")).to_have_attribute("href", "/#libraries")
    page.keyboard.press("Escape")
    expect(profile).to_be_focused()
    expect(page.locator("#profile-panel")).to_be_hidden()

    # A full picker, including an unbroken name that must fit on a narrow phone.
    admin = api("/api/login", "POST", {"username": "operator", "password": password})["token"]
    state = api("/admin/status", token=admin)
    user = state["users"][0]["id"]
    long_name = "Z" * 50
    for name in [f"Library {i:02}" for i in range(1, 12)] + [long_name]:
        library = api("/admin/libraries", "POST", {"name": name, "folders": [state["mediaRoot"]]}, admin)["id"]
        api(f"/admin/libraries/{library}/grants/user/{user}", "PUT", {"enabled": True}, admin)
    page.reload()
    expect(page.locator("#library")).to_be_visible()
    expect(switch).to_have_text("Library 01")
    # A library without a share opens in its folders. Discover is one click away and is kept for the library.
    expect(page.locator('[data-page="folders"]')).to_have_attribute("aria-pressed", "true")
    expect(page.locator("#folders .folder-path")).to_have_text("All folders")
    page.locator('[data-page="browse"]').click()
    search = page.get_by_role("searchbox")
    search.fill("keep on cancel")
    switch.click()
    dialog = page.get_by_role("dialog", name="Switch library")
    choices = dialog.locator("#library-choices button")
    expect(choices).to_have_count(12)
    expect(choices.first).to_be_focused()
    expect(choices.first).to_have_accessible_name("Library 01, 0 videos")
    assert choices.first.bounding_box()["y"] == choices.nth(1).bounding_box()["y"]
    page.keyboard.press("Escape")
    expect(switch).to_be_focused()
    expect(search).to_have_value("keep on cancel")
    page.set_viewport_size({"width": 375, "height": 640})
    switch.click()
    expect(choices).to_have_count(12)
    assert dialog.evaluate("d => d.scrollWidth <= d.clientWidth")
    assert choices.evaluate_all("buttons => buttons.every(b => b.scrollHeight <= b.clientHeight)")
    assert choices.first.bounding_box()["y"] < choices.nth(1).bounding_box()["y"]
    choices.last.click()
    expect(dialog).to_be_hidden()
    expect(switch).to_have_text(long_name)
    expect(page.locator('#filters input[type="search"]')).to_have_value("")
    # The other library has no choice yet and opens in its folders, also on a narrow phone.
    expect(page.locator('[data-page="folders"]')).to_have_attribute("aria-pressed", "true")
    expect(page.locator("#folders .folder-path")).to_be_visible()
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
    switch.click()
    expect(choices.last).to_have_attribute("aria-current", "true")
    expect(choices.last).to_be_in_viewport()
    choices.last.click()
    page.set_viewport_size({"width": 1280, "height": 720})
    print("library switcher fits twelve libraries and preserves filters on cancel")
    profile.click()
    expect(page.locator("#profile-name")).to_have_text("operator")
    print("stays signed in after reload")

    # Phone pairing loads its code-split bundle on demand, within the content policy.
    pairing = page.locator("#phone-pairing")
    pairing.get_by_role("button", name="Connect a phone").click()
    if "127.0.0.1" in base or "localhost" in base:
        expect(pairing.get_by_role("status")).to_contain_text("LAN address")
    else:
        expect(pairing.get_by_role("img", name="One-time phone sign-in code")).to_be_visible()
        with page.expect_response(lambda r: r.request.method == "DELETE" and r.url.endswith("/api/device/phone-code")):
            pairing.get_by_role("button", name="Hide code").click()
        expect(pairing.get_by_role("button", name="Connect a phone")).to_be_focused()
        pairing.get_by_role("button", name="Connect a phone").click()
        expect(pairing.get_by_role("img", name="One-time phone sign-in code")).to_be_visible()
        with page.expect_response(lambda r: r.request.method == "DELETE" and r.url.endswith("/api/device/phone-code")):
            page.keyboard.press("Escape")
        expect(profile).to_be_focused()
        profile.click()
    page.locator(".mast .brand").click()
    expect(page.locator("#profile-panel")).to_be_hidden()
    print("phone pairing loads on demand")

    # A second tab of the same browser shares the session.
    other = context.new_page()
    other.goto(base + "/player.html")
    expect(other.locator("#library")).to_be_visible()
    other.close()

    # End every session on the server; the next request must lead back to the sign-in form.
    for session in api("/api/media/sessions", token=admin):
        if not session["current"]:
            api("/api/media/sessions/" + session["id"], "DELETE", token=admin)
    page.reload()
    expect(page.locator("#library")).to_be_hidden()
    expect(page.get_by_label("Username", exact=True)).to_be_visible()
    assert page.evaluate("localStorage.getItem('pacanido.session')") is None
    print("returns to sign-in when the server ended the session")

    # Sign in again and sign out: nothing is kept.
    page.get_by_label("Username", exact=True).fill("operator")
    page.get_by_label("Password", exact=True).fill(password)
    page.get_by_role("button", name="Sign in", exact=True).click()
    profile.click()
    expect(page.locator("#profile-name")).to_have_text("operator")
    with page.expect_navigation():
        page.locator("#logout").click()
    expect(page.locator("#library")).to_be_hidden()
    assert page.evaluate("localStorage.getItem('pacanido.session')") is None
    print("sign-out clears the saved session")

    for path in ("/recover.html", "/pair.html", "/"):
        page.goto(base + path)
        page.wait_for_load_state("networkidle")
    recover = context.new_page()
    recover.on("console", lambda m: problems.append("console: " + m.text) if m.type == "error" else None)
    recover.goto(base + "/recover.html")
    recover.locator("form input").first.fill("not-a-real-code")
    recover.locator("form input[type=password]").first.fill("another-long-passphrase-for-test-1")
    recover.evaluate("document.querySelector('form').requestSubmit()")
    expect(recover.locator("[role=status]")).not_to_be_empty()
    print("recovery form script runs from its own file:", recover.locator("[role=status]").inner_text())
    browser.close()

csp = [p for p in problems if "Content Security Policy" in p or p.startswith("pageerror")]
assert not csp, csp
print("Player session persistence and content policy checks passed.")
