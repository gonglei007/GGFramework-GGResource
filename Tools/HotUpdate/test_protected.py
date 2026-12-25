"""Use an ephemeral signing key and the real HTTP conditional-write path."""
import base64
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading
import time
import unittest
from http.server import HTTPServer

from publish import Origin, deploy, publish_protected, validate_targets
from verify_origin import Handler
from check_edge import verify


class ProtectedTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name) / 'release'
        self.groups = ['table', 'bundle', 'asset']
        self.make_set(['1.2.*', '*.*.*', '1.*.3'])
        Handler.files, Handler.writes, Handler.fail = {}, [], None
        server = HTTPServer(('127.0.0.1', 0), Handler)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.origin = Origin(f'http://127.0.0.1:{server.server_port}/content')
        self.url = f"http://127.0.0.1:{server.server_port}/content/release-sets/protected.json"
        self.pointer = '/content/release-sets/protected.json'

    def make_set(self, patterns):
        groups = []
        for name, pattern in zip(self.groups, patterns):
            path = self.root / name / 'v1'
            path.mkdir(parents=True, exist_ok=True)
            body = name.encode()
            (path / 'x').write_bytes(body)
            listing = f'x|{hashlib.sha256(body).hexdigest()}|{len(body)}\n'.encode()
            (path / 'files.txt').write_bytes(listing)
            info = dict(group=name, version='v1', plistName='files.txt', enableClientVersions=[pattern],
                        dataUrlList=['./v1/'], manifestSha256=hashlib.sha256(listing).hexdigest())
            (path / 'release.json').write_text(json.dumps(dict(code=200, data=info)))
            groups.append(dict(info, dataUrlList=[f'../{name}/./v1/']))
        out = self.root / 'release-sets'
        out.mkdir(exist_ok=True)
        (out / 's1.json').write_text(json.dumps(dict(version='s1', groups=groups)))

    def test_pointer_names_are_never_immutable_versions(self):
        for name in ("protected", "PrOtEcTeD", "current"):
            path = self.root / "release-sets"
            item = json.loads((path / "s1.json").read_bytes())
            item["version"] = name
            (path / (name + ".json")).write_text(json.dumps(item))
            with self.assertRaisesRegex(ValueError, "Invalid release set"):
                deploy(self.root, "release-sets", name, self.origin)
            self.assertEqual(Handler.writes, [])

    def test_impossible_set_never_uploads(self):
        self.make_set(['1.2.*', '1.3.*', '*.*.*'])
        with self.assertRaisesRegex(ValueError, 'common client'):
            deploy(self.root, 'release-sets', 's1', self.origin)
        self.assertEqual(Handler.writes, [])

    def test_non_pairwise_intersection_and_targets(self):
        release = dict(groups=[dict(group=n, enableClientVersions=p) for n, p in zip(self.groups,
            [['1.2.*', '2.*.*'], ['1.3.*', '2.1.*'], ['1.*.*']])])
        with self.assertRaises(ValueError):
            validate_targets(release)
        release['groups'][2]['enableClientVersions'] = ['*.*.*']
        validate_targets(release, ['2.1.9'], self.groups)
        for clients, groups in [(['1.2.3'], self.groups), (['2.1.9'], ['table'])]:
            with self.assertRaises(ValueError):
                validate_targets(release, clients, groups)

    def test_signed_pointer_order_idempotence_hold_and_rollback(self):
        openssl = shutil.which('openssl')
        self.assertIsNotNone(openssl, 'Install OpenSSL or add Git for Windows usr/bin to PATH')
        key = self.root.parent / 'private.pem'
        subprocess.run([openssl, 'genrsa', '-out', str(key), '2048'], check=True, capture_output=True)
        options = dict(clients=['1.2.3'], groups=self.groups, key=key, key_id='qa', channel='internal',
                       platform='demo', sequence=3, expires=int(time.time()) + 600,
                       revoked=['s0'], rollout=10, openssl=openssl)

        def send(**changes):
            return publish_protected(self.root, 's1', self.origin, **{**options, **changes})

        for change in (dict(revoked=['s1']), dict(rollout=101), dict(expires=1), dict(groups=['table'])):
            with self.assertRaises(ValueError):
                send(**change)
        self.assertEqual(Handler.writes, [])
        signed = send()
        self.assertEqual(Handler.files[self.pointer], signed)
        self.assertEqual(Handler.writes[-1], self.pointer)
        self.assertTrue(all(not k.endswith('current.json') for k in Handler.writes))
        self.assertEqual(json.loads(base64.b64decode(json.loads(signed)['payload']))['revoked'], ['s0'])
        expected = hashlib.sha256(signed).hexdigest()
        self.assertEqual([r['status'] for r in verify(self.url, expected)['checks']], [200] * 3)
        with self.assertRaisesRegex(ValueError, 'Range not supported'):
            verify(self.url, expected, require_range=True)
        with self.assertRaisesRegex(ValueError, 'Stale'):
            verify(self.url, '0'*64)
        count = len(Handler.writes)
        send()
        for changes in (dict(sequence=4, revoked=[]), dict(sequence=4, platform="other")):
            with self.assertRaises(ValueError):
                send(**changes)
        for changes in (dict(sequence=2), dict(rollout=20)):
            with self.assertRaisesRegex(ValueError, 'advance'):
                send(**changes)
        self.assertEqual(len(Handler.writes), count)
        Handler.fail = '/content/release-sets/grants/4.json'
        with self.assertRaises(RuntimeError):
            send(sequence=4, rollout=0)
        self.assertEqual(Handler.files[self.pointer], signed)
        Handler.fail = None
        self.assertEqual(send(sequence=4, rollout=0), Handler.files[self.pointer])
