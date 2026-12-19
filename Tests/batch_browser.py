"""Run only against an isolated local database. Uses unique simulated game names."""
import json
import os
import uuid
from playwright.sync_api import sync_playwright

key = "sample-" + uuid.uuid4().hex[:8]
name = "模拟·折页岛-" + key
sheets = [
    dict(batchKey=f"{key}-{i}", expectedRevision=0, month=f"2025-0{i}",
         scope=dict(series=key, region="CN", platform="iOS", currency="CNY", method="模拟", estimate="yes"),
         issue=f"模拟{i}期", evidence=f"mock-{i}.png", videoUrl=f"https://a.invalid/{i}",
         csv=f"game,name,alias,state,amount\n{key},{name},,listed,{i * 10000}")
    for i in range(1, 4)
]

with sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=os.getenv("CHROMIUM_BIN"), args=["--disable-gpu"])
    page = browser.new_page()
    page.set_default_timeout(8000)
    page.goto("http://127.0.0.1:5187/console", wait_until="networkidle")
    page.locator("summary").click()

    def click(label, path, status=200):
        with page.expect_response(lambda r: path in r.url) as result:
            page.get_by_role("button", name=label, exact=True).click()
        assert result.value.status == status
        return result.value.json()

    def batch(items, status=200):
        page.fill("#sheets", json.dumps(items, ensure_ascii=False))
        return click("提交或重试整批", "/api/import/batch", status)

    interrupted = batch([sheets[0], dict(sheets[1], csv="invalid"), sheets[2]], 400)
    assert interrupted["failedIndex"] == 1 and len(interrupted["completed"]) == 1
    assert [r["changed"] for r in batch(sheets)["completed"]] == [False, True, True]
    assert not any(r["changed"] for r in batch(sheets)["completed"])
    rival = dict(sheets[1], batchKey=key+"-alt", videoUrl="https://b.invalid/2", evidence="other.png",
                 csv=sheets[1]["csv"].replace("20000", "36000"))
    conflict = batch([rival], 409)
    page.wait_for_function("id => document.querySelector('#cid').value === String(id)", arg=conflict["conflictId"])
    pair = click("核对两份来源", "/api/import/conflicts/")
    assert pair["baseline"]["evidence"] == "mock-2.png" and pair["incoming"]["evidence"] == "other.png"

    def chart(value):
        page.get_by_text("← 回到趋势分析", exact=True).click()
        page.click("#add")
        page.fill("#search", name)
        page.locator("#choices input").check()
        page.click("#done")
        page.fill("#from", "2025-01")
        page.fill("#to", "2025-03")
        page.click("#apply")
        page.wait_for_selector(f'#charts [data-game="{name}"][data-month="2025-02"][data-value="{value}"]')
        assert page.locator(f'#charts [data-game="{name}"][data-month]').count() == 3

    chart("2")
    page.goto("http://127.0.0.1:5187/console", wait_until="networkidle")
    correction = dict(rival, batchKey=sheets[1]["batchKey"], expectedRevision=1, reason="模拟复核")
    page.fill("#csv", correction.pop("csv"))
    page.fill("#meta", json.dumps(correction, ensure_ascii=False))
    result = click("导入当前月榜", "/api/import")
    page.wait_for_function("id => document.querySelector('#rid').value === String(id)", arg=result["id"])
    change = click("查看修订前后值", "/changes")
    assert change["reason"] == "模拟复核"
    assert (change["changes"][0]["before"], change["changes"][0]["after"]) == (20000, 36000)
    page.locator("summary").click()
    assert not any(r["changed"] for r in batch(sheets)["completed"])
    chart("3.6")
    print("PASS Chromium batch resume, retry, evidence, revision and chart 2 -> 3.6")
    browser.close()
