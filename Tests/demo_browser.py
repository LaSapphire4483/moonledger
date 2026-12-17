"""Requires a disposable local database started in demo mode."""
import os
from playwright.sync_api import sync_playwright

with sync_playwright() as pw:
    browser=pw.chromium.launch(executable_path=os.getenv("CHROMIUM_BIN"),args=["--disable-gpu"])
    p=browser.new_page(viewport={"width":1400,"height":960})
    errors=[]
    p.on("pageerror",lambda e:errors.append(str(e)))
    p.set_default_timeout(8000)
    p.goto("http://127.0.0.1:5187/",wait_until="networkidle")
    assert p.locator("#charts svg").count()==1
    assert p.locator('#charts line[data-kind=gap]').count()==1
    assert p.locator('#charts [data-game="模拟·月光航邮"][data-month="2025-03"]').count()==0
    assert p.locator('#charts [data-game="模拟·灯塔农场"][data-value="49"]').count()==1
    assert "模拟" in p.inner_text("#poolBody")
    p.click('#add')
    p.fill('#search','云间')
    p.locator('#choices input').first.check()
    p.click('#done')
    p.click('#apply')
    p.wait_for_selector('#charts [data-kind=upper]')
    p.clock.set_fixed_time("2025-06-10T16:00:00Z")
    p.get_by_role("link",name="LLM 年表").click()
    p.wait_for_selector("#records tbody tr")
    assert "模拟数据" in p.inner_text("#snapshot") and p.locator("#records tbody tr").count()==5
    assert p.locator('a[href^="https://"]').count()==0
    assert p.locator('#records tbody tr').first.locator('td').nth(2).inner_text()=='1 天'
    p.set_viewport_size({'width':390,'height':860})
    assert p.locator('#records tbody tr').first.locator('td').nth(2).is_visible()
    assert p.evaluate('document.documentElement.scrollWidth<=innerWidth')
    p.select_option('#order','asc')
    assert p.locator('#records tbody td').first.inner_text()=='2024-10-10'
    assert p.locator('#records tbody tr').first.locator('td').nth(2).inner_text()=='244 天'
    p.select_option('#year','2025')
    p.select_option('#vendor','模拟·青瓷实验室')
    p.fill('#q','纸鹤')
    assert p.locator('#records tbody tr').count()==2
    p.click('#nodeTab')
    assert p.inner_text('#nodes .period')=='2025.02–04'
    p.set_viewport_size({'width':390,'height':860})
    assert p.evaluate('document.documentElement.scrollWidth<=innerWidth')
    p.get_by_role('link',name='趋势分析').click()
    p.wait_for_selector('#charts svg')
    assert p.evaluate('document.documentElement.scrollWidth<=innerWidth')
    assert not errors,errors
    print('PASS demo chart, gap, upper, range, event, timeline, filters, mobile')
    browser.close()
