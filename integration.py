"""Exercise a disposable offline Jellyfin, optionally including the real five-minute stability gate."""
import argparse
import atexit
import json
from pathlib import Path
import secrets
import subprocess
import time


def docker(*args):
    return subprocess.check_output(['docker', *args], text=True).strip()


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('image')
parser.add_argument('package', type=Path)
parser.add_argument('--stage', action='store_true')
parser.add_argument('--worker', action='store_true', help='Stage using a disposable SSH worker')
args = parser.parse_args()
plugin_id = '2c1aa690-6c8c-4b9a-8bdd-cd2ff573bb49'
config_route = 'Plugins/' + plugin_id + '/Configuration'
jobs_route = 'DvrCompression/Jobs'
test_route = 'DvrCompression/Workers/Test'
network = 'none'
if args.worker:
    network = 'dvr-' + secrets.token_hex(6)
    image = network + '-sshd'
    subprocess.run(['docker', 'build', '-t', image, '-'], text=True, check=True, input="""
FROM alpine:3.22
RUN apk add --no-cache openssh ffmpeg && adduser -D encode && passwd -d encode
CMD ["sh","-ec","ssh-keygen -A; exec /usr/sbin/sshd -D -e -o PasswordAuthentication=no -o KbdInteractiveAuthentication=no -o PermitRootLogin=no"]
""")
    atexit.register(docker, 'image', 'rm', image)
    docker('network', 'create', '--internal', network)
    atexit.register(docker, 'network', 'rm', network)
    worker_id = docker('run', '-d', '--rm', '--network', network, '--network-alias', 'worker', image)
    atexit.register(docker, 'rm', '-f', worker_id)
    docker('exec', worker_id, 'sh', '-ec',
           'mkdir -m 700 /home/encode/.ssh; ssh-keygen -q -t ed25519 -N "" -f /tmp/test_key; '
           'mv /tmp/test_key.pub /home/encode/.ssh/authorized_keys; chown -R encode:encode /home/encode/.ssh')
container = docker('run', '-d', '--rm', '--network', network,
                   '-v', f'{args.package.resolve()}:/package:ro', '--tmpfs', '/cache', '--tmpfs', '/config/data',
                   '--entrypoint', '/bin/sh', args.image, '-c',
                   'mkdir -p /config/plugins/DvrCompression && '
                   'cp /package/*.dll /config/plugins/DvrCompression/ && '
                   'exec /jellyfin/jellyfin')
token = ''


def execute(*cmd):
    return docker('exec', container, *cmd)


def api(route, payload=None, code=False):
    auth = f'MediaBrowser Client="DvrTest", Device="Test", DeviceId="local", Version="1", Token="{token}"'
    opts = ['-o', '/dev/null', '-w', '%{http_code}'] if code else ['-f']
    if payload is not None:
        opts.extend(['-H', 'Content-Type: application/json', '-d', json.dumps(payload)])
    return execute('curl', '-s', '--max-time', '30', '-H', 'Authorization: ' + auth, *opts,
                   'http://127.0.0.1:8096/' + route)


def connect_worker(config):
    key = subprocess.check_output(['docker', 'exec', worker_id, 'sh', '-ec', 'cat /tmp/test_key; rm /tmp/test_key'])
    subprocess.run(['docker', 'exec', '-i', container, 'sh', '-ec',
                    'umask 077; cat > /config/data/dvr-compression/test_key'], input=key, check=True)
    worker = dict(Name='test-worker', Host='worker', Port=22, User='encode', PrivateKeyPath='test_key',
                  HostKeySha256='', FfmpegPath='/usr/bin/ffmpeg', Threads=2, Enabled=True)
    key_path = '/config/data/dvr-compression/test_key'
    execute('chmod', '0644', key_path)
    unsafe = json.loads(api(test_route, worker))
    assert not unsafe['Reachable'] and '0600' in unsafe['Error'], unsafe
    execute('chmod', '0600', key_path)
    offered = json.loads(api(test_route, worker))
    assert not offered['Reachable'] and offered['Fingerprint'].startswith('SHA256:'), offered
    worker['HostKeySha256'] = 'SHA256:' + 'A' * 43
    refused = json.loads(api(test_route, worker))
    assert not refused['Reachable'] and refused['Fingerprint'] == offered['Fingerprint'], refused
    assert 'mismatched' in refused['Error'] and not refused.get('Version'), refused
    worker['HostKeySha256'] = offered['Fingerprint']
    connected = json.loads(api(test_route, worker))
    assert connected['Reachable'] and connected['Version'].startswith('ffmpeg version'), connected
    config.update(Workers=[worker], LocalFallbackHours=24)


def stage(config):
    root = '/config/data/livetv/recordings'
    path = root + '/Sample.ts'
    execute('mkdir', '-p', root)
    execute('/usr/lib/jellyfin-ffmpeg/ffmpeg', '-v', 'error', '-f', 'lavfi', '-i',
            'testsrc2=size=320x180:rate=30', '-f', 'lavfi', '-i', 'sine=frequency=440',
            '-t', '5', '-c:v', 'mpeg2video', '-c:a', 'ac3', '-f', 'mpegts', path)
    original = execute('sha256sum', path)
    timers = [dict(Id='test', RecordingPath=path, Status='Completed'),
              dict(Id='outside', RecordingPath='/config/data/outside.ts', Status='Completed')]
    execute('cp', path, '/config/data/outside.ts')
    execute('sh', '-c', 'printf "%s" "$1" > /config/data/livetv/timers.json', 'fixture', json.dumps(timers))
    config.update(Enabled=True, ReplaceOriginals=True, DelayHours=0)
    api(config_route, config)
    deadline = time.monotonic() + 420
    while time.monotonic() < deadline:
        rows = json.loads(api(jobs_route))
        if rows:
            job, = rows
            assert job['path'] == path and job['state'] != 'failed', job
            if job['state'] == 'staged':
                assert job['worker'] == ('test-worker' if args.worker else 'local') and job['progress'] == 100, job
                assert job['output_path'] == root + '/.Sample.compressed.mkv' and job['output_size'] > 0
                execute('test', '-s', job['output_path'])
                execute('test', '!', '-e', root + '/.Sample.partial.mkv')
                assert original == execute('sha256sum', path)
                return
        time.sleep(5)
    raise RuntimeError('No staged recording: ' + str(rows))


try:
    for attempt in range(60):
        try:
            if api('Startup/Configuration', code=True) == '200':
                break
        except subprocess.CalledProcessError:
            pass
        time.sleep(1)
    else:
        raise RuntimeError('Jellyfin failed to start')
    password = secrets.token_urlsafe(18)
    api('Startup/Configuration', dict(UICulture='en-US', MetadataCountryCode='US', PreferredMetadataLanguage='en'))
    api('Startup/User')
    api('Startup/User', dict(Name='tester', Password=password))
    api('Startup/Complete', {})
    assert api(jobs_route, code=True) in ('401', '403')
    token = json.loads(api('Users/AuthenticateByName', dict(Username='tester', Pw=password)))['AccessToken']
    assert 'DvrCompressionPage' in api('web/ConfigurationPage?name=DvrCompression')
    assert json.loads(api(jobs_route)) == []
    config = json.loads(api(config_route))
    assert not config['Enabled'] and not config['ReplaceOriginals']
    assert [config[k] for k in ('DelayHours', 'HealthTimeoutHours', 'LocalFallbackHours', 'LocalThreads')] == [24, 72, 12, 2]
    if args.worker:
        connect_worker(config)
    if args.stage or args.worker:
        stage(config)
    api('Users/New', dict(Name='viewer', Password=password))
    token = json.loads(api('Users/AuthenticateByName', dict(Username='viewer', Pw=password)))['AccessToken']
    assert api(jobs_route, code=True) == '403'
    assert api(test_route, {}, code=True) == '403'
    print('DVR Compression integration passed')
except Exception:
    print(docker('logs', '--tail', '50', container))
    raise
finally:
    docker('rm', '-f', container)
