"""Read-only CDN check. Use the trusted signing job's exact envelope SHA-256."""
import argparse
import base64
import hashlib
import http.client
import json
import time
from urllib.parse import quote, urljoin, urlsplit

LIMIT = 8 * 1024 * 1024


def read(url, limit, start=None):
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
        data = response.read(limit + 1)
        if len(data) > limit:
            raise ValueError('Response too large')
        return response.status, data
    finally:
        client.close()


def verify(url, expected, require_range=False):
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
                name, sha, length = min(files, key=lambda row: int(row[2]))
                length = int(length)
                if not 0 < length <= LIMIT:
                    raise ValueError('Provide a small canary file in each group')
                sample = urljoin(root, quote(name))
                _, data = read(sample, length)
                if len(data) != length or hashlib.sha256(data).hexdigest() != sha:
                    raise ValueError('Canary mismatch for ' + group['group'])
                offset = length // 2
                status, tail = read(sample, length, offset)
                if tail != (data[offset:] if status == 206 else data):
                    raise ValueError('Range response differs from full canary')
                if require_range and status != 206:
                    raise ValueError('Range not supported')
                results.append(dict(lane=lane, group=group['group'], mirror=index, status=status, bytes=length))
    if not results:
        raise ValueError('No mirrors checked')
    return dict(version=grant['release']['version'], sequence=grant['sequence'], checks=results)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('url')
    parser.add_argument('sha256')
    parser.add_argument('--require-range', action='store_true')
    cli = parser.parse_args()
    print(json.dumps(verify(cli.url, cli.sha256, cli.require_range), indent=2))
