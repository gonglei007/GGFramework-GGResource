"""Loopback coverage for the optional deep CDN gate. No public network required."""
import base64
import hashlib
import json
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, HTTPServer

from check_edge import LIMIT, verify


def sha(data):
    return hashlib.sha256(data).hexdigest()


class Edge(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        data = self.server.objects[self.path]
        size = len(data)
        ranged = self.headers.get('Range') and self.server.mode != 'ignore'
        start = int(self.headers['Range'][6:-1]) if ranged else 0
        self.send_response(206 if ranged else 200)
        if ranged:
            total = size + int(self.server.mode == 'bad-total')
            self.send_header('Content-Range', f'bytes {start}-{size-1}/{total}')
        body = data[start:]
        if ranged and self.server.mode == 'bad-tail':
            body = b'!' + body[1:]
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)


class DeepEdgeTests(unittest.TestCase):
    def setUp(self):
        server = self.server = HTTPServer(('127.0.0.1', 0), Edge)
        self.addCleanup(server.server_close)
        self.url = f'http://127.0.0.1:{server.server_port}/protected.json'
        server.mode = 'ok'
        thread = threading.Thread(target=lambda: server.serve_forever(poll_interval=0.01), daemon=True)
        thread.start()
        self.addCleanup(thread.join)
        self.addCleanup(server.shutdown)
        self.publish()

    def publish(self, size=515):
        data = self.server.objects = {'/small': b'abc', '/large': b'x' * size,
                                      '/achieve.zip': b'full', '/delta.zip': b'delta'}
        listing = ''.join(f'{name}|{sha(data["/" + name])}|{len(data["/" + name])}\n'
                          for name in ('small', 'large')).encode()
        data['/files.txt'] = listing
        group = dict(group='table', dataUrlList=['./'], plistName='files.txt', manifestSha256=sha(listing),
                     archive='achieve.zip', archiveBytes=4, archiveSha256=sha(b'full'),
                     deltaBytes=5, deltaSha256=sha(b'delta'))
        grant = dict(sequence=2, expiresUtc=int(time.time()) + 300, release=dict(version='v2', groups=[group]),
                     stable=dict(version='v1', groups=[group]))
        payload = base64.b64encode(json.dumps(grant).encode()).decode()
        data['/protected.json'] = json.dumps(dict(payload=payload)).encode()
        self.digest = sha(data['/protected.json'])

    def check(self, require=True):
        return verify(self.url, self.digest, require_range=require, deep=True)['checks']

    def test_deep_streaming_both_lanes(self):
        self.publish(LIMIT + 3)
        rows = self.check()
        self.assertEqual(len(rows), 8)
        self.assertEqual({r['lane'] for r in rows}, {'release', 'stable'})
        self.assertEqual({r['kind'] for r in rows}, {'canary', 'largest', 'full', 'delta'})
        self.assertEqual({r['status'] for r in rows}, {206})

    def test_default_still_samples_only_small_object(self):
        self.server.objects['/large'] = b'bad'
        self.assertEqual(len(verify(self.url, self.digest)['checks']), 2)

    def test_full_archive_changed(self):
        self.server.objects['/achieve.zip'] = b'fail'
        with self.assertRaisesRegex(ValueError, 'mismatch'):
            self.check()

    def test_delta_truncated(self):
        self.server.objects['/delta.zip'] = b'bad'
        with self.assertRaisesRegex(ValueError, 'Truncated'):
            self.check()

    def test_excess_length(self):
        self.server.objects['/large'] += b'!'
        with self.assertRaisesRegex(ValueError, 'too long'):
            self.check()

    def test_range_ignored(self):
        self.server.mode = 'ignore'
        self.assertEqual({r['status'] for r in self.check(False)}, {200})
        with self.assertRaisesRegex(ValueError, 'not supported'):
            self.check()

    def test_invalid_total(self):
        self.server.mode = 'bad-total'
        with self.assertRaisesRegex(ValueError, 'Content-Range'):
            self.check()

    def test_wrong_range_body(self):
        self.server.mode = 'bad-tail'
        with self.assertRaisesRegex(ValueError, 'differs'):
            self.check()
