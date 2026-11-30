"""Provision a library through setup and manage its grants on desktop and mobile."""
import os
from playwright.sync_api import sync_playwright, expect

with sync_playwright() as playwright:
    browser = playwright.chromium.launch()
    page = browser.new_page()
    page.goto(os.environ["PACANIDO_BASE_URL"])
    password = os.environ["PACANIDO_TEST_PASSWORD"]
    button = lambda name: page.get_by_role("button", name=name, exact=True)
    link = lambda name: page.get_by_role("link", name=name, exact=True)
    for width in [375, 1200]:
        page.set_viewport_size({"width": width, "height": 812})
        nav = page.get_by_role("navigation", name="Main navigation")
        expect(nav.get_by_role("link", name="Libraries")).to_be_visible()
        assert nav.bounding_box()["x"] + nav.bounding_box()["width"] <= page.locator("main").bounding_box()["x"]
    page.get_by_label("Username").fill("operator")
    page.get_by_label("Password", exact=True).fill(password)
    button("Sign in").click()
    page.get_by_label("Library name").fill("UI pilot")
    button("Next").click()
    button("Back").click()
    expect(page.get_by_label("Library name")).to_have_value("UI pilot")
    button("Next").click()
    button("Create library").click()
    link("Finish setup").click()
    expect(page.get_by_role("heading", name="Media folders")).to_be_visible()
    inventory = page.url
    button("Start scan").click()
    expect(page.get_by_role("status")).to_contain_text("Scan requested")
    link("Users").click()
    page.get_by_label("Username").fill("visitor")
    page.get_by_label("Passphrase", exact=False).fill(password)
    button("Create account").click()
    expect(page.get_by_label("User", exact=True).locator("option", has_text="visitor")).to_have_count(1)
    link("Providers").click()
    page.get_by_label("Provider name").fill("UI catalog")
    button("Issue API key").click()
    expect(page.locator(".key code")).to_be_visible()
    assert len(page.locator(".key code").inner_text()) == 64
    page.goto(inventory)
    link("Access").click()
    for name, permission in [("visitor", "read"), ("UI catalog", "write")]:
        select = page.get_by_label(name, exact=True)
        select.select_option(permission)
        form = page.locator("form").filter(has=select)
        with page.expect_response(lambda r: "/grants/" in r.url and r.status == 204):
            form.get_by_role("button").click()
    page.reload()
    expect(page.get_by_label("UI catalog")).to_have_value("write")
    expect(page.get_by_label("visitor")).to_have_value("read")
    page.set_viewport_size({"width": 375, "height": 812})
    expect(link("Libraries")).to_be_visible()
    link("System").click()
    expect(page.get_by_role("heading", name="Processing")).to_be_visible()
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
    page.go_back()
    expect(link("Access")).to_have_attribute("aria-current", "page")
    browser.close()
print("Setup, scan, user and provider creation, library grants, deep links and mobile navigation passed.")
