"""Optional smoke test. Run only against a local demo database."""
import json
import os
from playwright.sync_api import sync_playwright

with sync_playwright() as playwright:
    browser = playwright.chromium.launch(executable_path=os.getenv("CHROMIUM_BIN"), headless=True, args=["--disable-gpu"])
    page = browser.new_page()
    page.goto("http://127.0.0.1:5187/console")
    page.wait_for_function("document.getElementById('csv').value.includes('paper')")
    page.get_by_text("导入三个月虚构样例", exact=True).click()
    page.wait_for_function("document.getElementById('status').textContent.includes('三批处理完成')")
    first = json.loads(page.locator("#out").inner_text())[0]["id"]
    page.get_by_text("查趋势", exact=True).click()
    page.wait_for_function("document.getElementById('out').textContent.includes('mom_pct')")
    rows = json.loads(page.locator("#out").inner_text())["rows"]
    assert [row["mom_pct"] for row in rows] == [None, 20, -100]
    page.get_by_text("查月榜", exact=True).click()
    page.wait_for_function("document.getElementById('status').textContent.includes('ranking')")
    assert json.loads(page.locator("#out").inner_text())["rows"][0]["listed_sum"] == 170.3
    with page.expect_download() as download:
        page.get_by_text("导出趋势", exact=True).click()
    assert "20.0000" in download.value.path().read_text(encoding="utf-8-sig")
    page.get_by_text("修订历史", exact=True).click()
    page.wait_for_function("document.getElementById('out').textContent.includes('demo-03')")
    page.fill("#rid", str(first))
    page.get_by_text("载入旧稿供核对", exact=True).click()
    page.wait_for_function("document.getElementById('status').textContent.includes('已载入')")
    print("PASS Chromium UI sample import, trend, ranking, export, history, reload")
    browser.close()
