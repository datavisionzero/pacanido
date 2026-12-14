"""Provision a library through setup and manage its grants on desktop and mobile."""
import os
import re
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
    # The main navigation and the library tabs both have a Metadata sources link.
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
    wizard = page.get_by_role("dialog", name="UI pilot")
    expect(wizard).to_contain_text("Step 3 of 3")
    # The administrator who sets up the library can play it right away.
    expect(wizard.get_by_role("group", name="operator").get_by_label("Read", exact=True)).to_be_checked()
    link("Finish setup").click()
    expect(page.get_by_role("heading", level=1, name="UI pilot")).to_be_visible()
    current("Overview")
    expect(page.locator(".stats")).to_contain_text("Playable videos")
    library = page.url
    button("Scan now").click()
    expect(page.get_by_role("status")).to_contain_text("Scan requested")
    tabs = page.get_by_role("navigation", name="UI pilot sections")
    expect(tabs.get_by_role("link")).to_have_text(["Overview", "Folders & scan", "Metadata", "Access", "Settings"])
    for name in ["Folders & scan", "Metadata", "Access", "Settings"]:
        link(name).click()
        current(name)
    expect(page.get_by_text("Library ID")).to_be_visible()
    expect(button("Delete library…")).to_be_visible()
    expect(page.locator("select[name=profile]")).to_have_count(0)
    # The former tabs lead to the tabs that took them over.
    for old, new in [("plugins", "metadata"), ("scan", "folders")]:
        page.goto(library + "/" + old)
        expect(page).to_have_url(library + "/" + new)
    current("Folders & scan")

    # The library's metadata: profile and sources. The file name plugin is enabled through its drawer.
    link("Metadata").click()
    expect(page.locator("select[name=profile]")).to_have_value("org.pacanido.standard")
    expect(page.get_by_text("No source is enabled.")).to_be_visible()
    expect(page.locator("select[name=template]")).to_have_count(0)
    expect(page.get_by_role("heading", name="Videos without an owner")).to_have_count(0)
    button("Enable Folder and file names…").click()
    configure = page.get_by_role("dialog", name="Enable Folder and file names")
    configure.locator("select[name=template]").select_option("custom")
    expect(configure.locator("input[name=pattern]")).to_have_value("{studio}/**/{title}")
    configure.locator("select[name=template]").select_option("studioTitle")
    with page.expect_response(lambda r: r.url.endswith("/preview") and r.status == 200):
        button("Preview").click()
    button("Enable with these settings").click()
    expect(configure).to_have_count(0)
    expect(page.get_by_role("status")).to_contain_text("File name plugin enabled")
    expect(page.locator(".priority-list")).to_contain_text("1. Folder and file names")
    expect(page.locator(".priority-list")).to_contain_text("Built in · always last")
    button("Configure Folder and file names").click()
    configure = page.get_by_role("dialog", name="Configure Folder and file names")
    expect(configure.locator("select[name=template]")).to_have_value("studioTitle")
    expect(configure.get_by_role("button", name="Save settings")).to_be_visible()
    page.keyboard.press("Escape")
    expect(configure).to_have_count(0)

    # Durations are entered with a unit and stored in seconds.
    link("Folders & scan").click()
    page.get_by_label("Scan every value").fill("2")
    page.get_by_label("Scan every unit").select_option("hours")
    with page.expect_response(lambda r: r.url.endswith("/processing") and r.request.method == "PATCH" and r.status == 204) as patched:
        button("Save scan settings").click()
    assert patched.value.request.post_data_json["scanIntervalSeconds"] == 7200
    page.reload()
    expect(page.get_by_label("Scan every value")).to_have_value("2")
    expect(page.get_by_label("Scan every unit")).to_have_value("3600")

    # Folder browser lists the media mount and can be dismissed.
    link("Folders & scan").click()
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
    expect(link("Manage account")).to_have_count(0)
    actions.click()
    link("Manage account").click()
    drawer = page.get_by_role("dialog", name="visitor")
    expect(drawer).to_be_visible()
    assert drawer.evaluate("d => d.matches(':modal')")
    assert drawer.bounding_box()["width"] == 416
    # One view without tabs: role, library access, recovery, status and deletion.
    expect(drawer.get_by_role("navigation")).to_have_count(0)
    for name in ["Role", "Library access", "Recover account", "Deactivate account", "Delete account"]:
        expect(drawer.get_by_role("heading", level=3, name=name, exact=True)).to_be_visible()
    assert geometry() == before
    page.keyboard.press("Escape")
    expect(actions).to_be_focused()
    assert geometry() == before
    spacing.evaluate("node => node.remove()")

    page.set_viewport_size({"width": 375, "height": 812})
    visitor_row = page.get_by_role("row").filter(has_text="visitor")
    expect(visitor_row).to_contain_text("None")
    visitor_row.get_by_role("link", name="visitor").click()
    # The former tabs lead to the single view.
    visitor = page.url.split("#")[1]
    page.goto(base + "/#" + visitor + "/permissions")
    page.wait_for_url("**#" + visitor)
    page.reload()
    assert drawer.bounding_box()["width"] == 375
    assert no_page_scroll()
    # Library access saves immediately from the user's own view.
    drawer.get_by_role("group", name="UI pilot").get_by_role("radio", name="Read", exact=True).check()
    expect(page.get_by_role("status")).to_contain_text("Access updated")
    visitor_id = visitor.split("/")[1]
    pilot_id = library.split("#libraries/")[1].split("/")[0]
    assert {"library": pilot_id, "id": visitor_id} in page.request.get(base + "/admin/status").json()["userGrants"]
    expect(drawer.get_by_role("group", name="UI pilot").get_by_text("Disabled")).to_have_count(0)
    expect(visitor_row).to_contain_text("1 of 1")
    # The library's Access tab grants it again below.
    drawer.get_by_role("group", name="UI pilot").get_by_role("radio", name="No access", exact=True).check()
    expect(visitor_row).to_contain_text("None")
    expect(page.get_by_label("Account role")).to_have_value("Member")
    page.get_by_label("Account role").select_option("Administrator")
    button("Save role").click()
    expect(page.get_by_role("status")).to_contain_text("Role saved")
    expect(page.get_by_role("row").filter(has=actions)).to_contain_text("Administrator")
    page.get_by_label("Your administrator password").fill(password)
    button("Issue recovery code").click()
    expect(page.locator(".key code")).to_be_visible()
    button("Done").click()
    expect(page.locator(".key code")).to_have_count(0)
    button("Deactivate account").click()
    expect(page.locator(".editor")).to_contain_text("Disabled")
    button("Activate account").click()
    expect(page.locator(".editor .status-line")).to_contain_text("Active")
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
    # One page without tabs: facts, library access, status and key replacement.
    expect(page.get_by_role("navigation", name="UI catalog sections")).to_have_count(0)
    expect(page.locator(".facts")).to_contain_text("Key ID")
    expect(button("Disable API key")).to_be_visible()
    expect(button("Replace key…")).to_be_visible()
    key_page = page.url
    page.goto(key_page + "/keys")
    page.wait_for_url(key_page)
    page.get_by_role("group", name="UI pilot").get_by_role("radio", name="Read and write", exact=True).check()
    expect(page.get_by_role("status")).to_contain_text("Access updated")
    key_id = key_page.split("#providers/")[1]
    assert any(g["id"] == key_id and g["library"] == pilot_id and g["writable"]
               for g in page.request.get(base + "/admin/status").json()["grants"])
    page.get_by_role("group", name="UI pilot").get_by_role("radio", name="No access", exact=True).check()
    expect(page.get_by_role("status")).to_contain_text("Access updated")
    menu("API keys").click()
    expect(page.get_by_role("row").filter(has_text="UI catalog")).to_contain_text("None")
    page.goto(key_page)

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
    # Folder paths are shown relative to the media root.
    expect(page.locator(".cards .path")).to_have_text("artwork")
    expect(page.locator(".cards .path")).to_have_attribute("title", root + "/artwork")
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

    # API sources and installed plugins share one list with one control to add a source.
    button("Menu").click()
    menu("Metadata sources").click()
    expect(page.get_by_role("heading", name="Metadata sources", exact=True)).to_be_visible()
    filenames = page.locator(".source-list > li").filter(has_text="Folder and file names")
    expect(filenames).to_contain_text("Built in")
    expect(filenames).to_contain_text("Used by UI pilot")
    expect(page.get_by_role("navigation", name="Metadata sources sections")).to_have_count(0)
    expect(page.get_by_label("API endpoint")).to_have_count(0)
    expect(page.get_by_label("Plugin package")).to_have_count(0)
    assert no_page_scroll()
    button("Add source").click()
    expect(link("Install from the plugin catalog")).to_have_attribute("href", "#plugins/catalog")
    expect(button("Install from a file")).to_be_visible()
    page.keyboard.press("Escape")
    expect(button("Connect an API source")).to_have_count(0)
    expect(button("Add source")).to_be_focused()
    button("Add source").click()
    button("Connect an API source").click()
    source = page.get_by_role("dialog", name="Add an API source")
    expect(source.get_by_label("API endpoint")).to_be_visible()
    expect(source.get_by_label("UI pilot")).to_be_visible()
    source.locator("select[name=matchMode]").select_option("remote")
    expect(source).to_contain_text("Sends supported file hashes")
    assert source.evaluate("d => d.scrollWidth <= d.clientWidth")
    source.get_by_label("API endpoint").fill("https://example.invalid/")
    page.route("**/admin/metadata-sources", lambda route: route.fulfill(status=503), times=1)
    button("Connect source").click()
    expect(source.get_by_role("status")).to_contain_text("503")
    expect(source.get_by_role("status")).to_be_in_viewport()
    expect(source.locator("select[name=matchMode]")).to_have_value("remote")
    page.keyboard.press("Escape")
    expect(button("Add source")).to_be_focused()
    page.set_viewport_size({"width": 1280, "height": 800})
    assert page.locator("main header").bounding_box()["y"] <= 24
    button("Add source").click()
    button("Connect an API source").click()
    expect(source).to_be_visible()
    assert source.evaluate("d => d.scrollHeight <= d.clientHeight")
    button("Close").click()
    page.set_viewport_size({"width": 375, "height": 812})
    button("Add source").click()
    button("Install from a file").click()
    expect(page.get_by_role("dialog").get_by_label("Plugin package")).to_be_visible()
    button("Close").click()

    # A source's page has tabs; tabs without content are left out and their addresses lead to the overview.
    filenames.get_by_role("link", name="Manage").click()
    expect(page.get_by_role("heading", name="Folder and file names")).to_be_visible()
    tabs = page.get_by_role("navigation", name="Folder and file names sections")
    expect(tabs.get_by_role("link")).to_have_text(["Overview", "Libraries", "Settings"])
    expect(tabs.get_by_role("link", name="Overview")).to_have_attribute("aria-current", "page")
    expect(page.locator(".source-stats")).to_contain_text("To confirm")
    expect(page).to_have_title(re.compile("^Overview · Metadata source"))
    assert no_page_scroll()
    tabs.get_by_role("link", name="Libraries").click()
    expect(page).to_have_url(re.compile(r"#plugins/org\.pacanido\.filenames/libraries$"))
    expect(page.get_by_label("Enabled in UI pilot")).to_be_checked()
    expect(page.locator(".source-library").filter(has_text="UI pilot").get_by_role("link", name="Library sources")).to_have_attribute("href", re.compile("#libraries/.+/metadata$"))
    tabs.get_by_role("link", name="Settings").click()
    expect(button("Save settings")).to_be_visible()
    expect(button("Update from file")).to_have_count(0)
    page.goto(base + "/#plugins/org.pacanido.filenames/browse")
    expect(page).to_have_url(re.compile(r"#plugins/org\.pacanido\.filenames$"))
    page.goto(base + "/#plugins/org.pacanido.filenames/unknown")
    expect(page.get_by_role("heading", name="Page not found")).to_be_visible()
    # Former sections of this area lead to their new places.
    page.goto(base + "/#plugins/packages")
    expect(page).to_have_url(re.compile(r"#plugins$"))
    page.goto(base + "/#plugins/installed")
    expect(page).to_have_url(re.compile(r"#plugins$"))
    page.goto(base + "/#plugins/profiles")
    expect(page).to_have_url(re.compile(r"#system/profiles$"))
    page.goto(base + "/#plugins/suggestions")
    expect(page).to_have_url(re.compile(r"#catalog/[^/]+/suggestions$"))

    # Check only on request, then stage the exact version shown in the list.
    overview = page.request.get(base + "/admin/plugins").json()
    package = dict(overview["plugins"][0], id="org.example.lookup", name="Lookup", builtin=False, version="1.2.0")
    overview["plugins"].append(package)
    entry = dict(id=package["id"], name="Lookup", repository=overview["repositories"][0],
                 installedVersion="1.2.0", latestVersion="1.10.0", compatible=True, updateAvailable=True)
    page.route("**/admin/plugins", lambda route: route.fulfill(json=overview))
    page.route("**/admin/plugins/catalog", lambda route: route.fulfill(json={"plugins": [entry], "errors": []}))
    page.goto(base + "/#plugins")
    lookup = page.locator(".source-list > li").filter(has_text="Lookup")
    expect(lookup).to_contain_text("Plugin")
    lookup.get_by_role("link", name="Manage").click()
    page.get_by_role("navigation", name="Lookup sections").get_by_role("link", name="Settings").click()
    expect(page).to_have_title(re.compile("^Settings · Metadata source"))
    button("Update from file").click()
    expect(page.get_by_role("dialog")).to_contain_text(package["id"])
    button("Close").click()
    expect(page.get_by_role("heading", name="Remove plugin")).to_be_visible()
    page.get_by_role("navigation", name="Lookup sections").get_by_role("link", name="Overview").click()
    page.route("**/admin/plugins/catalog", lambda route: route.fulfill(status=503), times=1)
    button("Check for updates").click()
    expect(page.get_by_text("Update check incomplete.")).to_be_visible()
    button("Check for updates").click()
    expect(button("Update to 1.10.0")).to_be_visible()
    link("Metadata sources").click()
    expect(lookup).to_contain_text("Version 1.2.0")
    expect(button("Update to 1.10.0")).to_have_count(0)
    button("Check for updates").click()
    expect(lookup).to_contain_text(entry["repository"])
    assert no_page_scroll()
    def stage(route):
        assert route.request.post_data_json == {"id": package["id"], "version": "1.10.0", "repository": entry["repository"]}
        package["pendingVersion"] = "1.10.0"
        overview["restartRequired"] = True
        route.fulfill(json={"restartRequired": True})
    page.route("**/admin/plugins/install", stage, times=1)
    button("Update to 1.10.0").click()
    expect(lookup).to_contain_text("1.10.0 after restart")
    expect(button("Update to 1.10.0")).to_have_count(0)
    expect(button("Restart server")).to_be_visible()
    page.unroute("**/admin/plugins")
    button("Add source").click()
    link("Install from the plugin catalog").click()
    expect(page.get_by_role("heading", name="Plugin catalog")).to_be_visible()
    expect(page.get_by_label("Index URLs")).to_have_count(0)
    button("Repositories").click()
    expect(page.get_by_label("Index URLs")).to_have_value("https://raw.githubusercontent.com/datavisionzero/pacanido/main/plugins/index.json")
    button("Close").click()
    page.unroute("**/admin/plugins/catalog")
    link("Metadata sources").click()
    expect(page.get_by_role("heading", name="Metadata sources", exact=True)).to_be_visible()

    # Suggestions are a list of the catalog, per library, with the open count beside the navigation item.
    pilot = page.request.get(base + "/admin/status").json()["libraries"][0]
    suggestion = dict(plugin="org.example.lookup", pluginName="Lookup", file="f1", fileName="clip.mp4", library=pilot["id"],
                      libraryName=pilot["name"], title="Suggested title", description=None, people=[], studios=["Studio"],
                      matchGeneration="g1", confidence="probable", note=None, error=None, video=None, videoTitle=None)
    open_suggestions = [suggestion]
    page.route("**/admin/plugins/suggestions", lambda route: route.fulfill(json=open_suggestions))
    def decide(route):
        assert route.request.post_data_json == {"accept": False, "matchGeneration": "g1"}
        open_suggestions.clear()
        route.fulfill(status=204)
    page.route("**/admin/plugins/suggestions/org.example.lookup/f1", decide, times=1)
    page.set_viewport_size({"width": 1280, "height": 800})
    page.goto(base + "/#catalog/" + pilot["id"] + "/suggestions")
    catalog_nav = page.get_by_role("navigation", name="Catalog lists")
    expect(catalog_nav.get_by_role("link", name="Suggestions")).to_have_attribute("aria-current", "page")
    expect(catalog_nav.locator(".suggestion-count")).to_have_text("1")
    expect(page.locator(".catalog-suggestions")).to_contain_text("Suggested title")
    button("Dismiss").click()
    expect(page.get_by_role("status").filter(has_text="Suggestion dismissed")).to_be_visible()
    expect(page.get_by_text("Matches that need a decision appear here", exact=False)).to_be_visible()
    expect(catalog_nav.locator(".suggestion-count")).to_have_count(0)
    page.unroute("**/admin/plugins/suggestions")
    page.set_viewport_size({"width": 375, "height": 812})

    # Profiles are a section of System; adding one happens in a drawer.
    page.goto(base + "/#system/profiles")
    current("Profiles")
    expect(page.locator(".cards")).to_contain_text("org.pacanido.standard")
    expect(page.get_by_label("Profile address")).to_have_count(0)
    button("Add profile").click()
    expect(page.get_by_role("dialog", name="Add profile").get_by_label("Profile address")).to_be_visible()
    expect(page.get_by_role("dialog", name="Add profile").locator("input[type=file]")).to_be_visible()
    button("Close").click()
    assert no_page_scroll()
    page.goto(base + "/#plugins/org.example.missing")
    expect(page.get_by_role("heading", name="Source not found")).to_be_visible()
    assert no_page_scroll()

    # System settings are a page with sections, not a drawer.
    button("Menu").click()
    menu("System").click()
    expect(page.get_by_role("heading", name="System", exact=True)).to_be_visible()
    current("Server")
    expect(page.get_by_text("Automatic")).to_be_visible()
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
    expect(page.get_by_role("heading", name="Connect devices")).to_be_visible()
    # The Processing label carries the number of failed jobs when there are any.
    for name in ["Processing", "Demo mode"]:
        tab = page.get_by_role("navigation", name="System sections").get_by_role("link", name=name)
        tab.click()
        expect(tab).to_have_attribute("aria-current", "page")
        expect(page.get_by_role("dialog")).to_have_count(0)
        assert no_page_scroll()
    # The former error log is the Failed jobs section of Processing.
    page.goto(base + "/#system/errors")
    page.wait_for_url("**#system/processing")
    expect(page.get_by_role("heading", name="Failed jobs")).to_be_visible()
    failed = len(page.request.get(base + "/admin/status").json()["errors"])
    if failed:
        expect(page.locator(".tabs .suggestion-count")).to_contain_text(str(failed))
        expect(button("Retry").first).to_be_visible()
    else:
        expect(page.get_by_text("No failed jobs.")).to_be_visible()
        expect(page.locator(".tabs .suggestion-count")).to_have_count(0)
    page.goto(base + "/#system/demo")
    page.reload()
    current("Demo mode")
    expect(page.get_by_label("Reset every value")).to_have_count(0)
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
    expect(page.get_by_role("navigation", name="Main navigation").get_by_role("link", name="Metadata sources")).to_have_count(0)
    assert page.request.get(base + "/admin/plugins").status == 403
    assert preview["mediaRoot"] is None and all("/" not in f["path"] for f in preview["folders"])
    expect(link("Add library")).to_have_count(0)
    page.goto(library)
    expect(button("Scan now")).to_be_disabled()
    link("Folders & scan").click()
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
