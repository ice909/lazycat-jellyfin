"""Generate synthetic media and exercise a running playback service; no user media is scanned."""
import argparse
import json
import pathlib
import subprocess
import urllib.error
import urllib.request

parser = argparse.ArgumentParser()
parser.add_argument('--url', default='http://127.0.0.1:8097')
parser.add_argument('--home', required=True, help='The configured HomeRoot/alice directory')
args = parser.parse_args()
home = pathlib.Path(args.home)
home.mkdir(parents=True, exist_ok=True)
subprocess.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=24',
                '-f', 'lavfi', '-i', 'sine=frequency=440', '-t', '12', '-c:v', 'libx264',
                '-threads', '2', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-shortest',
                '-y', str(home / 'sample.mp4')], check=True)
subprocess.run(['ffmpeg', '-v', 'error', '-i', str(home / 'sample.mp4'), '-c:v', 'copy',
                '-c:a', 'ac3', '-y', str(home / 'ac3.mkv')], check=True)

profile = {
    'Name': 'Synthetic smoke client', 'MaxStreamingBitrate': 120000000, 'MaxStaticBitrate': 120000000,
    'DirectPlayProfiles': [{'Type': 'Video', 'Container': 'mp4', 'VideoCodec': 'h264', 'AudioCodec': 'aac'}],
    'TranscodingProfiles': [{'Type': 'Video', 'Context': 'Streaming', 'Protocol': 'hls',
                             'Container': 'ts', 'VideoCodec': 'h264', 'AudioCodec': 'aac', 'MaxAudioChannels': '2'}]
}

def request(path, method='GET', body=None, user='alice', headers=None):
    extra = {'X-HC-User-ID': user, **(headers or {})}
    if body is not None:
        extra['Content-Type'] = 'application/json'
    req = urllib.request.Request(args.url + path, data=json.dumps(body).encode() if body is not None else None,
                                 method=method, headers=extra)
    return urllib.request.urlopen(req, timeout=60)

def expect_status(path, status, **kwargs):
    try:
        response = request(path, **kwargs)
        actual = response.status
        response.close()
    except urllib.error.HTTPError as error:
        actual = error.code
    assert actual == status, (path, actual, status)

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
        else:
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
                playlist = response.read().decode()
            assert playlist.startswith('#EXTM3U')
            segment = next(line for line in playlist.splitlines() if line and not line.startswith('#'))
            with request(session['url'].rsplit('/', 1)[0] + '/' + segment) as response:
                assert len(response.read()) > 0
        expect_status('/api/playback/sessions/' + session['sessionId'], 204, method='DELETE')
        expect_status(session['url'], 404)
        sessions.remove(session['sessionId'])
        print(expected, 'passed')
finally:
    for session in sessions:
        expect_status('/api/playback/sessions/' + session, 204, method='DELETE')

print('Range, HEAD, progress persistence, cross-user access, same-origin checks and stop cleanup passed')
