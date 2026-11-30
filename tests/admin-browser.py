"""Provision a pilot library, viewer and provider using only the React administration UI."""
import os
from playwright.sync_api import sync_playwright

with sync_playwright() as p:
    browser=p.chromium.launch()
    page=browser.new_page()
    page.goto(os.environ["PACANIDO_BASE_URL"])
    page.get_by_label("Username",exact=True).fill("operator")
    page.get_by_label("Password",exact=True).fill(os.environ["PACANIDO_TEST_PASSWORD"])
    page.get_by_role("button",name="Sign in",exact=True).click()
    page.get_by_label("Library name",exact=True).fill("UI pilot")
    page.get_by_role("button",name="Create library",exact=True).click()
    page.locator("article").filter(has_text="UI pilot").wait_for()
    account=page.locator("form").filter(has=page.get_by_role("heading",name="Add user",exact=True))
    account.get_by_label("Username",exact=True).fill("visitor")
    account.get_by_label("Passphrase",exact=False).fill(os.environ["PACANIDO_TEST_PASSWORD"])
    account.get_by_role("button",name="Create account").click()
    provider=page.locator("form").filter(has=page.get_by_role("heading",name="Add provider",exact=True))
    provider.get_by_label("Provider name").fill("UI catalog")
    provider.get_by_role("button",name="Issue API key").click()
    provider.locator("code").wait_for()
    assert len(provider.locator("code").inner_text())==64
    for kind,name,access in [("User","visitor","read"),("Provider","UI catalog","write")]:
        form=page.locator("form").filter(has=page.get_by_role("heading",name=kind+" access",exact=True))
        form.locator("select[name=library]").select_option(label="UI pilot")
        form.locator("select[name=id]").select_option(label=name)
        form.locator("select[name=access]").select_option(access)
        with page.expect_response(lambda r:"/grants/" in r.url and r.status==204):
            form.get_by_role("button",name="Apply grant").click()
    page.locator("article").filter(has_text="UI pilot").get_by_text("UI catalog · Read and write").wait_for()
    browser.close()
print("React console created library, viewer and provider, displayed key at issuance and applied both access grants.")
