"""Exercise the installed dashboard in Jellyfin Web: IMAGE PLUGIN_DIR [SCREENSHOT_DIR]."""
import argparse
from contextlib import closing
import os
from pathlib import Path
import secrets
import shutil
import sqlite3
import subprocess
import tempfile
import time

from playwright.sync_api import Error, expect, sync_playwright


CONFIG = '/Plugins/2c1aa690-6c8c-4b9a-8bdd-cd2ff573bb49/Configuration'
LABELS = dict(Name='Worker name', Host='Host', Port='SSH port', User='Username',
              PrivateKeyPath='Key filename', HostKeySha256='Host key (SHA256:…)',
              FfmpegPath='FFmpeg executable', Threads='Threads per job', MaxJobs='Maximum concurrent jobs')
STATES = ('replaced', 'skipped', 'queued')


def docker(*args):
    return subprocess.check_output(['docker', *args], text=True).strip()


def exercise(pw, base, directory, shots):
    api = pw.request.new_context(base_url=base, fail_on_status_code=True)
    for _ in range(60):
        try:
            api.get('/Startup/Configuration', timeout=2000)
            break
        except Error:
            time.sleep(1)
    else:
        raise RuntimeError('Jellyfin failed to start')

    password = secrets.token_urlsafe(18)
    api.post('/Startup/Configuration', data=dict(UICulture='en-US', MetadataCountryCode='US',
                                                  PreferredMetadataLanguage='en'))
    api.get('/Startup/User')
    api.post('/Startup/User', data=dict(Name='tester', Password=password))
    api.post('/Startup/Complete', data={})
    auth = 'MediaBrowser Client="DvrTest", Device="Test", DeviceId="web-fixture", Version="1"'
    token = api.post('/Users/AuthenticateByName', headers={'Authorization': auth},
                     data=dict(Username='tester', Pw=password)).json()['AccessToken']
    headers = {'Authorization': auth + ', Token="' + token + '"'}
    workers = [dict(Name=f'Worker {n} & "test"', Host=f'192.0.2.{n}', Port=2200+n, User=f'encoder{n}',
                    PrivateKeyPath=f'key{n}', HostKeySha256='SHA256:' + str(n)*43,
                    FfmpegPath=f'/opt/{n}/ffmpeg', Threads=4*n, MaxJobs=n, Enabled=False, CpuOnly=False)
               for n in (1, 2)]
    config = api.get(CONFIG, headers=headers).json()
    assert config['WorkerCpuLimit'] == config['WorkerGpuLimit'] == 10
    assert config['WorkerLoadCheckEnabled']
    config.update(Enabled=False, Workers=workers, DelayHours=17)
    api.post(CONFIG, headers=headers, data=config)
    db_path = directory / 'data/dvr-compression/jobs.db'
    with closing(sqlite3.connect(db_path.as_uri() + '?mode=rw', uri=True)) as db, db:
        assert db.execute('PRAGMA user_version').fetchone() == (3,)
        db.executemany("""INSERT INTO jobs(path,size,mtime,recorded_end,state,output_size)
                          VALUES(?,4096,1,'2026-01-01T00:00:00Z',?,?)""",
                       [(f'/recordings/{state}.ts', state, 2048 if state == 'replaced' else None)
                        for state in STATES])

    browser = pw.chromium.launch()
    for layout in ('modern', 'mobile-legacy'):
        check_layout(browser, web=base + '/web/index.html', layout=layout, password=password,
                     workers=workers, api=api, headers=headers, shots=shots)
    browser.close()


def check_layout(browser, web, layout, password, workers, api, headers, shots):
    config = api.get(CONFIG, headers=headers).json()
    page = browser.new_page(viewport={'width': 390, 'height': 844}, device_scale_factor=2)
    page.add_init_script(f"localStorage.setItem('layout', '{layout}')")
    page.set_default_timeout(15000)
    errors = []
    page.on('pageerror', lambda error: errors.append(str(error)))
    page.goto(web)
    # The login page can show this button briefly, then open the form itself and hide it again.
    page.locator('#txtManualName:visible, #loginPage .btnManual:visible').first.wait_for()
    for _ in range(15):
        if page.locator('#txtManualName').is_visible():
            break
        try:
            page.locator('#loginPage .btnManual').click(timeout=1000)
        except Exception:
            pass
    page.locator('#txtManualName').fill('tester')
    password_box = page.locator('#txtManualPassword')
    password_box.fill(password)
    password_box.press('Enter')
    page.wait_for_url('**#/home*')
    page.goto(web + '#/configurationpage?name=DvrCompression')
    # Navigating while the home view is still loading can make Jellyfin Web throw and never
    # fire viewshow. Load the page directly, as the Recording Health test does.
    page.reload()
    errors.clear()
    dashboard = page.locator('#DvrCompressionPage')
    panels = dashboard.locator('#dcWorkers .worker')
    save = dashboard.locator('button[type=submit]')
    status = dashboard.locator('form + [role=status]')
    slider = dashboard.get_by_role('slider', name='Worker busy threshold')

    def check_dashboard():
        expect(dashboard.locator('tbody tr')).to_have_count(3, timeout=15000)
        assert page.evaluate("localStorage.getItem('layout')") == layout
        assert page.locator('html').evaluate("el => el.classList.contains('layout-mobile')") == (layout == 'mobile-legacy')
        expect(status).not_to_contain_text('Could not')
        expect(save).to_be_enabled()
        expect(panels).to_have_count(2)
        expect(dashboard.locator('#dcDelay')).to_have_value('17')
        index = {75: 1, 50: 2, 10: 3}[config['WorkerCpuLimit']] if config['WorkerLoadCheckEnabled'] else 0
        expect(slider).to_have_value(str(index))
        expect(dashboard.locator('#dcLevels button')).to_have_text(['Off', 'Low', 'Medium', 'High'])
        for i, worker in enumerate(workers):
            panel = panels.nth(i)
            for key, label in LABELS.items():
                control = panel.locator(f'input[id$="{key}"]')
                expect(control).to_have_value(str(worker[key]))
                expect(control).to_have_attribute('aria-label', label)
                expect(panel.get_by_text(label, exact=True)).to_be_visible()
            expect(panel.locator('input[id$="Enabled"]')).not_to_be_checked()
            expect(panel.locator('input[id$="CpuOnly"]')).to_be_checked(checked=worker['CpuOnly'])
            expect(panel.get_by_text('Enabled', exact=True)).to_be_visible()
        for state in STATES:
            row = dashboard.locator('tbody tr').filter(has_text=f'/recordings/{state}.ts')
            expect(row.locator('td').nth(1)).to_have_text(state)
        assert not errors, errors

    check_dashboard()
    page.route('**/DvrCompression/Workers/Test*', lambda route: route.fulfill(
        json={'Reachable': True, 'Load': {'Cpu': 45, 'Gpu': 25}}))
    test_button = panels.first.get_by_role('button', name='Test', exact=True)
    test_result = panels.first.locator('p[role=status]')
    slider.press('Home')
    expect(slider).to_have_attribute('aria-valuetext', 'Off')
    expect(panels.first.locator('input[id$="CpuOnly"]')).to_be_disabled()
    with page.expect_request(lambda r: '/DvrCompression/Workers/Test' in r.url) as req:
        test_button.click()
    assert 'checkLoad=false' in req.value.url, req.value.url
    expect(test_result).to_contain_text('Load check off')
    for level, limit in [('Low', 75), ('Medium', 50), ('High', 10)]:
        slider.press('ArrowRight')
        expect(slider).to_have_attribute('aria-valuetext', f'{level} · ≤ {limit}%')
        test_button.click()
        expect(test_result).to_contain_text('CPU 45.0%, GPU 25% — ' + ('busy' if limit == 10 else 'within limit'))
    expect(panels.first.locator('input[id$="CpuOnly"]')).to_be_enabled()
    dashboard.locator('#dcAdd').click()
    expect(panels).to_have_count(3)
    expect(panels.last.locator('input[id$="MaxJobs"]')).to_have_value('1')
    panels.last.get_by_role('button', name='Remove').click()
    expect(panels).to_have_count(2)
    workers[1]['MaxJobs'] += 1
    workers[1]['CpuOnly'] = not workers[1]['CpuOnly']
    panels.last.get_by_text('CPU only (ignore GPU activity)', exact=True).click()
    panels.last.locator('input[id$="MaxJobs"]').fill(str(workers[1]['MaxJobs']))
    if layout == 'modern':
        config.update(WorkerCpuLimit=50, WorkerGpuLimit=50)
        dashboard.locator('#dcLevels').get_by_text('Medium', exact=True).click()
    else:
        config.update(WorkerLoadCheckEnabled=False)
        dashboard.locator('#dcLevels').get_by_text('Off', exact=True).click()
    save.click()
    expect(status).to_have_text('Settings saved.')
    saved = api.get(CONFIG, headers=headers).json()
    assert saved['Workers'] == workers and saved['DelayHours'] == 17, saved
    assert saved['WorkerCpuLimit'] == saved['WorkerGpuLimit'] == 50, saved
    assert saved['WorkerLoadCheckEnabled'] == config['WorkerLoadCheckEnabled'], saved
    page.reload()
    check_dashboard()
    if shots:
        shots.mkdir(parents=True, exist_ok=True)
        dashboard.locator('.loadSetting').screenshot(path=shots / ('threshold-' + layout + '.png'))
        panels.first.scroll_into_view_if_needed()
        page.screenshot(path=shots / ('workers-' + layout + '.png'))
    page.close()
    assert not errors, errors


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('image')
    parser.add_argument('package', type=Path)
    parser.add_argument('screenshots', type=Path, nargs='?')
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as temp:
        directory = Path(temp).resolve()
        plugin = directory / 'plugins/DvrCompression'
        plugin.mkdir(parents=True)
        for dll in args.package.glob('*.dll'):
            shutil.copyfile(dll, plugin / dll.name)
        assert (plugin / 'Jellyfin.Plugin.DvrCompression.dll').is_file(), args.package
        container = docker('run', '-d', '--rm', '-p', '127.0.0.1::8096', '--user',
                           f'{os.getuid()}:{os.getgid()}', '-e', 'HOME=/config',
                           '-v', f'{directory}:/config', '--tmpfs', '/cache:mode=1777', args.image)
        try:
            port = docker('port', container, '8096/tcp').split(':')[-1]
            with sync_playwright() as pw:
                exercise(pw, 'http://127.0.0.1:' + port, directory, args.screenshots)
            print('Jellyfin Web dashboard passed')
        finally:
            subprocess.run(['docker', 'rm', '-f', container], check=False)


if __name__ == '__main__':
    main()
