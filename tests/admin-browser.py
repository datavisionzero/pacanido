"""Provision a library through setup and manage its grants on desktop and mobile."""
import os
from playwright.sync_api import sync_playwright, expect
from current_chrome import like_current_chrome

with sync_playwright() as playwright:
    browser = playwright.chromium.launch()
    page = like_current_chrome(browser.new_context().new_page())
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    base = os.environ["PACANIDO_BASE_URL"]
    page.goto(base)
    password = os.environ["PACANIDO_TEST_PASSWORD"]
    button = lambda name: page.get_by_role("button", name=name, exact=True)
    link = lambda name: page.get_by_role("link", name=name, exact=True)
    current = lambda name: expect(link(name)).to_have_attribute("aria-current", "page")
    # The main navigation and the library tabs both have a Plugins link.
    menu = lambda name: page.get_by_role("navigation", name="Main navigation").get_by_role("link", name=name, exact=True)
    no_page_scroll = lambda: page.evaluate("document.documentElement.scrollWidth <= innerWidth")

    # Signed out: a standalone sign-in page without the navigation shell.
    page.set_viewport_size({"width": 375, "height": 812})
    expect(page.get_by_role("heading", name="Sign in to the admin console")).to_be_visible()
    expect(link("Libraries")).to_have_count(0)
    page.set_viewport_size({"width": 1200, "height": 812})
    page.get_by_label("Username").fill("operator")
    page.get_by_label("Password", exact=True).fill(password)
    button("Sign in").click()

    # Library setup wizard in the drawer, then the library detail page.
    page.get_by_label("Library name").fill("UI pilot")
    button("Next").click()
    location = page.get_by_role("navigation", name="Folder location")
    root = page.request.get(base + "/admin/status").json()["mediaRoot"]
    expect(location).to_have_text(root)
    button("artwork").click()
    expect(page.get_by_text("No subfolders.")).to_be_visible()
    button("Back").click()
    expect(page.get_by_label("Library name")).to_have_value("UI pilot")
    button("Next").click()
    expect(location.locator("[aria-current]")).to_have_text("artwork")
    button(root).click()
    expect(button("artwork")).to_be_visible()
    button("Create library").click()
    expect(page.get_by_role("dialog", name="UI pilot")).to_contain_text("Step 3 of 3")
    link("Finish setup").click()
    expect(page.get_by_role("heading", level=1, name="UI pilot")).to_be_visible()
    current("Overview")
    expect(page.locator(".stats")).to_contain_text("Playable videos")
    library = page.url
    button("Scan now").click()
    expect(page.get_by_role("status")).to_contain_text("Scan requested")
    for name in ["Media folders", "Scan & previews", "Access", "Settings"]:
        link(name).click()
        current(name)
    expect(page.get_by_text("Library ID")).to_be_visible()
    expect(page.locator("select[name=profile]")).to_have_value("org.pacanido.standard")

    # The library's plugins: the built-in file name plugin with its preview, enabled on request.
    page.get_by_role("navigation", name="UI pilot sections").get_by_role("link", name="Plugins", exact=True).click()
    expect(page.get_by_role("heading", name="Folder and file names")).to_be_visible()
    expect(page.get_by_text("No plugin is enabled.")).to_be_visible()
    page.locator("select[name=template]").select_option("custom")
    expect(page.locator("input[name=pattern]")).to_have_value("{studio}/**/{title}")
    page.locator("select[name=template]").select_option("studioTitle")
    with page.expect_response(lambda r: r.url.endswith("/preview") and r.status == 200):
        button("Preview").click()
    button("Enable with these settings").click()
    expect(page.get_by_role("status")).to_contain_text("File name plugin enabled")
    expect(button("Save settings")).to_be_visible()
    expect(page.locator(".cards")).to_contain_text("Built in · always last")

    # Durations are entered with a unit and stored in seconds.
    link("Scan & previews").click()
    page.get_by_label("Scan every value").fill("2")
    page.get_by_label("Scan every unit").select_option("hours")
    with page.expect_response(lambda r: r.url.endswith("/processing") and r.request.method == "PATCH" and r.status == 204) as patched:
        button("Save scan settings").click()
    assert patched.value.request.post_data_json["scanIntervalSeconds"] == 7200
    page.reload()
    expect(page.get_by_label("Scan every value")).to_have_value("2")
    expect(page.get_by_label("Scan every unit")).to_have_value("3600")

    # Folder browser lists the media mount and can be dismissed.
    link("Media folders").click()
    button("Add folder").click()
    expect(page.get_by_role("navigation", name="Folder location")).to_contain_text("/media")
    button("Enter path").click()
    expect(button("Add this folder")).to_be_disabled()
    page.get_by_label("Server folder path").fill(root + "/artwork/")
    button("Open folder").click()
    expect(location.locator("[aria-current]")).to_have_text("artwork")
    expect(button("Add this folder")).to_be_enabled()
    button("Cancel").click()
    expect(button("Edit")).to_be_visible()

    # Users: overflow menu opens the drawer without moving the list.
    link("Users").click()
    link("Add user").click()
    page.get_by_label("Passphrase", exact=False).fill(password)
    page.get_by_label("Username").fill("visitor")
    button("Create account").click()
    actions = button("Actions · visitor")
    spacing = page.add_style_tag(content=".directory { padding-block: 80vh }")
    actions.scroll_into_view_if_needed()
    def geometry():
        return page.evaluate("""() => [scrollY, ...Array.from(document.querySelectorAll('.directory thead th'), cell => {
            const rect = cell.getBoundingClientRect(); return [rect.x, rect.y, rect.width];
        })]""")
    before = geometry()
    assert before[0] > 0
    actions.click()
    expect(actions).to_have_attribute("aria-expanded", "true")
    page.keyboard.press("Escape")
    expect(actions).to_be_focused()
    expect(link("Edit role")).to_have_count(0)
    actions.click()
    link("Edit role").click()
    drawer = page.get_by_role("dialog", name="visitor")
    expect(drawer).to_be_visible()
    assert drawer.evaluate("d => d.matches(':modal')")
    assert drawer.bounding_box()["width"] == 416
    current("Edit role")
    assert geometry() == before
    page.keyboard.press("Escape")
    expect(actions).to_be_focused()
    assert geometry() == before
    spacing.evaluate("node => node.remove()")

    page.set_viewport_size({"width": 375, "height": 812})
    page.get_by_role("row").filter(has_text="visitor").get_by_role("link", name="visitor").click()
    current("Account")
    page.reload()
    assert drawer.bounding_box()["width"] == 375
    assert no_page_scroll()
    link("Edit role").click()
    expect(page.get_by_label("Account role")).to_have_value("Member")
    page.get_by_label("Account role").select_option("Administrator")
    button("Save role").click()
    expect(page.get_by_role("status")).to_contain_text("Role saved")
    expect(page.get_by_role("row").filter(has=actions)).to_contain_text("Administrator")
    link("Recover account").click()
    page.get_by_label("Your administrator password").fill(password)
    button("Issue recovery code").click()
    expect(page.locator(".key code")).to_be_visible()
    link("Done").click()
    expect(page.locator(".key code")).to_have_count(0)
    actions.click()
    link("Account").click()
    button("Deactivate account").click()
    expect(page.locator(".editor")).to_contain_text("Disabled")
    button("Activate account").click()
    expect(page.locator(".editor .facts")).to_contain_text("Active")
    button("Close").click()

    # Mobile navigation menu.
    expect(link("Libraries")).to_be_hidden()
    button("Menu").click()
    expect(link("Libraries")).to_be_visible()
    page.keyboard.press("Escape")
    expect(button("Menu")).to_be_focused()
    expect(link("Libraries")).to_be_hidden()

    # Providers: creation in the drawer, management on the detail page.
    page.set_viewport_size({"width": 1200, "height": 812})
    menu("API keys").click()
    link("Add API key").click()
    page.get_by_role("dialog").locator("input[name=name]").fill("UI catalog")
    # Grants can be given right away; this test sets them on the library's Access tab instead.
    page.get_by_role("dialog").locator("select[name^=lib-]").select_option("none")
    button("Issue API key").click()
    expect(page.locator(".key code")).to_be_visible()
    assert len(page.locator(".key code").inner_text()) == 64
    link("Open API key").click()
    expect(page.get_by_role("heading", level=1, name="UI catalog")).to_be_visible()
    expect(page.locator(".key code")).to_have_count(0)
    current("Overview")
    expect(button("Disable API key")).to_be_visible()
    link("Key").click()
    expect(button("Replace key…")).to_be_visible()

    # A failed request must not leave the parent selected. Retry and save the subfolder on mobile.
    menu("Libraries").click()
    link("Add library").click()
    page.set_viewport_size({"width": 375, "height": 812})
    page.get_by_label("Library name").fill("Artwork")
    button("Next").click()
    page.route("**/admin/folders?*artwork", lambda route: route.fulfill(status=503), times=1)
    button("artwork").click()
    expect(button("Try again")).to_be_visible()
    expect(button("Create library")).to_be_disabled()
    button("Try again").click()
    expect(page.get_by_text("No subfolders.")).to_be_visible()
    assert page.get_by_role("dialog").evaluate("d => d.scrollWidth <= d.clientWidth")
    button("Create library").click()
    link("Finish setup").click()
    expect(page.locator(".cards .path")).to_have_text(root + "/artwork")
    page.set_viewport_size({"width": 1200, "height": 812})

    # Access changes save immediately per account.
    page.goto(library)
    link("Access").click()
    for name, permission in [("visitor", "Read"), ("UI catalog", "Read and write")]:
        with page.expect_response(lambda r: "/grants/" in r.url and r.status == 204):
            page.get_by_role("group", name=name).get_by_label(permission, exact=True).check()
    expect(page.get_by_role("status")).to_contain_text("Access updated")
    page.reload()
    expect(page.get_by_role("group", name="UI catalog").get_by_label("Read and write", exact=True)).to_be_checked()
    expect(page.get_by_role("group", name="visitor").get_by_label("Read", exact=True)).to_be_checked()
    page.set_viewport_size({"width": 375, "height": 812})
    assert no_page_scroll()

    # Plugins: installed list with upload, catalog with repositories, suggestions.
    button("Menu").click()
    menu("Plugins").click()
    expect(page.get_by_role("heading", name="Plugins", exact=True)).to_be_visible()
    current("Installed")
    expect(page.locator(".cards")).to_contain_text("Folder and file names")
    expect(page.get_by_label("Plugin package")).to_be_visible()
    page.get_by_role("navigation", name="Plugins sections").get_by_role("link", name="Catalog", exact=True).click()
    expect(page.get_by_role("navigation", name="Plugins sections").get_by_role("link", name="Catalog", exact=True)).to_have_attribute("aria-current", "page")
    expect(page.get_by_label("Index URLs")).to_have_value("https://raw.githubusercontent.com/datavisionzero/pacanido/main/plugins/index.json")
    link("Suggestions").click()
    current("Suggestions")
    expect(page.get_by_text("No matches wait for confirmation.")).to_be_visible()
    link("Profiles").click()
    current("Profiles")
    expect(page.locator(".cards")).to_contain_text("org.pacanido.standard")
    expect(page.get_by_label("Profile address")).to_be_visible()
    page.goto(base + "/#plugins/org.example.missing")
    expect(page.get_by_role("heading", name="Plugin not found")).to_be_visible()
    assert no_page_scroll()

    # System settings are a page with sections, not a drawer.
    button("Menu").click()
    menu("System").click()
    expect(page.get_by_role("heading", name="System", exact=True)).to_be_visible()
    current("Server")
    expect(page.get_by_text("Not configured")).to_be_visible()
    expect(link("Connect a TV or app")).to_have_attribute("href", "/pair.html")
    pair = page.request.post(base + "/api/device/authorize", data={"name": "Living Room TV"}).json()
    phone = page.context.new_page()
    phone.set_viewport_size({"width": 375, "height": 812})
    phone.goto(pair["verification_uri_complete"])
    expect(phone.locator("#description")).to_contain_text("Living Room TV to operator")
    expect(phone.locator("#credentials")).to_be_hidden()
    assert phone.url == pair["verification_uri"]
    phone.get_by_role("button", name="Confirm device").click()
    expect(phone.get_by_role("status")).to_contain_text("Device connected")
    phone.close()
    assert page.request.post(base + "/api/device/token", data={"deviceCode": pair["device_code"]}).json()["username"] == "operator"
    for name in ["Processing", "Error log", "Demo mode"]:
        link(name).click()
        current(name)
        expect(page.get_by_role("dialog")).to_have_count(0)
        assert no_page_scroll()
    page.reload()
    current("Demo mode")
    expect(page.get_by_label("Reset every value")).to_be_disabled()
    page.get_by_label("Enable demo").check()
    expect(page.get_by_label("Reset every value")).to_be_enabled()
    page.get_by_role("group", name="Showcase libraries").get_by_label("UI pilot").check()
    button("Save demo settings").click()
    expect(page.get_by_role("status")).to_contain_text("Demo settings saved")
    page.goto(base + "/#libraries/missing")
    expect(page.get_by_role("heading", name="Page not found")).to_be_visible()

    button("Menu").click()
    button("Sign out").click()
    expect(page.get_by_role("heading", name="Sign in to the admin console")).to_be_visible()
    page.reload()
    link("Open demo player").click()
    expect(page.get_by_role("region", name="Video catalog")).to_be_visible()
    button("Profile").click()
    button("Sign out").click()
    button("Open demo player").click()
    expect(page.get_by_role("region", name="Video catalog")).to_be_visible()
    button("Profile").click()
    with page.expect_navigation(wait_until="load"):
        button("Sign out").click()
    page.goto(base)
    button("Explore read-only demo").click()
    expect(page.get_by_text("Demo · Read-only administration")).to_be_visible()
    # The public preview shows showcase libraries only, without accounts, providers or absolute paths.
    preview = page.request.get(base + "/admin/status").json()
    assert [l["name"] for l in preview["libraries"]] == ["UI pilot"], preview["libraries"]
    assert len(preview["users"]) == 1 and preview["providers"] == [] and preview["grants"] == []
    expect(page.get_by_role("navigation", name="Main navigation").get_by_role("link", name="Plugins")).to_have_count(0)
    assert page.request.get(base + "/admin/plugins").status == 403
    assert preview["mediaRoot"] is None and all("/" not in f["path"] for f in preview["folders"])
    expect(link("Add library")).to_have_count(0)
    page.goto(library)
    expect(button("Scan now")).to_be_disabled()
    link("Scan & previews").click()
    expect(button("Save scan settings")).to_be_disabled()
    response = page.request.put(base + "/admin/processing", data={"paused": True, "concurrency": 1},
                                headers={"X-Pacanido-Request": "admin"})
    assert response.status == 403
    for path, trigger in [("pair.html", "Connect device"), ("recover.html", "Recover account"), ("player.html", "Open sign-in form")]:
        page.goto(base + "/" + path)
        dialog = page.get_by_role("dialog")
        expect(dialog).to_be_visible()
        assert dialog.bounding_box()["width"] == 375
        page.keyboard.press("Escape")
        expect(button(trigger)).to_be_focused()
        button(trigger).click()
        expect(dialog).to_be_visible()
    assert not errors, errors
    browser.close()
print("Sign-in page, library setup and detail tabs, durations, folder browser, user drawer, providers, access grants, plugins, system pages and mobile navigation passed.")
