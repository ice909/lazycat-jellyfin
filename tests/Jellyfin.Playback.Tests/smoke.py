"""Generate synthetic media and exercise a running playback service; no user media is scanned."""
import argparse
import json
import pathlib
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request

parser = argparse.ArgumentParser()
parser.add_argument('--url', default='http://127.0.0.1:8097')
parser.add_argument('--home', required=True, help='The configured HomeRoot/alice directory')
parser.add_argument('--internal-token', default='', help='Optional Playback:InternalApiToken to test internal auth')
parser.add_argument('--test-idle-reap', action='store_true', help='Also verify idle session reaping without heartbeat')
parser.add_argument('--idle-wait-seconds', type=int, default=8, help='Seconds to wait for idle reaping when --test-idle-reap is set')
args = parser.parse_args()

home = pathlib.Path(args.home)
home.mkdir(parents=True, exist_ok=True)
# 36s video with explicit 3s GOP + embedded SRT subtitle track to test VOD HLS random seeks and subtitles.
srt_path = home / 'sample.srt'
srt_path.write_text(
    "1\n00:00:00,500 --> 00:00:02,500\nStart subtitle\n\n"
    "2\n00:00:30,000 --> 00:00:34,000\nLate subtitle\n\n",
    encoding='utf-8'
)
subprocess.run([
    'ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=24',
    '-f', 'lavfi', '-i', 'sine=frequency=440', '-t', '36', '-c:v', 'libx264',
    '-g', '72', '-keyint_min', '72', '-sc_threshold', '0',
    '-threads', '2', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-shortest',
    '-y', str(home / 'sample.mp4')
], check=True)
subprocess.run([
    'ffmpeg', '-v', 'error', '-i', str(home / 'sample.mp4'), '-i', str(srt_path),
    '-map', '0:v:0', '-map', '0:a:0', '-map', '1:0',
    '-c:v', 'copy', '-c:a', 'ac3', '-c:s', 'srt',
    '-metadata:s:s:0', 'language=chi', '-metadata:s:s:0', 'title=Chinese',
    '-y', str(home / 'ac3.mkv')
], check=True)

profile = {
    'Name': 'Synthetic smoke client', 'MaxStreamingBitrate': 120000000, 'MaxStaticBitrate': 120000000,
    'DirectPlayProfiles': [{'Type': 'Video', 'Container': 'mp4', 'VideoCodec': 'h264', 'AudioCodec': 'aac'}],
    'TranscodingProfiles': [{'Type': 'Video', 'Context': 'Streaming', 'Protocol': 'hls',
                             'Container': 'ts', 'VideoCodec': 'h264', 'AudioCodec': 'aac', 'MaxAudioChannels': '2'}]
}

def request(path, method='GET', body=None, user='alice', headers=None):
    extra = {**(headers or {})}
    if user is not None:
        extra.setdefault('X-HC-User-ID', user)
    if body is not None:
        extra['Content-Type'] = 'application/json'
    req = urllib.request.Request(
        args.url + path,
        data=json.dumps(body).encode() if body is not None else None,
        method=method,
        headers=extra,
    )
    return urllib.request.urlopen(req, timeout=60)

def expect_status(path, status, **kwargs):
    try:
        response = request(path, **kwargs)
        actual = response.status
        response.close()
    except urllib.error.HTTPError as error:
        actual = error.code
    assert actual == status, (path, actual, status)

def probe_start_time(data: bytes) -> float:
    proc = subprocess.run(
        ['ffprobe', '-v', 'error', '-show_entries', 'format=start_time', '-of', 'default=nw=1:nk=1', '-'],
        input=data, capture_output=True, check=True
    )
    return float(proc.stdout.decode().strip())

sessions = []
try:
    expect_status('/api/playback/me', 401, user='')
    expect_status('/api/playback/sessions', 403, method='POST', body={}, headers={'Origin': 'https://other.example'})

    for expected, filename, overrides in [
        ('DirectPlay', 'sample.mp4', {}),
        ('Remux', 'sample.mp4', {'disableDirectPlay': True}),
        ('AudioTranscode', 'ac3.mkv', {}),
        ('VideoTranscode', 'sample.mp4', {'disableDirectPlay': True, 'disableVideoCopy': True, 'startSeconds': 3})
    ]:
        body = {'file': {'filename': filename}, 'deviceProfile': profile, 'subtitleStreamIndex': -1, **overrides}
        with request('/api/playback/sessions', 'POST', body) as response:
            session = json.load(response)
        sessions.append(session['sessionId'])
        assert session['mode'] == expected, session
        assert session.get('playToken'), session
        assert session.get('signedUrl', '').startswith('/play/'), session
        expect_status(session['url'], 404, user='bob')

        if expected == 'DirectPlay':
            with request('/api/playback/sessions/' + session['sessionId'] + '/progress', 'POST', {'positionSeconds': 4}) as response:
                assert response.status == 204
            with request('/api/playback/progress/resolve', 'POST', body['file']) as response:
                assert json.load(response)['positionSeconds'] == 4
            with request(session['url'], headers={'Range': 'bytes=0-99'}) as response:
                assert response.status == 206
                assert response.headers['Content-Range'].startswith('bytes 0-99/')
                assert len(response.read()) == 100
            expect_status(session['url'], 200, method='HEAD')
            # Public signed direct play works without any X-HC-User-ID header.
            with request(session['signedUrl'], user=None, headers={'Range': 'bytes=0-99'}) as response:
                assert response.status == 206
                assert len(response.read()) == 100
        else:
            # Verify Dynamic VOD HLS playlist, master playlist, on-demand far seek & cache hit via signed /play/{token} WITHOUT user headers!
            with request(session['signedUrl'], user=None) as response:
                playlist = response.read().decode()
            assert '#EXT-X-PLAYLIST-TYPE:VOD' in playlist, playlist
            assert '#EXT-X-ENDLIST' in playlist, playlist
            segments = [line for line in playlist.splitlines() if line and not line.startswith('#')]
            assert len(segments) >= 10, segments
            base_signed = session['signedUrl'].rsplit('/', 1)[0]

            # Fetch segment0, then jump directly to segment10 (>24s lookahead -> on-demand FFmpeg reposition!), then jump back to segment0 (cache hit).
            with request(f"{base_signed}/{segments[0]}", user=None) as response:
                seg0 = response.read()
            assert len(seg0) > 0
            seg0_pts = probe_start_time(seg0)

            with request(f"{base_signed}/{segments[10]}", user=None) as response:
                seg10 = response.read()
            assert len(seg10) > 0
            seg10_pts = probe_start_time(seg10)
            assert seg10_pts > seg0_pts + 20.0, (expected, seg0_pts, seg10_pts)

            # Jump back to segment0 -> served immediately from cache.
            with request(f"{base_signed}/{segments[0]}", user=None) as response:
                assert response.read() == seg0

            # Master playlist + subtitle track via signed URL (for ac3.mkv which has embedded SRT).
            with request(session['signedMasterUrl'], user=None) as response:
                master = response.read().decode()
            assert '#EXT-X-STREAM-INF:' in master, master
            if expected == 'AudioTranscode':
                assert '#EXT-X-MEDIA:TYPE=SUBTITLES' in master, master
                assert len(session['signedSubtitles']) == 1, session['signedSubtitles']
                sub = session['signedSubtitles'][0]
                with request(sub['playlistUrl'], user=None) as response:
                    sub_m3u8 = response.read().decode()
                assert '#EXT-X-ENDLIST' in sub_m3u8, sub_m3u8
                with request(sub['url'], user=None) as response:
                    vtt = response.read().decode()
                assert 'WEBVTT' in vtt and 'Late subtitle' in vtt, vtt

            # Tampered token must be rejected with 403.
            bad_token = session['playToken'][:-1] + ('A' if session['playToken'][-1] != 'A' else 'B')
            expect_status(f'/play/{bad_token}/index.m3u8', 403, user=None)
            expect_status(session['signedUrl'], 405, method='POST', user=None)

            # Legacy explicit /seek still bumps streamGeneration and invalidates old generation URL.
            old_url = session['url']
            with request('/api/playback/sessions/' + session['sessionId'] + '/seek', 'POST', {'positionSeconds': 5}) as response:
                sought = json.load(response)
            assert sought['sessionId'] == session['sessionId']
            assert sought['startSeconds'] == 5
            assert sought['url'] != old_url
            expect_status(old_url, 404)
            expect_status('/api/playback/sessions/' + session['sessionId'] + '/seek', 404, method='POST', body={'positionSeconds': 6}, user='bob')
            session = sought
            with request(session['url']) as response:
                sought_playlist = response.read().decode()
            assert sought_playlist.startswith('#EXTM3U')
            first_seg = next(line for line in sought_playlist.splitlines() if line and not line.startswith('#'))
            with request(session['url'].rsplit('/', 1)[0] + '/' + first_seg) as response:
                assert len(response.read()) > 0

        expect_status('/api/playback/sessions/' + session['sessionId'], 204, method='DELETE')
        expect_status(session['url'], 404)
        expect_status(session['signedUrl'], 404, user=None)
        sessions.remove(session['sessionId'])
        print(expected, 'passed (VOD HLS + signed /play + seek + cleanup)')

    if args.internal_token:
        # Wrong internal token -> 401
        expect_status('/api/playback/me', 401, user=None, headers={'Authorization': 'Bearer wrong', 'X-Playback-User': 'alice'})
        # Forged X-HC-User-ID without InternalApiToken must NOT work on public_path /sign or /resolve.
        expect_status('/api/playback/sign', 401, method='POST', body={'items': [{'file': {'filename': 'sample.mp4'}}]}, user='alice')
        expect_status('/api/playback/resolve', 401, method='POST', body={'file': {'filename': 'sample.mp4'}}, user='alice')
        # Capabilities check works with Bearer token even without X-Playback-User.
        with request('/api/playback/capabilities', user=None, headers={'Authorization': f'Bearer {args.internal_token}'}) as response:
            caps = json.load(response)
        assert caps['lazyStreamSign'] is True and caps['internalTokenAuth'] is True, caps
        # Valid internal token + X-Playback-User, even with cross-origin header and NO DeviceProfile!
        internal_headers = {
            'Authorization': f'Bearer {args.internal_token}',
            'X-Playback-User': 'alice',
            'Origin': 'https://movie.example.local'
        }
        with request('/api/playback/me', user=None, headers=internal_headers) as response:
            me = json.load(response)
        assert me['user'] == 'alice' and me['authMode'] == 'internal', me
        with request('/api/playback/sessions', 'POST', {
            'file': {'filename': 'ac3.mkv'},
            'disableDirectPlay': True,
            'disableVideoCopy': True,
            'maxBitrate': 2000000,
            'maxHeight': 180
        }, user=None, headers=internal_headers) as response:
            native_session = json.load(response)
        sessions.append(native_session['sessionId'])
        assert native_session['mode'] == 'VideoTranscode', native_session
        # Probe signed master.m3u8 directly with ffprobe (same way mpv/lzc-player opens it!)
        master_full_url = args.url + native_session['signedMasterUrl']
        probe_out = subprocess.check_output([
            'ffprobe', '-v', 'error', '-show_entries', 'format=duration:stream=codec_type,codec_name',
            '-of', 'json', master_full_url
        ], timeout=60)
        probed = json.loads(probe_out.decode())
        stream_types = {s['codec_type'] for s in probed.get('streams', [])}
        assert 'video' in stream_types and 'audio' in stream_types, probed
        duration = float(probed['format']['duration'])
        assert 34.0 <= duration <= 38.0, duration
        print(f'Internal token auth + native default profile + ffprobe HLS master ({duration:.1f}s) passed')

        # Resolve endpoint decides mode without starting transcode.
        with request('/api/playback/resolve', 'POST', {'file': {'filename': 'sample.mp4'}}, user=None, headers=internal_headers) as response:
            resolved = json.load(response)
        assert resolved['canDirectPlay'] is True and resolved['mode'] == 'DirectPlay', resolved

        # Batch lazy sign for a multi-episode playlist (does not consume session slots).
        with request('/api/playback/sign', 'POST', {
            'items': [
                {'file': {'filename': 'sample.mp4'}},
                {'file': {'filename': 'ac3.mkv'}, 'disableDirectPlay': True, 'disableVideoCopy': True, 'maxBitrate': 2000000, 'maxHeight': 180},
                {'file': {'filename': 'sample.mp4'}, 'disableDirectPlay': True, 'disableVideoCopy': True, 'maxBitrate': 1500000, 'maxHeight': 180},
            ]
        }, user=None, headers=internal_headers) as response:
            signed_batch = json.load(response)
        assert len(signed_batch['items']) == 3, signed_batch

        # Lazy DirectPlay via /play/stream/{lazyToken}/media returns 206 Range directly without redirect.
        ep0 = signed_batch['items'][0]
        with request(ep0['autoUrl'], user=None, headers={'Range': 'bytes=0-63'}) as response:
            assert response.status == 206
            assert len(response.read()) == 64

        # Lazy HLS master via /play/stream/{lazyToken}/master.m3u8 (zero redirect) + ffprobe playback check.
        ep1 = signed_batch['items'][1]
        ep1_master_url = args.url + ep1['masterUrl']
        ep1_probe = json.loads(subprocess.check_output([
            'ffprobe', '-v', 'error', '-show_entries', 'format=duration:stream=codec_type',
            '-of', 'json', ep1_master_url
        ], timeout=60).decode())
        assert 34.0 <= float(ep1_probe['format']['duration']) <= 38.0, ep1_probe

        # Switching to ep2 automatically replaces ep1's lazy transcode session without hitting transcode limits!
        ep2 = signed_batch['items'][2]
        with request(ep2['hlsUrl'], user=None) as response:
            ep2_playlist = response.read().decode()
        assert '#EXT-X-PLAYLIST-TYPE:VOD' in ep2_playlist and '../../' in ep2_playlist, ep2_playlist
        ep2_first_seg = next(line for line in ep2_playlist.splitlines() if line and not line.startswith('#'))
        resolved_seg_url = urllib.parse.urljoin(args.url + ep2['hlsUrl'], ep2_first_seg)
        with urllib.request.urlopen(resolved_seg_url, timeout=60) as response:
            assert len(response.read()) > 0
        print('Batch lazy /api/playback/sign + /play/stream DirectPlay & HLS episode switch passed')

        if args.test_idle_reap:
            print(f'Waiting {args.idle_wait_seconds}s to verify automatic idle session reclamation without heartbeat...')
            time.sleep(args.idle_wait_seconds)
            expect_status(native_session['signedUrl'], 404, user=None)
            sessions.remove(native_session['sessionId'])
            print('Automatic idle session reclamation passed')
        else:
            expect_status('/api/playback/sessions/' + native_session['sessionId'], 204, method='DELETE', user=None, headers=internal_headers)
            sessions.remove(native_session['sessionId'])
finally:
    for session in sessions:
        expect_status('/api/playback/sessions/' + session, 204, method='DELETE')

print('All Dynamic VOD HLS, internal auth, signed /play, Range, HEAD, progress, isolation and cleanup checks passed')
