"""Read-only CDN checks. Use the trusted signing job's exact envelope SHA-256."""
import argparse
import base64
import hashlib
import http.client
import json
import math
import os
import re
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.parse import quote, urljoin, urlsplit

LIMIT = 8 * 1024 * 1024
DEFAULT_TIMEOUT = 300


def remaining(deadline):
    value = deadline - time.monotonic()
    if value <= 0:
        raise TimeoutError("Edge verification deadline exceeded")
    return min(value, 30)


@contextmanager
def response_for(url, limit, start=None, *, deadline, exact=False):
    parts = urlsplit(url)
    local = parts.scheme == 'http' and parts.hostname in ('127.0.0.1', '::1', 'localhost')
    if not parts.hostname or parts.username is not None or parts.fragment or (not local and parts.scheme != 'https'):
        raise ValueError('Expected HTTPS or loopback HTTP')
    client = (http.client.HTTPConnection if local else http.client.HTTPSConnection)(
        parts.netloc, timeout=remaining(deadline))
    headers = {'Accept-Encoding': 'identity'}
    if start is not None:
        headers['Range'] = f'bytes={start}-'
    try:
        client.request('GET', (parts.path or '/') + ('?' + parts.query if parts.query else ''), headers=headers)
        sock = client.sock
        sock.settimeout(remaining(deadline))
        with client.getresponse() as response:
            remaining(deadline)
            if response.getheader('Content-Encoding', 'identity').lower() != 'identity':
                raise ValueError('Content encoding changed')
            if response.status == 206 and start is not None:
                if response.getheader('Content-Range') != f'bytes {start}-{limit-1}/{limit}':
                    raise ValueError('Invalid Content-Range')
            elif response.status != 200:
                raise ValueError(f'Unexpected status {response.status}')
            elif response.getheader('Content-Range') is not None:
                raise ValueError('Unexpected Content-Range')
            expected = limit - start if response.status == 206 else limit
            declared = response.getheader('Content-Length')
            transfer = response.getheader('Transfer-Encoding')
            if transfer is not None and (transfer.lower() != 'chunked' or declared is not None):
                raise ValueError('Ambiguous transfer length')
            if declared is not None:
                if not re.fullmatch('[0-9]{1,20}', declared):
                    raise ValueError('Invalid Content-Length')
                declared = int(declared)
                if declared > expected:
                    raise ValueError('Payload too long: Content-Length')
                if exact and declared < expected:
                    raise ValueError('Truncated payload: Content-Length')

            def chunks():
                count = 0
                while True:
                    if sock.fileno() >= 0:
                        sock.settimeout(remaining(deadline))
                    chunk = response.read1(min(256 * 1024, expected - count + 1))
                    remaining(deadline)
                    if not chunk:
                        break
                    count += len(chunk)
                    if count > expected:
                        raise ValueError('Payload too long')
                    yield chunk
                if (declared is not None and count != declared) or (exact and count != expected):
                    raise ValueError('Truncated payload')

            yield response.status, chunks()
    finally:
        client.close()


def read(url, limit, *, deadline):
    with response_for(url, limit, deadline=deadline) as (_, chunks):
        return b''.join(chunks)


def stream_digest(chunks, tail_start=0):
    full, suffix = hashlib.sha256(), hashlib.sha256()
    count = 0
    for chunk in chunks:
        full.update(chunk)
        suffix.update(chunk[max(0, tail_start - count):])
        count += len(chunk)
    return full.hexdigest(), suffix.hexdigest()


def check_payload(url, sha, length, require_range, deadline):
    if type(length) is not int or length <= 0:
        raise ValueError('Expected a declared positive payload length')
    offset = length // 2
    with response_for(url, length, exact=True, deadline=deadline) as (_, full):
        digest, suffix = stream_digest(full, offset)
        if digest != sha:
            raise ValueError('Canary mismatch or damaged archive')
    with response_for(url, length, offset, exact=True, deadline=deadline) as (status, partial):
        if require_range and status != 206:
            raise ValueError('Range not supported')
        actual, _ = stream_digest(partial)
        if actual != (suffix if status == 206 else digest):
            raise ValueError('Range response differs from full canary')
        return status


def verify_content(url, signed, require_range, deep, deadline, trace):
    """Resolve immutable objects relative to the eventual public URL, even before CAS."""
    grant = json.loads(base64.b64decode(json.loads(signed)['payload'], validate=True))
    if grant['expiresUtc'] <= time.time():
        raise ValueError('Expired grant')
    results = trace.setdefault('checks', [])
    for lane in ('release', 'stable'):
        if lane not in grant:
            continue
        for group in grant[lane]['groups']:
            if not group['dataUrlList']:
                raise ValueError('Missing mirror')
            for index, mirror in enumerate(group['dataUrlList']):
                root = urljoin(url, mirror.rstrip('/') + '/')
                trace.update(lane=lane, group=group['group'], mirror=index, kind='manifest')
                manifest = read(urljoin(root, group['plistName']), LIMIT, deadline=deadline)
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
                    trace.update(kind=kind)
                    started = time.monotonic()
                    status = check_payload(urljoin(root, quote(name)), sha, length, require_range, deadline)
                    results.append(dict(lane=lane, group=group['group'], mirror=index, kind=kind,
                                        status=status, bytes=length,
                                        elapsedMs=int((time.monotonic() - started) * 1000)))
    if grant['expiresUtc'] <= time.time():
        raise ValueError('Grant expired during edge verification')
    if not results:
        raise ValueError('No mirrors checked')
    return dict(version=grant['release']['version'], sequence=grant['sequence'], checks=results)



def verify(url, expected, require_range=False, deep=False, *, deadline=None, trace=None):
    if deadline is None:
        deadline = time.monotonic() + DEFAULT_TIMEOUT
    signed = read(url, LIMIT, deadline=deadline)
    if hashlib.sha256(signed).hexdigest() != expected.lower():
        raise ValueError('Stale or unexpected protected pointer')
    return verify_content(url, signed, require_range, deep, deadline, trace if trace is not None else {})


class EdgeGate:
    """A single time budget for every endpoint on both sides of the switch."""

    def __init__(self, urls, require_range, deep, timeout=DEFAULT_TIMEOUT, report=None):
        if not math.isfinite(timeout) or timeout <= 0:
            raise ValueError('Expected a positive finite edge timeout')
        self.urls, self.require_range, self.deep = list(urls), require_range, deep
        self.timeout, self.report = timeout, Path(report) if report else None
        self.deadline = None
        self.record = dict(timeoutSeconds=timeout, requireRange=require_range, deep=deep, probes=[])

    def save(self):
        if not self.report:
            return
        self.report.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile(dir=self.report.parent, delete=False) as stream:
            stream.write((json.dumps(self.record, indent=2) + '\n').encode())
        try:
            os.replace(stream.name, self.report)
        finally:
            Path(stream.name).unlink(missing_ok=True)

    def run(self, phase, digest, signed=None):
        if self.deadline is None:
            self.deadline = time.monotonic() + self.timeout
        self.record.update(phase=phase, expectedSha256=digest, result='running')
        for index, url in enumerate(self.urls):
            started = time.monotonic()
            trace = dict(phase=phase, endpoint=index, kind='pointer', checks=[])
            self.record['probes'].append(trace)
            try:
                if phase == 'pre':
                    result = verify_content(url, signed, self.require_range, self.deep, self.deadline, trace)
                else:
                    result = verify(url, digest, self.require_range, self.deep, deadline=self.deadline, trace=trace)
                remaining(self.deadline)
                trace.update(result, result='passed')
            except Exception as error:
                trace.update(result='failed', reason=type(error).__name__)
                self.record['result'] = 'failed'
                raise
            finally:
                trace['elapsedMs'] = int((time.monotonic() - started) * 1000)
                if self.record['result'] == 'failed':
                    self.save()
        self.record['result'] = 'passed'
        self.save()
        return result

    def preflight(self, path, digest):
        signed = path.read_bytes()
        grant = json.loads(base64.b64decode(json.loads(signed)['payload'], validate=True))
        self.record.update(sequence=grant['sequence'], version=grant['release']['version'])
        self.run('pre', digest, signed)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('url')
    parser.add_argument('sha256')
    parser.add_argument('--require-range', action='store_true')
    parser.add_argument('--deep', action='store_true', help='Also verify largest files and declared full/delta archives')
    parser.add_argument('--edge-timeout', type=float, default=DEFAULT_TIMEOUT)
    parser.add_argument('--edge-report', type=Path)
    cli = parser.parse_args()
    gate = EdgeGate([cli.url], cli.require_range, cli.deep, cli.edge_timeout, cli.edge_report)
    print(json.dumps(gate.run('post', cli.sha256), indent=2))
