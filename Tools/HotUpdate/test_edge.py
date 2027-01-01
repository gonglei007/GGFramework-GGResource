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
        mode = self.server.mode
        size = len(body)
        if mode == 'encoded':
            self.send_header('Content-Encoding', 'gzip')
        if mode == 'range-200' and not ranged:
            self.send_header('Content-Range', 'bytes 0-2/3')
        if mode == 'ambiguous':
            self.send_header('Transfer-Encoding', 'chunked')
        if mode == 'duplicate':
            self.send_header('Content-Length', str(size))
        if ranged:
            size += int(mode == 'long-range') - int(mode == 'short-range')
        elif mode == 'long-full' and self.path == '/small' or mode == 'long-pointer' and self.path == '/protected.json':
            size += 1
        if mode != 'unframed':
            self.send_header('Content-Length', '+42' if mode == 'malformed' else str(size))
        self.end_headers()
        try:
            if mode == 'slow':
                for byte in body:
                    self.wfile.write(bytes([byte]))
                    time.sleep(0.02)
            else:
                self.wfile.write(body)
        except ConnectionError:
            pass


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


    def test_duplicate_length(self):
        self.server.mode = 'duplicate'
        with self.assertRaisesRegex(ValueError, 'Content-Length'):
            self.check()

    def test_bad_decimal(self):
        self.server.mode = 'malformed'
        with self.assertRaisesRegex(ValueError, 'Content-Length'):
            self.check()

    def test_unframed_compatible(self):
        self.server.mode = 'unframed'
        self.assertEqual(len(self.check()), 8)

    def test_ambiguous_chunked(self):
        self.server.mode = 'ambiguous'
        with self.assertRaisesRegex(ValueError, 'Ambiguous'):
            self.check()

    def test_short_206_header(self):
        self.server.mode = 'short-range'
        with self.assertRaisesRegex(ValueError, 'Truncated'):
            self.check()

    def test_long_206_header(self):
        self.server.mode = 'long-range'
        with self.assertRaisesRegex(ValueError, 'too long'):
            self.check()

    def test_long_200_header(self):
        self.server.mode = 'long-full'
        with self.assertRaisesRegex(ValueError, 'too long'):
            self.check()

    def test_truncated_pointer(self):
        self.server.mode = 'long-pointer'
        with self.assertRaisesRegex(ValueError, 'Truncated'):
            self.check()

    def test_content_encoding_rejected(self):
        self.server.mode = 'encoded'
        with self.assertRaisesRegex(ValueError, 'encoding'):
            self.check()

    def test_unexpected_content_range_200(self):
        self.server.mode = 'range-200'
        with self.assertRaisesRegex(ValueError, 'Content-Range'):
            self.check()

    def test_deadline_includes_slow_stream(self):
        self.server.mode = 'slow'
        with self.assertRaises(TimeoutError):
            verify(self.url, self.digest, deadline=time.monotonic() + 0.12)

    def test_deadline_across_endpoints(self):
        from check_edge import EdgeGate
        from unittest.mock import patch
        gate = EdgeGate([self.url, self.url], False, False, 4)
        with patch("check_edge.time.monotonic", side_effect=[1, 1, 2, 2, 4, 6, 6]), \
                patch("check_edge.verify", return_value=dict(sequence=2)):
            with self.assertRaises(TimeoutError):
                gate.run("post", self.digest)
        self.assertEqual([x["result"] for x in gate.record["probes"]], ["passed", "failed"])
