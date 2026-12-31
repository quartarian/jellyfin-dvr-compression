"""Exercise a disposable offline Jellyfin, optionally including the real five-minute stability gate."""
import argparse
import atexit
import json
from pathlib import Path
import secrets
import sqlite3
import subprocess
from tempfile import TemporaryDirectory
import time


def docker(*args):
    return subprocess.check_output(['docker', *args], text=True).strip()


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('image')
parser.add_argument('package', type=Path)
parser.add_argument('--stage', action='store_true')
parser.add_argument('--worker', action='store_true', help='Exercise parallel encodes and isolated crashes on a disposable SSH worker')
parser.add_argument('--worker-case', choices=['defer', 'outage'], help='Exercise pre-encode deferrals or worker loss')
parser.add_argument('--throughput', action='store_true', help='Benchmark a 1 GiB plugin upload to the test sshd')
parser.add_argument('--replace', action='store_true', help='Replace a captioned recording in a real library')
parser.add_argument('--versions', action='store_true', help='Verify refusal for a linked version group')
parser.add_argument('--layouts', action='store_true', help='Replace recordings in mixed-content DVR folders')
args = parser.parse_args()
if args.worker_case:
    if args.replace or args.stage or args.layouts or args.versions:
        parser.error('--worker-case is a separate staging test')
    args.worker = True
if args.layouts:
    if args.worker or args.versions or args.stage:
        parser.error('--layouts requires local replacement')
    args.replace = True
if args.versions:
    if args.worker or args.replace or args.stage:
        parser.error('--versions is a separate replacement safety test')
    args.replace = True
plugin_id = '2c1aa690-6c8c-4b9a-8bdd-cd2ff573bb49'
config_route = 'Plugins/' + plugin_id + '/Configuration'
jobs_route = 'DvrCompression/Jobs'
test_route = 'DvrCompression/Workers/Test'
benchmark_route = 'DvrCompression/Workers/Throughput'
parallel = args.worker and not args.replace and not args.worker_case
playback = args.worker and args.replace
network = 'none'
if args.worker or args.throughput:
    network = 'dvr-' + secrets.token_hex(6)
    image = network + '-sshd'
    subprocess.run(['docker', 'build', '-t', image, '-'], text=True, check=True, input="""
# FFmpeg 7.1. Alpine 3.22's 6.1.2 segfaults decoding captioned HEVC.
FROM debian:trixie-slim
RUN apt-get update && apt-get install -y --no-install-recommends openssh-server ffmpeg && useradd -m -s /bin/sh encode && passwd -d encode
CMD ["sh","-ec","mkdir -p /run/sshd; ssh-keygen -A; exec /usr/sbin/sshd -D -e -o PasswordAuthentication=no -o KbdInteractiveAuthentication=no -o PermitRootLogin=no"]
""")
    atexit.register(docker, 'image', 'rm', image)
    docker('network', 'create', '--internal', network)
    atexit.register(docker, 'network', 'rm', network)
    sys_class = TemporaryDirectory()
    atexit.register(sys_class.cleanup)
    Path(sys_class.name).chmod(0o755)
    worker_id = docker('run', '-d', '--network', network, '--network-alias', 'worker',
                       '-v', f'{sys_class.name}:/sys/class:ro', image)
    atexit.register(docker, 'rm', '-f', worker_id)
    # Hide the host's real DRM cards. Simulate a busy video encoder with idle compute.
    gpu_probe = """#!/bin/sh
set -eu
touch /tmp/load-checked
test "$1" = --query-gpu=utilization.gpu,utilization.encoder,utilization.decoder
test "$2" = --format=csv,noheader,nounits
test -f /tmp/gpu
load=$(cat /tmp/gpu)
if test -f /tmp/count; then
    n=$(($(cat /tmp/count) + 1))
    echo "$n" > /tmp/count
    # The first pair is the claim check, the second is the pre-encode check.
    case "$n" in 3|4) load=100 ;; esac
fi
echo "0, $load, 0"
"""
    docker('exec', worker_id, 'sh', '-ec',
           'printf "%s" "$1" > /usr/bin/nvidia-smi; chmod 755 /usr/bin/nvidia-smi; echo 100 > /tmp/gpu; '
           'chown encode /tmp/gpu', 'fixture', gpu_probe)
    docker('exec', worker_id, 'sh', '-ec',
           'mkdir -m 700 /home/encode/.ssh; ssh-keygen -q -t ed25519 -N "" -f /tmp/test_key; '
           'mv /tmp/test_key.pub /home/encode/.ssh/authorized_keys; chown -R encode:encode /home/encode/.ssh')
    if args.worker:
        # Identify each pipe by its actual bytes, independent of slot/start order.
        # Abort the exec'd shell itself, not a child whose signal becomes status 134.
        wrapper = """#!/bin/sh
set -eu
case " $* " in
  *" libx265 "*)
    ulimit -c 0
    header=$(mktemp)
    head -c 32768 > "$header"
    hash=$(sha256sum "$header" | cut -d' ' -f1)
    role=$(cat "/tmp/$hash")
    case " $* " in
      *" -a53cc 1 "*) embed=1 ;;
      *" -a53cc 0 "*) embed=0 ;;
      *) exit 41 ;;
    esac
    echo "$embed" >> "/tmp/$role.runs"
    case "$role:$embed" in
      healthy:1)
        echo $$ > /tmp/healthy.pid
        cat "$header" - | /usr/bin/ffmpeg -readrate 0.2 "$@"
        exit $? ;;
      damaged:1)
        for i in $(seq 1 60); do
            test -s /tmp/healthy.pid && break
            sleep 1
        done
        sleep 1
        kill -0 "$(cat /tmp/healthy.pid)"
        touch /tmp/overlap
        kill -ABRT $$ ;;
      damaged:0)
        echo 100 > /tmp/gpu
        cat "$header" - | /usr/bin/ffmpeg "$@"
        exit $? ;;
      persistent:*) kill -ABRT $$ ;;
      filter:1)
        echo 'Error reinitializing filters!' >&2
        exit 222 ;;
      *) exit 42 ;;
    esac ;;
esac
exec /usr/bin/ffmpeg "$@"
"""
        if playback or args.worker_case == 'outage':
            # Stretch the actual encode across multiple scheduler ticks, not the
            # health probe or the subsequent verification decode.
            wrapper = """#!/bin/sh
case " $* " in
  *" libx265 "*) exec /usr/bin/ffmpeg -readrate 0.1 "$@" ;;
esac
exec /usr/bin/ffmpeg "$@"
"""
        if args.worker_case == 'defer':
            wrapper = """#!/bin/sh
case " $* " in
  *" libx265 "*)
    echo attempt >> /tmp/encodes
    echo 100 > /tmp/gpu
    ulimit -c 0
    kill -ABRT $$ ;;
esac
exec /usr/bin/ffmpeg "$@"
"""
        docker('exec', worker_id, 'sh', '-ec',
               'printf "%s" "$1" > /tmp/test-ffmpeg; chmod 755 /tmp/test-ffmpeg', 'fixture', wrapper)
container = docker('run', '-d', '--rm', '--network', network,
                   '-e', 'DVR_COMPRESSION_BENCHMARK=' + ('1' if args.throughput else '0'),
                   '-v', f'{args.package.resolve()}:/package:ro', '--tmpfs', '/cache', '--tmpfs', '/config/data',
                   '--entrypoint', '/bin/sh', args.image, '-c',
                   'mkdir -p /config/plugins/DvrCompression && '
                   'cp /package/*.dll /config/plugins/DvrCompression/ && '
                   'exec /jellyfin/jellyfin')
token = ''


def execute(*cmd):
    return docker('exec', container, *cmd)


def api(route, payload=None, code=False):
    auth = 'MediaBrowser Client="DvrTest", Device="Test", DeviceId="local", Version="1"'
    if token:
        auth += f', Token="{token}"'
    opts = ['-o', '/dev/null', '-w', '%{http_code}'] if code else ['-f']
    if payload is not None:
        opts.extend(['-H', 'Content-Type: application/json', '-d', json.dumps(payload)])
    return execute('curl', '-s', '--max-time', '190' if route in (benchmark_route, 'Library/Refresh') else '30',
                   '-H', 'Authorization: ' + auth, *opts,
                   'http://127.0.0.1:8096/' + route)


def connect_worker(config):
    key = subprocess.check_output(['docker', 'exec', worker_id, 'sh', '-ec', 'cat /tmp/test_key; rm /tmp/test_key'])
    subprocess.run(['docker', 'exec', '-i', container, 'sh', '-ec',
                    'umask 077; cat > /config/data/dvr-compression/test_key'], input=key, check=True)
    worker = dict(Name='test-worker', Host='worker', Port=22, User='encode', PrivateKeyPath='test_key',
                  HostKeySha256='', FfmpegPath='/tmp/test-ffmpeg' if args.worker else '/usr/bin/ffmpeg',
                  Threads=2, MaxJobs=2 if parallel or args.worker_case == 'outage' else 1, Enabled=True)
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
    assert connected['UploadCipher'] == 'aes128-gcm@openssh.com', connected
    assert connected['Load']['Gpu'] == 100 and 0 <= connected['Load']['Cpu'] <= 100, connected
    if parallel:
        docker('exec', worker_id, 'rm', '/tmp/gpu')
        missing = json.loads(api(test_route, worker))
        assert missing['Reachable'] and not missing.get('Load'), missing
        cpu = json.loads(api(test_route, dict(worker, CpuOnly=True)))
        assert cpu['Load'].get('Gpu') is None and 0 <= cpu['Load']['Cpu'] <= 100, cpu
        # A failing NVIDIA utility must not override a valid AMD reading.
        device = Path(sys_class.name) / 'drm/card1/device'
        device.mkdir(parents=True)
        (device / 'vendor').write_text('0x1002\n')
        (device / 'gpu_busy_percent').write_text('7\n')
        amd = json.loads(api(test_route, worker))
        assert amd['Load']['Gpu'] == 7, amd
        device.parent.rename(Path(sys_class.name) / 'hidden')
        docker('exec', '-u', 'encode', worker_id, 'sh', '-ec', 'echo 100 > /tmp/gpu')
    if args.throughput:
        result = json.loads(api(benchmark_route, worker))
        assert result['Bytes'] == 1 << 30 and result['Seconds'] > 0, result
        rate = result['Bytes'] / result['Seconds']
        print(f"SSH.NET 1 GiB upload in {result['Seconds']:.2f}s: {rate/1e6:.1f} MB/s "
              f"({rate/2**20:.1f} MiB/s); up={result['UploadCipher']}, down={result['DownloadCipher']}")
    if args.worker:
        config.update(Workers=[worker], LocalFallbackHours=24 if playback else 0, WorkerCpuLimit=100, WorkerGpuLimit=99)
        if playback:
            # Off must bypass sampling at claim and before encoding even at 100% GPU.
            config['WorkerLoadCheckEnabled'] = False
            docker('exec', worker_id, 'rm', '/tmp/load-checked')
            test = json.loads(api(test_route + '?checkLoad=false', worker))
            assert test['Reachable'] and not test.get('Load'), test
        elif not parallel:
            docker('exec', '-u', 'encode', worker_id, 'sh', '-ec', 'echo 0 > /tmp/gpu')
        if args.worker_case == 'defer':
            docker('exec', '-u', 'encode', worker_id, 'sh', '-ec', 'echo 0 > /tmp/count')


def captioned_video(path, *mux_options):
    # FFmpeg cannot author 608 text from SRT. Insert a small CC1 pop-on caption
    # immediately before slice 1 of the corresponding MPEG-2 pictures (no B frames).
    ffmpeg = '/usr/lib/jellyfin-ffmpeg/ffmpeg'
    raw = subprocess.check_output(['docker', 'exec', container, ffmpeg, '-v', 'error',
                                   '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=30',
                                   '-t', '5', '-c:v', 'mpeg2video', '-bf', '0', '-f', 'mpeg2video', '-'])
    first_slice = b'\x00\x00\x01\x01'
    head, *pictures = raw.split(first_slice)
    assert len(pictures) == 150
    pairs = {3: (0x14, 0x20), 5: (0x14, 0x60), 7: b'HI', 9: (0x14, 0x2f), 100: (0x14, 0x2c)}
    data = bytearray(head)
    for n, picture in enumerate(pictures):
        if n in pairs:
            data.extend(b'\x00\x00\x01\xb2GA94\x03\x41\xff\xfc')
            data.extend(c if c.bit_count() % 2 else c | 0x80 for c in pairs[n])
            data.append(0xff)
        data.extend(first_slice + picture)
    subprocess.run(['docker', 'exec', '-i', container, ffmpeg, '-v', 'error', '-f', 'mpegvideo', '-i', 'pipe:0',
                    '-f', 'lavfi', '-i', 'sine=frequency=440', '-t', '5', '-c:v', 'mpeg2video', '-a53cc', '1',
                    '-c:a', 'ac3', *mux_options, '-f', 'mpegts', path], input=data, check=True)


def library_items():
    query = 'Items?userId=' + admin + '&recursive=true&fields=Path&enableUserData=true'
    return json.loads(api(query))['Items']


def library_item(path):
    for attempt in range(60):
        matches = [item for item in library_items() if item.get('Path') == path]
        if matches:
            assert len(matches) == 1, matches
            return matches[0]
        time.sleep(1)
    raise RuntimeError('Not indexed: ' + path)


def damage_ac3(path):
    # Keep TS continuity, PES timestamps, AC-3 sync and frame size intact. Damage
    # one frame's coded audio blocks, so stream copy preserves the bad frame.
    data = bytearray(subprocess.check_output(['docker', 'exec', container, 'cat', path]))
    for pos in range((len(data) // 376) * 188, len(data), 188):
        packet = data[pos:pos + 188]
        assert packet[0] == 0x47
        pid = ((packet[1] & 31) << 8) | packet[2]
        if pid != 257 or not packet[1] & 0x40 or not packet[3] & 0x10:
            continue
        pes = 5 + packet[4] if packet[3] & 0x20 else 4
        if packet[pes:pes + 3] != b'\x00\x00\x01':
            continue
        frame = pes + 9 + packet[pes + 8]
        if packet[frame:frame + 2] == b'\x0b\x77' and frame + 80 <= 188:
            data[pos + frame + 8:pos + frame + 80] = bytes(72)
            break
    else:
        raise RuntimeError('No AC-3 frame start found')
    subprocess.run(['docker', 'exec', '-i', container, 'sh', '-c', 'cat > "$1"', 'fixture', path],
                   input=data, check=True)
    decoded = subprocess.run(['docker', 'exec', container, '/usr/lib/jellyfin-ffmpeg/ffmpeg',
                              '-v', 'warning', '-err_detect', 'crccheck', '-i', path, '-map', '0:a:0',
                              '-f', 'null', '-'], capture_output=True, text=True, check=True)
    assert 'crc mismatch' in decoded.stderr.lower(), decoded.stderr


health_db = '/config/data/recording-health/reports.db'


def seed_health(recordings):
    # v5 corrected capture statuses; its tables are the same as v4.
    with TemporaryDirectory() as tmp:
        file = Path(tmp) / 'reports.db'
        db = sqlite3.connect(file)
        with db:
            db.executescript(Path(__file__).with_name('tests').joinpath('Unit/HealthV4.sql').read_text())
            db.execute('PRAGMA user_version=5')
            for capture, (path, item_id) in enumerate(recordings.items(), 7):
                size = int(execute('stat', '-c', '%s', path))
                db.execute("INSERT INTO recordings VALUES(?,?,?,'2021-01-01','dvr')", (item_id, path, size))
                db.execute("INSERT INTO scans VALUES(?,'decode','{}')", (item_id,))
                db.execute("INSERT INTO damage VALUES(?,2,3,4,5,6)", (item_id,))
                db.execute("""INSERT INTO captures(capture_id,timer_id,path,started_at,status,item_id,size)
                              VALUES(?,'test',?,'2021-01-01','completed',?,?)""", (capture, path, item_id, size))
                db.execute('INSERT INTO samples(capture_id,t,state) VALUES(?,1,2)', (capture,))
        db.close()
        execute('mkdir', '-p', str(Path(health_db).parent))
        subprocess.run(['docker', 'exec', '-i', container, 'sh', '-ec', 'cat > "$1"', 'fixture', health_db],
                       input=file.read_bytes(), check=True)


def check_health(item_id, path, size):
    with TemporaryDirectory() as tmp:
        file = Path(tmp) / 'reports.db'
        file.write_bytes(subprocess.check_output(['docker', 'exec', container, 'cat', health_db]))
        db = sqlite3.connect(file)
        assert db.execute('PRAGMA user_version').fetchone() == (5,)
        assert not db.execute('PRAGMA foreign_key_check').fetchall()
        assert db.execute("""SELECT r.item_id,r.path,r.size,c.path,c.size,d.blocks,s.state
                             FROM recordings r JOIN scans USING(item_id) JOIN damage d USING(item_id)
                             JOIN captures c USING(item_id) JOIN samples s USING(capture_id)
                             WHERE r.item_id=?""", (item_id,)).fetchall() == [
                                 (item_id, path, size, path, size, 3, 2)]
        db.close()


def layouts(config):
    root = Path('/config/data/livetv/recordings')
    single = root / 'Morning News/Morning News 2026_12_22_08_00_00.ts'
    recordings = [single, root / 'Daily News/Daily News 2026_12_21_08_00_00.ts',
                  root / 'Daily News/Daily News 2026_12_22_08_00_00.ts',
                  root / 'Garden Show/Season 1/Garden Show S01E02.ts',
                  root / 'Loose Show/Loose Show S01E03.ts']
    for file in recordings:
        execute('mkdir', '-p', str(file.parent))
        if file == single:
            captioned_video(str(file))
        else:
            execute('cp', str(single), str(file))
    execute('sh', '-ec', 'echo "<tvshow><title>Loose Show</title></tvshow>" > "$1"',
            'fixture', str(root / 'Loose Show/tvshow.nfo'))
    api('Library/VirtualFolders?name=Recordings&refreshLibrary=true',
        dict(LibraryOptions=dict(PathInfos=[dict(Path=str(root))])))
    timers, ids, history = [], {}, {}
    for n, file in enumerate(recordings, 1):
        path = str(file)
        old = library_item(path)
        if file == single:
            assert old['Type'] == 'Movie' and not any(i.get('Path') == str(file.parent) for i in library_items()), old
        else:
            parent = library_item(str(file.parent))
            assert parent['Type'] == ['Folder', 'Folder', 'Season', 'Series'][n - 2], parent
            if n >= 4:
                assert old['Type'] == 'Episode', old
        ids[path] = old['Id']
        api('UserItems/' + old['Id'] + '/UserData?userId=' + admin,
            dict(Played=True, IsFavorite=True, PlayCount=n, PlaybackPositionTicks=n * 5000000,
                 LastPlayedDate='2025-01-01T00:00:00Z'))
        data = library_item(path)['UserData']
        assert data['Played'] and data['IsFavorite'] and data['PlaybackPositionTicks'] == n * 5000000, data
        history[path] = data
        timers.append(dict(Id=str(n), RecordingPath=path, Status='Completed', EndDate='2021-01-01T00:00:00Z'))
    seed_health(ids)
    execute('sh', '-ec', 'printf "%s" "$1" > /config/data/livetv/timers.json', 'fixture', json.dumps(timers))
    config.update(Enabled=True, ReplaceOriginals=True, DelayHours=0, CompressRecordedAfter='2021-01-01T00:00:00Z')
    api(config_route, config)
    deadline = time.monotonic() + 660
    while time.monotonic() < deadline:
        rows = json.loads(api(jobs_route))
        assert not any(j['state'] in ('failed', 'replace_failed') for j in rows), rows
        if len(rows) == len(ids) and all(j['state'] == 'replaced' for j in rows):
            break
        time.sleep(5)
    else:
        raise RuntimeError('Layout replacement timed out: ' + str(rows))
    assert {j['path'] for j in rows} == set(ids)
    # Check the publisher's own reconciliation before a full scan can mask a failure.
    for refresh in (False, True):
        if refresh:
            api('Library/Refresh', {})
        items = library_items()
        for job in rows:
            path = job['path']
            final = path[:-3] + '.mkv'
            execute('test', '!', '-e', path)
            execute('test', '-s', final)
            assert not any(i.get('Path') == path for i in items), items
            assert api('Items/' + ids[path] + '?userId=' + admin, code=True) == '404'
            matches = [i for i in items if i.get('Path') == final]
            assert len(matches) == 1 and matches[0]['Id'] == job['new_item_id'], (job, matches)
            if path == str(single):
                assert not any(i.get('Path') == str(single.parent) for i in items), items
            for key in ('Played', 'IsFavorite', 'PlayCount', 'PlaybackPositionTicks', 'LastPlayedDate'):
                assert matches[0]['UserData'].get(key) == history[path].get(key), (key, history[path], matches)
            check_health(job['new_item_id'], final, job['output_size'])


def stage(config):
    root = '/config/data/livetv/recordings'
    path = root + ("/O'Brien, DVR [1].ts" if args.replace else '/Sample.ts')
    execute('mkdir', '-p', root)
    if args.replace:
        captioned_video(path)
        if args.versions:
            sibling = root + '/Other version.ts'
            execute('cp', path, sibling)
        if playback:
            movie = root + '/Unrelated movie.ts'
            execute('cp', path, movie)
        api('Library/VirtualFolders?name=Recordings&collectionType=homevideos&refreshLibrary=true',
            dict(LibraryOptions=dict(PathInfos=[dict(Path=root)])))
        old = library_item(path)
        api('UserPlayedItems/' + old['Id'] + '?userId=' + admin, {})
        api('UserFavoriteItems/' + old['Id'] + '?userId=' + admin, {})
        before = library_item(path)['UserData']
        assert before['Played'] and before['IsFavorite']
        seed_health({path: old['Id']})
        if args.versions:
            other = library_item(sibling)
            assert api('Videos/MergeVersions?ids=' + old['Id'] + ',' + other['Id'], {}, code=True) == '204'
        if playback:
            movie_id = library_item(movie)['Id']
            playing = dict(ItemId=movie_id, MediaSourceId=movie_id, PlaySessionId=secrets.token_hex(16),
                           PlayMethod='DirectPlay', PositionTicks=0, CanSeek=True, IsPaused=False)
            started = stopped = False
            staged_at = None
    else:
        execute('/usr/lib/jellyfin-ffmpeg/ffmpeg', '-v', 'error', '-f', 'lavfi', '-i',
                'testsrc2=size=320x180:rate=30', '-f', 'lavfi', '-i', 'sine=frequency=440',
                '-t', '5', '-c:v', 'mpeg2video', '-c:a', 'ac3', '-ar', '48000', '-b:a', '192k',
                '-streamid', '1:257', '-f', 'mpegts', path)
        if args.stage:
            damage_ac3(path)
    originals = {path: execute('sha256sum', path)}
    historical = root + '/Historical.ts'
    execute('cp', path, historical)  # Recent mtime must not override an older timer end.
    timers = [dict(Id='historical', RecordingPath=historical, Status='Completed', EndDate='2020-12-31T23:59:59Z'),
              dict(Id='test', RecordingPath=path, Status='Completed', EndDate='2021-01-01T00:00:00Z'),
              dict(Id='outside', RecordingPath='/config/data/outside.ts', Status='Completed')]
    if parallel:
        second = root + '/Second.ts'
        persistent = root + '/Persistent.ts'
        filter_error = root + '/Filter.ts'
        failures = {persistent: (2, 'ABRT'), filter_error: (1, 'Error reinitializing filters')}
        warning = 'captions not embedded: damaged caption data'
        for role, recording, service in [('healthy', path, 1), ('damaged', second, 2),
                                         ('persistent', persistent, 3), ('filter', filter_error, 4)]:
            if recording != path:
                # Larger than the SSH window: the dead receiver leaves stdin blocked.
                captioned_video(recording, '-muxrate', '16000000', '-mpegts_service_id', str(service))
                originals[recording] = execute('sha256sum', recording)
                timers.append(dict(Id=role, RecordingPath=recording, Status='Completed', EndDate='2021-01-01T00:00:00Z'))
            digest = execute('sh', '-ec', 'head -c 32768 "$1" | sha256sum', 'fixture', recording).split()[0]
            docker('exec', worker_id, 'sh', '-ec', 'echo "$1" > "/tmp/$2"', 'fixture', role, digest)
    if args.worker_case:
        for i in range(1 if args.worker_case == 'defer' else 2):
            extra = root + f'/Other{i}.ts'
            execute('cp', path, extra)
            originals[extra] = execute('sha256sum', extra)
            timers.append(dict(Id=f'extra{i}', RecordingPath=extra, Status='Completed', EndDate='2021-01-01T00:00:00Z'))
    execute('cp', path, '/config/data/outside.ts')
    execute('sh', '-c', 'printf "%s" "$1" > /config/data/livetv/timers.json', 'fixture', json.dumps(timers))
    config.update(Enabled=True, ReplaceOriginals=args.replace, DelayHours=0, CompressRecordedAfter='2021-01-01T00:00:00Z')
    api(config_route, config)
    deadline = time.monotonic() + 510
    waiting_for_gpu = parallel
    checked_active = disconnected = False
    queued_since = None
    while time.monotonic() < deadline:
        rows = json.loads(api(jobs_route))
        if waiting_for_gpu and rows:
            assert all(j['state'] == 'queued' and j['attempts'] == 0 for j in rows), rows
            queued_since = queued_since or time.monotonic()
            if time.monotonic() - queued_since >= 20:
                docker('exec', '-u', 'encode', worker_id, 'sh', '-ec', 'echo 0 > /tmp/gpu')
                waiting_for_gpu = False
        if parallel and not checked_active and any(j['path'] == second and j['state'] == 'staged' for j in rows):
            assert all(j['state'] == 'queued' and j['attempts'] == 0 for j in rows if j['path'] in failures), rows
            if any(j['path'] == path and j['state'] == 'staged' for j in rows):
                assert docker('exec', worker_id, 'cat', '/tmp/gpu') == '100'
                docker('exec', '-u', 'encode', worker_id, 'sh', '-ec', 'echo 0 > /tmp/gpu')
                checked_active = True
        if args.worker_case:
            assert not any(j['state'] == 'failed' for j in rows), rows
            if args.worker_case == 'defer':
                deferred = [j for j in rows if j['state'] == 'queued' and 'Waiting for idle worker' in (j['error'] or '')]
                if len(deferred) == 2:
                    first, retry = sorted(deferred, key=lambda j: j['attempts'])
                    assert first['attempts'] == 0 and retry['attempts'] == 1, rows
                    assert json.loads(retry['decision_json'])['captionWarning'] == retry['captions'], retry
                    assert docker('exec', worker_id, 'cat', '/tmp/encodes') == 'attempt'
                    for j in deferred:
                        execute('test', '!', '-e', root + '/.' + Path(j['path']).stem + '.partial.mkv')
                    return
            elif not disconnected and sum(j['state'] == 'encoding' for j in rows) == 2:
                docker('stop', '-t', '1', worker_id)
                disconnected = True
            elif disconnected and any(j['worker'] == 'local' and j['state'] == 'staged' for j in rows):
                interrupted = [j for j in rows if j['state'] == 'queued' and j['attempts'] == 0]
                assert len(interrupted) == 2 and all('unavailable' in j['error'] for j in interrupted), rows
                return
            time.sleep(2)
            continue
        assert all(row['path'] != historical for row in rows), rows
        for job in rows:
            assert job['recorded_end'].startswith('2021-01-01T00:00:00'), job
            if job['state'] in ('staged', 'replaced', 'replace_failed'):
                decision = json.loads(job['decision_json'])
                assert decision['input']['ClosedCaptions'] == (args.replace or (parallel and job['path'] == second)), decision
                assert decision['videoFrames'] >= .9 * decision['expectedFrames'] > 0, decision
                assert len(decision['samples']) == 4
                for sample in decision['samples']:
                    assert sum(sample[k] for k in ('Tff', 'Bff', 'Progressive', 'Undetermined')) > 0, sample
            if args.versions:
                assert job['path'] == path and job['state'] not in ('replacing', 'replaced'), job
                if job['state'] == 'replace_failed':
                    assert 'alternate library version' in job['error'], job
                    assert execute('sha256sum', path) == originals[path]
                    execute('test', '-s', sibling)
                    execute('test', '-s', job['output_path'])
                    execute('test', '!', '-e', path[:-3] + '.mkv')
                    check_health(old['Id'], path, job['size'])
                    return
            if parallel and job['path'] in failures:
                attempts, message = failures[job['path']]
                assert job['state'] in ('queued', 'probing', 'encoding', 'failed') and job['attempts'] <= attempts, job
                if job['state'] == 'failed':
                    assert job['attempts'] == attempts and message in job['error'] and len(job['error']) < 120, job
                    if job['path'] == persistent:
                        assert warning in job['captions'] and json.loads(job['decision_json'])['captionWarning'] == warning
                    assert execute('sha256sum', job['path']) == originals[job['path']]
                    execute('test', '!', '-e', job['path'][:-3] + '.mkv')
                    for suffix in ('.partial.mkv', '.compressed.mkv'):
                        execute('test', '!', '-e', root + '/.' + Path(job['path']).stem + suffix)
                continue
            assert job['path'] in originals and job['state'] not in ('failed', 'replace_failed'), job
            if playback:
                assert job['attempts'] <= 1, job
                if job['state'] == 'encoding' and not started:
                    assert job['worker'] == 'test-worker', job
                    api('Sessions/Playing', playing)
                    started = True
                if started and not stopped:
                    assert job['attempts'] == 1 and job['state'] in ('encoding', 'verifying', 'staged'), job
                    api('Sessions/Playing/Progress', playing)
                    assert any((s.get('NowPlayingItem') or {}).get('Id') == movie_id
                               for s in json.loads(api('Sessions')))
                    assert execute('sha256sum', path) == originals[path]
                    execute('test', '!', '-e', path[:-3] + '.mkv')
                    if job['state'] == 'staged':
                        assert job['publish_intent'] == 1 and json.loads(job['decision_json'])['videoDecoder'] == 'test-worker'
                        execute('test', '-s', job['output_path'])
                        staged_at = staged_at or time.monotonic()
                        if time.monotonic() - staged_at >= 20:
                            api('Sessions/Playing/Stopped', playing)
                            stopped = True
            if job['state'] == 'replaced':
                if playback:
                    assert started and stopped and job['attempts'] == 1, job
                    docker('exec', worker_id, 'test', '!', '-e', '/tmp/load-checked')
                final = path[:-3] + '.mkv'
                assert args.replace and job['output_path'] == final and job['captions'] == 'SRT verified', job
                execute('test', '-s', final)
                execute('test', '!', '-e', path)
                item = library_item(final)
                assert item['Id'] != old['Id'] and item['UserData']['Played'], item
                # Force pruning of the missing TS; checking before the rescan alone
                # would miss an MKV indexed as a dependent of the old item.
                api('Library/Refresh', {})
                for _ in range(60):  # The request can return before the scan has pruned the old item.
                    gone = api('Items/' + old['Id'] + '?userId=' + admin, code=True)
                    if gone == '404':
                        break
                    time.sleep(1)
                assert gone == '404', gone
                refreshed = library_item(final)
                assert refreshed['Id'] == item['Id'] == job['new_item_id'], refreshed
                for key in ('Played', 'IsFavorite', 'PlayCount', 'PlaybackPositionTicks', 'LastPlayedDate'):
                    assert refreshed['UserData'].get(key) == before.get(key), (key, before, refreshed)
                check_health(item['Id'], final, job['output_size'])
                assert json.loads(api('DvrCompression/SavedBytes')) == job['saved_bytes'] == job['size'] - job['output_size']
                text = execute('/usr/lib/jellyfin-ffmpeg/ffmpeg', '-v', 'error', '-i', final, '-map', '0:s:0', '-f', 'srt', '-')
                assert 'HI' in text, text
                return
            if job['state'] == 'staged' and not args.replace:
                assert decision['videoDecoder'] == ('test-worker' if args.worker else 'local'), decision
                assert decision['videoFrames'] > 0 and not decision['videoDecodeError'], decision
                if args.stage and job['path'] == path:
                    assert decision['audioDecodeWarnings'] > 0, decision
                    assert decision['outputTracks'][0]['Codec'] == 'ac3' and decision['outputTracks'][0]['Packets'] > 0
                assert json.loads(api('DvrCompression/SavedBytes')) == 0
                if parallel and job['path'] == second:
                    assert job['attempts'] == 2 and job['captions'] == 'SRT verified; ' + warning, job
                    assert decision['captionWarning'] == warning
                    text = execute('/usr/lib/jellyfin-ffmpeg/ffmpeg', '-v', 'error', '-i', job['output_path'],
                                   '-map', '0:s:0', '-f', 'srt', '-')
                    assert 'HI' in text, text
                else:
                    assert job['captions'] == 'none' and job['attempts'] == 1, job
                stem = root + '/.' + Path(job['path']).stem
                assert job['progress'] == 100, job
                assert job['output_path'] == stem + '.compressed.mkv' and job['output_size'] > 0
                execute('test', '-s', job['output_path'])
                execute('test', '!', '-e', stem + '.partial.mkv')
                assert originals[job['path']] == execute('sha256sum', job['path'])
        if not args.replace and len(rows) == len(originals) and all(
                j['state'] == ('failed' if parallel and j['path'] in failures else 'staged') for j in rows):
            assert {j['path'] for j in rows} == set(originals)
            expected = {'test-worker#1', 'test-worker#2'} if parallel else {'local'}
            assert {j['worker'] for j in rows} == expected, rows
            if parallel:
                assert checked_active
                docker('exec', worker_id, 'test', '-e', '/tmp/overlap')
                for role, runs in [('healthy', ['1']), ('damaged', ['1', '0']), ('persistent', ['1', '0']), ('filter', ['1'])]:
                    assert docker('exec', worker_id, 'cat', f'/tmp/{role}.runs').splitlines() == runs, rows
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
    assert api('Startup/User', code=True) in ('401', '403')
    assert json.loads(api('System/Info/Public'))['Version'].startswith('12.4.')
    assert 'ffmpeg version 8.1' in execute('/usr/lib/jellyfin-ffmpeg/ffmpeg', '-version')
    assert api(jobs_route, code=True) in ('401', '403')
    auth = json.loads(api('Users/AuthenticateByName', dict(Username='tester', Pw=password)))
    token, admin = auth['AccessToken'], auth['User']['Id']
    assert 'DvrCompressionPage' in api('web/ConfigurationPage?name=DvrCompression')
    assert json.loads(api(jobs_route)) == []
    config = json.loads(api(config_route))
    assert not config['Enabled'] and not config['ReplaceOriginals']
    assert config['CompressRecordedAfter']
    assert [config[k] for k in ('DelayHours', 'HealthTimeoutHours', 'LocalFallbackHours', 'LocalThreads')] == [24, 72, 12, 2]
    if args.worker or args.throughput:
        connect_worker(config)
    if args.layouts:
        layouts(config)
    elif args.stage or args.worker or args.replace:
        stage(config)
    api('Users/New', dict(Name='viewer', Password=password))
    token = json.loads(api('Users/AuthenticateByName', dict(Username='viewer', Pw=password)))['AccessToken']
    assert api(jobs_route, code=True) == '403'
    for action in ('Skip', 'Retry'):
        assert api(jobs_route + '/1/' + action, {}, code=True) == '403'
    assert api('DvrCompression/SavedBytes', code=True) == '403'
    assert api(test_route, {}, code=True) == '403'
    assert api(benchmark_route, {}, code=True) == '403'
    print('DVR Compression integration passed')
except Exception:
    print(docker('logs', '--tail', '50', container))
    raise
finally:
    docker('rm', '-f', container)
