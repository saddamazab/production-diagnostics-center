"""Optional browser smoke test. Install Playwright and Chromium using the README."""

import os
from playwright.sync_api import expect, sync_playwright
from test_traces import running

with running() as (url, _), sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=os.environ.get("CHROMIUM_PATH"))
    page = browser.new_page(viewport={"width": 1440, "height": 910})
    page.set_default_timeout(10000)
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    page.on("console", lambda msg: errors.append(msg.text) if msg.type == "error" else None)
    page.goto(url)
    expect(page.locator("#code")).to_have_text("QUOTE_LATE")
    expect(page.locator("#waterfall button")).to_have_count(8)
    expect(page.locator("#history button")).to_have_count(8)
    if os.environ.get("PREVIEW_PATH"):
        page.screenshot(path=os.environ["PREVIEW_PATH"], full_page=True)
    for width in (1440, 1024, 840, 768, 390, 320):
        page.set_viewport_size({"width": width, "height": 910})
        if os.environ.get("PREVIEW_PATH") and width == 390:
            page.screenshot(path=os.environ["PREVIEW_PATH"].replace(".png", "-mobile.png"), full_page=True)
        assert page.evaluate("document.body.scrollWidth") <= width, width
        assert page.locator(".bar").first.bounding_box()["width"] > 60, width

    page.get_by_role("button", name="Declined", exact=True).click()
    expect(page.locator("#code")).to_have_text("GROUP_INELIGIBLE")
    expect(page.locator("#metadata")).to_contain_text("422")
    page.get_by_role("button", name="Rank offers", exact=False).click()
    expect(page.locator("#code")).to_have_text("OFFERS_RANKED")
    page.get_by_role("button", name="All", exact=True).click()
    page.locator("#history button").nth(1).click()
    expect(page.locator("#code")).to_have_text("QUOTE_RECEIVED")
    page.keyboard.press("/")
    expect(page.locator("#query")).to_be_focused()
    page.locator("#query").fill("missing")
    expect(page.locator("#noHits")).to_be_visible()
    page.get_by_role("button", name="Clear filters").click()
    expect(page.locator("#code")).to_have_text("QUOTE_LATE")
    page.locator("#scenario").select_option("network")
    page.get_by_role("button", name="Run trace").click()
    expect(page.locator("#code")).to_have_text("UPSTREAM_TIMEOUT")
    expect(page.locator("#offers")).to_have_text("2 / 3")
    expect(page.locator("#suppressed")).to_have_text("3 fields hidden")
    trace = page.locator("#traceId").inner_text()
    page.locator("#query").fill(trace)
    expect(page.locator("#history button")).to_have_count(1)
    page.get_by_role("button", name="Refresh traces").click()
    expect(page.locator("#refresh")).to_be_enabled()
    expect(page.locator("#traceId")).to_have_text(trace)
    assert not errors, errors
    browser.close()
    print("Browser checks passed across six viewport widths.")
