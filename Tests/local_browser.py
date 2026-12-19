"""Disposable demo DB only. Run after batch_browser.py with Playwright."""
import hashlib
import json
import os
import uuid
from playwright.sync_api import sync_playwright, expect

home = 'http://127.0.0.1:5187'
key = 'test_' + uuid.uuid4().hex[:10]
headers = {'X-MoonLedger': 'local-v1'}


def unpack(data):
    digest, content = data.split(b'\n', 1)
    assert hashlib.sha256(content).hexdigest().upper().encode() == digest
    return json.loads(content)['Tables']


def compare(left, right):
    assert left.keys() == right.keys()
    for name in left:
        def canonical(table):
            return sorted(json.dumps(row, sort_keys=True) for row in table[name])
        assert canonical(left) == canonical(right), name


with sync_playwright() as pw:
    browser = pw.chromium.launch(executable_path=os.getenv('CHROMIUM_BIN'), args=['--disable-gpu'])
    p = browser.new_page()
    p.set_default_timeout(7000)
    errors = []
    p.on('pageerror', lambda e: errors.append(str(e)))
    p.add_init_script("Object.defineProperty(window,'showSaveFilePicker',{value:undefined})")
    p.goto(home, wait_until='networkidle')
    p.get_by_role('link', name='抽卡账本').click()
    p.click('#manual summary')
    for name, value in dict(game=key, account='A', kind='角色', pool='春', drawId='1',
                            drawn='2025-03-10', item='叶').items():
        p.fill(f'input[name={name}]', value)
    p.click('form button')
    expect(p.locator('#entry')).to_contain_text('已保存')
    p.click('#import summary')
    csv = p.input_value('#csv') + f"""{key},A,角色,春,1,2025-03-10,叶,0
{key},A,角色,春,2,2025-03-11,"花,月",1
{key},B,角色,春,1,2025-03-10,叶,1
{key},A,角色,夏,1,2025-03-10,叶,1
{key},A,常驻,春,1,2025-03-10,叶,0
{key}2,A,角色,春,1,2025-03-10,叶,0"""
    for invalid in [csv.replace('03-11', '02-31'), csv.replace('叶,0', '鸟,0')]:
        p.fill('#csv', invalid)
        p.click('#preview')
        expect(p.locator('#report')).to_have_class('bad')
        assert p.is_disabled('#commit')
    p.fill('#csv', csv)
    for n in [5, 0, 0]:
        p.click('#preview')
        expect(p.locator('#report')).to_contain_text('预计新增 '+str(n))
        p.click('#commit')
        expect(p.locator('#report')).to_contain_text('已新增 '+str(n))
    for k, v, n, hits in [('game', key, 5, 3), ('account', 'A', 4, 2), ('kind', '角色', 3, 2), ('pool', '春', 2, 1)]:
        p.select_option('#'+k, v)
        expect(p.locator('#total')).to_have_text(str(n))
        expect(p.locator('#hits')).to_have_text(str(hits))
    p.set_viewport_size({'width':390, 'height':840})
    assert p.evaluate('document.documentElement.scrollWidth<=innerWidth')
    p.get_by_role('link', name='备份与恢复').click()
    assert p.request.post(home+'/local/export').status == 403
    assert p.request.post(home+'/local/export', headers={**headers, 'Origin': 'https://other.invalid'}).status == 403
    with p.expect_download() as result:
        p.click('#save')
    data = result.value.path().read_bytes()
    src = unpack(data)
    for table in ['observations','revisions','import_conflicts','llm_releases','analysis_archive','pull_entries']:
        assert src[table], table
    assert any(r['reason']=='模拟复核' for r in src['revisions'])
    assert not any(field in data for field in [b'Password=', b'local.key', b'LEDGER_DB'])

    def check(content):
        p.set_input_files('#file', dict(name='trial.mlbk', mimeType='application/octet-stream', buffer=content))
        p.click('#check')
    check(data[:-5])
    expect(p.locator('#feedback')).to_contain_text('校验失败')
    check(data)
    p.fill('#name', key)
    p.click('#cancel')
    assert p.is_hidden('#confirm') and key not in p.inner_text('#copies')
    # Correct checksum but invalid last table. No residue before a second attempt.
    bad = json.loads(data.split(b'\n',1)[1])
    bad['Tables']['pull_entries'][0]['version'] = 2
    payload = json.dumps(bad).encode()
    check(hashlib.sha256(payload).hexdigest().upper().encode()+b'\n'+payload)
    p.fill('#name',key)
    p.click('#create')
    expect(p.locator('#feedback')).to_have_class('bad')
    for status in [200,409]:
        check(data)
        expect(p.locator('#feedback')).to_contain_text('校验通过')
        p.fill('#name',key)
        with p.expect_response('**/local/restore/'+key) as r:
            p.click('#create')
        assert r.value.status == status, (r.value.status, r.value.text()[:160])
    compare(src, unpack(p.request.post(home+'/local/export',headers=headers).body()))
    assert p.evaluate('document.documentElement.scrollWidth<=innerWidth')
    p.set_viewport_size({'width':1380,'height':950})
    p.get_by_role('button',name='打开 '+key).click()
    p.wait_for_selector('#charts svg')
    expect(p.locator('[data-profile]')).to_contain_text(key)
    clone = p.url.rstrip('/')
    assert clone != home
    compare(src, unpack(p.request.post(clone+'/local/export',headers=headers).body()))
    p.get_by_role('link',name='LLM 年表').click()
    p.wait_for_selector('#records tbody tr')
    assert p.locator('#records tbody tr').count()==5
    p.get_by_role('link',name='抽卡账本').click()
    p.select_option('#game',key)
    expect(p.locator('#total')).to_have_text('5')
    r=p.request.post(clone+'/local/pulls',headers=headers,data={'csv':csv.replace(key,key+'copy'),'commit':True})
    assert r.ok and r.json()['added']==6
    compare(src,unpack(p.request.post(home+'/local/export',headers=headers).body()))
    rid=max(x['id'] for x in src['revisions'])
    before=p.request.get(home+'/api/revisions/'+str(rid)+'/changes').json()
    assert before == p.request.get(clone+'/api/revisions/'+str(rid)+'/changes').json()
    cid=src['import_conflicts'][0]['id']
    assert p.request.get(home+'/api/import/conflicts/'+str(cid)).json()==p.request.get(clone+'/api/import/conflicts/'+str(cid)).json()
    assert not errors,errors
    print('PASS browser pulls, retry, isolation, backup, cancel, checksum, rollback, reuse rejection, restored chart, LLM and all',len(src),'tables')
    browser.close()
