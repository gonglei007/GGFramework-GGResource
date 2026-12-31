"""Read-only CDN check. Use the trusted signing job's exact envelope SHA-256."""
import argparse
import base64
import hashlib
import http.client
import json
import time
from contextlib import contextmanager
from urllib.parse import quote, urljoin, urlsplit

LIMIT = 8 * 1024 * 1024


@contextmanager
def response_for(url, limit, start=None):
    parts = urlsplit(url)
    local = parts.scheme == 'http' and parts.hostname in ('127.0.0.1', '::1', 'localhost')
    if not parts.hostname or parts.username or parts.fragment or (not local and parts.scheme != 'https'):
        raise ValueError('Expected HTTPS or loopback HTTP')
    client = (http.client.HTTPConnection if local else http.client.HTTPSConnection)(parts.netloc, timeout=30)
    headers = {'Accept-Encoding': 'identity'}
    if start is not None:
        headers['Range'] = f'bytes={start}-'
    try:
        client.request('GET', parts.path + ('?' + parts.query if parts.query else ''), headers=headers)
        response = client.getresponse()
        if response.getheader('Content-Encoding', 'identity').lower() != 'identity':
            raise ValueError('Content encoding changed')
        if response.status == 206 and start is not None:
            if response.getheader('Content-Range') != f'bytes {start}-{limit-1}/{limit}':
                raise ValueError('Invalid Content-Range')
        elif response.status != 200:
            raise ValueError(f'Unexpected status {response.status}')
        yield response
    finally:
        client.close()


def read(url, limit, start=None):
    with response_for(url, limit, start) as response:
        data = response.read(limit + 1)
        if len(data) > limit:
            raise ValueError('Response too large')
        return response.status, data


def stream_digest(response, length, tail_start=0):
    """Constant-memory verification of the complete response and its Range suffix."""
    full, suffix = hashlib.sha256(), hashlib.sha256()
    count = 0
    while True:
        chunk = response.read(min(256 * 1024, length - count + 1))
        if not chunk:
            break
        full.update(chunk)
        suffix.update(chunk[max(0, tail_start - count):])
        count += len(chunk)
        if count > length:
            raise ValueError('Payload too long')
    if count != length:
        raise ValueError('Truncated payload')
    return full.hexdigest(), suffix.hexdigest()


def check_payload(url, sha, length, require_range):
    if type(length) is not int or length <= 0:
        raise ValueError('Expected a declared positive payload length')
    offset = length // 2
    with response_for(url, length) as full:
        digest, suffix = stream_digest(full, length, offset)
        if digest != sha:
            raise ValueError('Canary mismatch or damaged archive')
    with response_for(url, length, offset) as partial:
        if require_range and partial.status != 206:
            raise ValueError('Range not supported')
        size = length - offset if partial.status == 206 else length
        actual, _ = stream_digest(partial, size)
        if actual != (suffix if partial.status == 206 else digest):
            raise ValueError('Range response differs from full canary')
        return partial.status


def verify(url, expected, require_range=False, deep=False):
    _, signed = read(url, LIMIT)
    if hashlib.sha256(signed).hexdigest() != expected.lower():
        raise ValueError('Stale or unexpected protected pointer')
    grant = json.loads(base64.b64decode(json.loads(signed)['payload'], validate=True))
    if grant['expiresUtc'] <= time.time():
        raise ValueError('Expired grant')
    results = []
    for lane in ('release', 'stable'):
        if lane not in grant:
            continue
        for group in grant[lane]['groups']:
            if not group['dataUrlList']:
                raise ValueError('Missing mirror')
            for index, mirror in enumerate(group['dataUrlList']):
                root = urljoin(url, mirror.rstrip('/') + '/')
                _, manifest = read(urljoin(root, group['plistName']), LIMIT)
                if hashlib.sha256(manifest).hexdigest() != group['manifestSha256']:
                    raise ValueError('Manifest mismatch for ' + group['group'])
                files = [line.split('|') for line in manifest.decode('utf-8').splitlines()]
                files = sorted(((name, sha, int(n)) for name, sha, n in files), key=lambda f: f[2])
                if not files or files[0][2] <= 0 or (not deep and files[0][2] > LIMIT):
                    raise ValueError('Provide a small canary file in each group')
                samples = [('canary', *files[0])]
                if deep:
                    if len(files) > 1:
                        samples.append(('largest', *files[-1]))
                    if group.get('archive'):
                        samples.append(('full', group['archive'], group['archiveSha256'], group.get('archiveBytes')))
                    if group.get('deltaBytes'):
                        samples.append(('delta', 'delta.zip', group['deltaSha256'], group['deltaBytes']))
                for kind, name, sha, length in samples:
                    status = check_payload(urljoin(root, quote(name)), sha, length, require_range)
                    results.append(dict(lane=lane, group=group['group'], mirror=index, kind=kind,
                                        status=status, bytes=length))
    if grant['expiresUtc'] <= time.time():
        raise ValueError('Grant expired during edge verification')
    if not results:
        raise ValueError('No mirrors checked')
    return dict(version=grant['release']['version'], sequence=grant['sequence'], checks=results)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('url')
    parser.add_argument('sha256')
    parser.add_argument('--require-range', action='store_true')
    parser.add_argument('--deep', action='store_true', help='Also verify largest files and declared full/delta archives')
    cli = parser.parse_args()
    print(json.dumps(verify(cli.url, cli.sha256, cli.require_range, cli.deep), indent=2))
