"""Fresh disposable demo only. Optional ML_TEST_V1 points to the public demo's v1 backup."""
import hashlib
import json
import os
from pathlib import Path
import uuid
from playwright.sync_api import sync_playwright, expect

home = 'http://127.0.0.1:5187'
key = 'series_' + uuid.uuid4().hex[:8]
query = '/api/series?dataset=weather-demo&entity=station-a&from=2025-01&to=2025-04'
local = {'X-MoonLedger': 'local-v1'}


def pack(snapshot):
    body = json.dumps(snapshot, ensure_ascii=False).encode()
    return hashlib.sha256(body).hexdigest().upper().encode() + b'\n' + body


with sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=os.getenv('CHROMIUM_BIN'), args=['--disable-gpu'])
    p = browser.new_page()
    errors = []
    external = []
    p.on('pageerror', lambda e: errors.append(str(e)))
    p.route('**/*', lambda r: r.continue_() if r.request.url.startswith('http://127.0.0.1:')
            else (external.append(r.request.url), r.abort()))
    p.add_init_script("Object.defineProperty(window,'showSaveFilePicker',{value:undefined})")
    p.set_default_timeout(8000)
    p.goto(home)
    p.get_by_role('link', name='数据工作台').click()
    p.get_by_role('link', name='序列回放').click()
    for n in (3, 0, 0):
        p.click('#demo')
        expect(p.locator('#notice')).to_contain_text(f'样例新增 {n} 条')

    def verify(v, feb, change):
        expect(p.locator('#badge')).to_have_text(f'v{v}')
        expect(p.locator('#points td')).to_have_text([
            '2025-01','10','—','2025-02',feb,change,'2025-03','缺失','—','2025-04','13','—'])
        expect(p.locator('#insights')).to_contain_text('2025-04，为 13 ℃')
        digest = p.text_content('#digest')
        assert digest == p.request.get(p.eval_on_selector('#json','a=>a.href')).json()['digest']
        return digest

    def change_value(value):
        p.select_option('#date','2025-02')
        p.fill('#value',value)
        p.fill('#why','模拟复核：二月原始录入多记 1 ℃')
        p.fill('#ref','demo:weather-check-02')
        p.click('#submit')

    first = verify(1,'12.5','+2.5')
    # Lose a real response after PostgreSQL commits. Retrying the form must replay v2.
    def lose_response(route):
        assert route.fetch().status == 200
        route.abort()
    p.route('**/api/series/weather-demo/revisions', lose_response, times=1)
    change_value('11.5')
    expect(p.locator('#notice')).to_have_class('bad')
    change_value('11.5')
    last = verify(2,'11.5','+1.5')
    assert last != first
    expect(p.locator('#changes')).to_contain_text('12.5 → 11.5')
    expect(p.locator('#reason')).to_contain_text('模拟复核')
    expect(p.locator('#evidence')).to_contain_text('weather-check-02')
    p.set_viewport_size({'width':390,'height':844})
    assert p.evaluate('document.documentElement.scrollWidth<=innerWidth')
    p.select_option('#version','1')
    assert verify(1,'12.5','+2.5') == first and p.is_hidden('#edit')
    p.select_option('#version','2')
    assert verify(2,'11.5','+1.5') == last and p.is_hidden('#edit')
    p.set_viewport_size({'width':1366,'height':900})
    p.get_by_role('link', name='备份与恢复').click()
    with p.expect_download() as result:
        p.click('#save')
    data = result.value.path().read_bytes()
    snap = json.loads(data[65:])
    assert snap['Format']=='MoonLedger/2' and len(snap['Tables'])==24

    def restore(blob, name, status):
        p.set_input_files('#file', dict(name='test.mlbk',mimeType='application/octet-stream',buffer=blob))
        with p.expect_response('**/local/check') as check:
            p.click('#check')
        if not name:
            assert check.value.status==status
            return
        expect(p.locator('#feedback')).to_contain_text('校验通过')
        p.fill('#name',name)
        with p.expect_response('**/local/restore/'+name) as r:
            p.click('#create')
        assert r.value.status==status, r.value.text()[:120]

    def damaged():
        return json.loads(data[65:])  # only synthetic values in this fixture

    for table in ['series_points','series_point_versions']:
        bad = damaged()
        bad['Tables'][table].pop()
        restore(pack(bad),key,400)
    bad = damaged()
    bad['Tables']['unexpected'] = []
    restore(pack(bad),None,400)
    legacy = damaged()
    legacy['Format']='MoonLedger/1'
    restore(pack(legacy),None,400)
    del legacy['Tables']['series_revisions'],legacy['Tables']['series_point_versions']
    for d in legacy['Tables']['series_datasets']:
        del d['current_revision']
    for point in legacy['Tables']['series_points']:
        if point['period']=='2025-02-01':
            point['value']=12.5
    old = Path(os.environ['ML_TEST_V1']).read_bytes() if 'ML_TEST_V1' in os.environ else pack(legacy)
    restore(old,key+'_old',200)
    old_url=p.request.post(home+'/local/open/'+key+'_old',headers=local).json()['url']
    assert p.request.get(old_url+query).json()['digest']==first
    header=p.request.get(old_url+'/api/series/weather-demo/revisions/1').json()
    assert '早期修改历史未知' in header['reason'] and header['requestHash'] is None
    restore(data,key,200)
    restore(data,key,409)
    p.get_by_role('button',name='打开 '+key,exact=True).click()
    p.get_by_role('link',name='数据工作台').click()
    p.get_by_role('link',name='序列回放').click()
    expect(p.locator('[data-profile]')).to_contain_text(key)
    assert verify(2,'11.5','+1.5') == last
    p.select_option('#version','1')
    assert verify(1,'12.5','+2.5') == first
    p.select_option('#version','')
    change_value('10.5')
    verify(3,'10.5','+0.5')
    assert p.request.get(home+query).json()['digest']==last
    assert not errors and not external, (errors,external)
    print('PASS offline browser, revision, v1/v2 restore, rollback, independent v3',first,last)
    browser.close()
