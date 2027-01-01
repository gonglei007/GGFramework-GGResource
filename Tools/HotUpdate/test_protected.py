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

from publish import Origin, deploy, publish_protected, validate_targets, grant_data
from verify_origin import Handler
from check_edge import verify


class ProtectedTests(unittest.TestCase):
    def test_runtime_contract_rejects_mixed_stable_and_unsafe_policy(self):
        candidate = dict(version="new", runtime="HybridCLR", host="win-a", activation="NextLaunch",
                         groups=[dict(group="code", enableClientVersions=["1.2.*"])])
        validate_targets(candidate, ["1.2.3"], ["code"])
        with self.assertRaises(ValueError):
            validate_targets(dict(candidate, activation="Immediate"))
        with self.assertRaises(ValueError):
            validate_targets(dict(candidate, host=""))
        for delta in [dict(host="win-b"), dict(runtime="None"), dict(activation="RestartRequired")]:
            with self.assertRaisesRegex(ValueError, "same player"):
                grant_data(candidate, key_id="demo", channel="qa", platform="win", sequence=1,
                           expires=int(time.time()) + 1200, revoked=[], rollout=10,
                           stable=dict(candidate, version="old", **delta))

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

    def make_stable(self):
        directory = self.root / "release-sets"
        item = json.loads((directory / "s1.json").read_bytes())
        item["version"] = "stable"
        (directory / "stable.json").write_text(json.dumps(item))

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

    def test_origin_contract_is_pinned_across_publications(self):
        openssl = shutil.which('openssl')
        key = self.root.parent / 'contract.pem'
        subprocess.run([openssl, 'genrsa', '-out', str(key), '2048'], check=True, capture_output=True)
        folder = self.root / 'release-sets'
        first = dict(json.loads((folder / 's1.json').read_bytes()), runtime='ToLua', host='A', activation='Immediate')
        (folder / 's1.json').write_text(json.dumps(first))
        options = dict(clients=['1.2.3'], groups=self.groups, key=key, key_id='qa', channel='internal',
                       platform='demo', expires=int(time.time()) + 600, revoked=[], rollout=100, openssl=openssl)
        publish_protected(self.root, 's1', self.origin, initialize=True, sequence=1, **options)
        before = list(Handler.writes)
        for change in [dict(host='B'), dict(runtime='None'), dict(activation='NextLaunch'),
                       dict(runtime='', activation='', host='')]:
            (folder / 's2.json').write_text(json.dumps(dict(first, version='s2', **change)))
            with self.assertRaisesRegex(ValueError, 'contract'):
                publish_protected(self.root, 's2', self.origin, sequence=2, **options)
            self.assertEqual(before, Handler.writes)
        (folder / 's2.json').write_text(json.dumps(dict(first, version='s2')))
        publish_protected(self.root, 's2', self.origin, sequence=2, **options)

    def test_signed_pointer_order_idempotence_hold_and_rollback(self):
        openssl = shutil.which('openssl')
        self.assertIsNotNone(openssl, 'Install OpenSSL or add Git for Windows usr/bin to PATH')
        key = self.root.parent / 'private.pem'
        subprocess.run([openssl, 'genrsa', '-out', str(key), '2048'], check=True, capture_output=True)
        self.make_stable()
        options = dict(stable_version='stable', clients=['1.2.3'], groups=self.groups, key=key, key_id='qa', channel='internal',
                       platform='demo', sequence=3, expires=int(time.time()) + 600,
                       revoked=['s0'], rollout=10, openssl=openssl)

        def send(**changes):
            return publish_protected(self.root, 's1', self.origin, **{**options, **changes})

        for change in (dict(revoked=['s1']), dict(rollout=101), dict(expires=1), dict(groups=['table'])):
            with self.assertRaises(ValueError):
                send(**change)
        self.assertEqual(Handler.writes, [])
        signed = send(initialize=True)
        self.assertEqual(Handler.files[self.pointer], signed)
        self.assertEqual(Handler.writes[-1], self.pointer)
        self.assertTrue(all(not k.endswith('current.json') for k in Handler.writes))
        self.assertEqual(json.loads(base64.b64decode(json.loads(signed)['payload']))['revoked'], ['s0'])
        expected = hashlib.sha256(signed).hexdigest()
        self.assertEqual([r['status'] for r in verify(self.url, expected)['checks']], [200] * 6)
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

    def test_expiry_during_upload_never_switches_pointer(self):
        from unittest.mock import patch
        openssl = shutil.which("openssl")
        key = self.root.parent / "key.pem"
        subprocess.run([openssl, "genrsa", "-out", str(key), "2048"], check=True, capture_output=True)
        now = int(time.time())
        options = dict(clients=["1.2.3"], groups=self.groups, key=key, key_id="qa", channel="internal",
                       platform="demo", expires=now+3600, revoked=[], rollout=100, openssl=openssl)
        old = publish_protected(self.root, "s1", self.origin, sequence=1, initialize=True, **options)
        self.make_stable()
        real = self.origin.upload
        for seq, stop in [(2, "release-sets/grants/2.json"), (3, "release-sets/.history/latest.json")]:
            with self.subTest(stop=stop), patch("publish.time") as clock:
                clock.time.return_value = now

                def delay(name, *args):
                    real(name, *args)
                    if name == stop:
                        clock.time.return_value = now + 3599

                self.origin.upload = delay
                with self.assertRaisesRegex(ValueError, "Insufficient grant lifetime"):
                    publish_protected(self.root, "s1", self.origin, sequence=seq, **options)
                self.assertEqual(Handler.files[self.pointer], old)
                if seq == 2:
                    self.assertEqual(Handler.files["/content/release-sets/.history/latest.json"], old)
        self.origin.upload = real
        with self.assertRaisesRegex(ValueError, "divergent"):
            publish_protected(self.root, "s1", self.origin, sequence=4, **options)
        head = Handler.files["/content/release-sets/.history/latest.json"]
        publish_protected(self.root, "s1", self.origin, sequence=4,
                          recover_sha256=hashlib.sha256(head).hexdigest(), **options)

    def test_stable_required_and_both_lanes_checked(self):
        openssl = shutil.which("openssl")
        key = self.root.parent / "key.pem"
        subprocess.run([openssl, "genrsa", "-out", str(key), "2048"], check=True, capture_output=True)
        self.make_stable()
        options = dict(clients=["1.2.3"], groups=self.groups, key=key, key_id="qa", channel="internal",
                       platform="demo", sequence=1, expires=int(time.time())+3600,
                       revoked=[], rollout=10, openssl=openssl, initialize=True)

        def send(**changes):
            return publish_protected(self.root, "s1", self.origin, **{**options, **changes})

        for changes in ({}, {"rollout": 0}, {"stable_version": "s1"},
                        {"stable_version": "stable", "revoked": ["stable"]},
                        {"stable_version": "stable", "min_validity_seconds": 4000}):
            with self.assertRaises(ValueError):
                send(**changes)
        self.assertEqual(Handler.writes, [])
        signed = send(stable_version="stable", rollout=0, edge_urls=[self.url])
        grant = json.loads(base64.b64decode(json.loads(signed)["payload"]))
        self.assertEqual(grant["stable"]["version"], "stable")
        self.assertEqual(grant["rollout"], 0)


    def edge_send(self, **changes):
        key = self.root.parent / "key.pem"
        openssl = shutil.which("openssl")
        if not key.exists():
            subprocess.run([openssl, "genrsa", "-out", str(key), "2048"], check=True, capture_output=True)
        if not hasattr(self, 'expiry'):
            self.expiry = int(time.time()) + 3600
        self.report = self.root.parent / "edge.json"
        options = dict(clients=["1.2.3"], groups=self.groups, key=key, key_id="qa", channel="internal",
                       platform="demo", sequence=1, expires=self.expiry, edge_urls=[self.url], edge_report=self.report,
                       revoked=[], rollout=100, openssl=openssl, initialize=True)
        return publish_protected(self.root, "s1", self.origin, **{**options, **changes})

    def test_preflight_failure_does_not_advance_history(self):
        with self.assertRaisesRegex(ValueError, 'not supported'):
            self.edge_send(require_range=True)
        self.assertNotIn(self.pointer, Handler.files)
        self.assertNotIn('/content/release-sets/.history/latest.json', Handler.files)
        record = json.loads(self.report.read_bytes())
        self.assertEqual((record['phase'], record['result']), ('pre', 'failed'))
        self.assertEqual(record['probes'][0]['kind'], 'canary')
        signed = self.edge_send()
        self.assertEqual(Handler.files[self.pointer], signed)

    def test_failure_on_second_edge_preserves_publication(self):
        signed = self.edge_send()
        head = '/content/release-sets/.history/latest.json'
        with self.assertRaisesRegex(ValueError, '404'):
            self.edge_send(sequence=2, initialize=False, edge_urls=[self.url, self.url.replace('/content/', '/missing/')])
        self.assertEqual((Handler.files[self.pointer], Handler.files[head]), (signed, signed))
        record = json.loads(self.report.read_bytes())
        self.assertEqual(record["probes"][-1]["endpoint"], 1)
        self.assertNotIn(self.url, self.report.read_text())

    def test_stale_post_probe_can_retry(self):
        from unittest.mock import patch
        with patch("check_edge.verify", side_effect=ValueError("stale")):
            with self.assertRaisesRegex(ValueError, 'stale'):
                self.edge_send()
        record = json.loads(self.report.read_bytes())
        self.assertEqual((record['phase'], record['result']), ('post', 'failed'))
        signed = Handler.files[self.pointer]
        writes = len(Handler.writes)
        self.assertEqual(self.edge_send(initialize=False), signed)
        self.assertEqual(len(Handler.writes), writes)

    def test_report_two_phases_both_lanes(self):
        self.make_stable()
        signed = self.edge_send(stable_version="stable", rollout=10, deep_edge=True)
        record = json.loads(self.report.read_bytes())
        self.assertEqual(record['expectedSha256'], hashlib.sha256(signed).hexdigest())
        self.assertEqual([x['phase'] for x in record['probes']], ['pre', 'post'])
        for probe in record['probes']:
            self.assertEqual({x['lane'] for x in probe['checks']}, {'stable', 'release'})
            self.assertEqual(probe['sequence'], 1)

    def test_edge_options_validate_before_upload(self):
        for changes in (dict(edge_timeout=0), dict(edge_timeout=float('nan')), dict(edge_timeout=-3),
                        dict(edge_timeout=float('inf')), dict(edge_urls=[])):
            with self.assertRaises(ValueError):
                self.edge_send(**changes)
        self.assertFalse(Handler.writes)

    def test_deadline_before_cas(self):
        from unittest.mock import patch
        from check_edge import EdgeGate
        original = EdgeGate.preflight

        def delayed(gate, path, digest):
            original(gate, path, digest)
            gate.deadline = time.monotonic() - 1

        with patch.object(EdgeGate, "preflight", delayed), self.assertRaises(TimeoutError):
            self.edge_send()
        self.assertNotIn(self.pointer, Handler.files)
        self.assertNotIn('/content/release-sets/.history/latest.json', Handler.files)

    def test_expiration_in_preflight(self):
        from unittest.mock import patch
        import check_edge
        original = check_edge.verify_content
        with patch("time.time", return_value=time.time()) as clock:
            def delay(*args):
                result = original(*args)
                clock.return_value += 3550
                return result
            with patch("check_edge.verify_content", side_effect=delay):
                with self.assertRaisesRegex(ValueError, 'lifetime'):
                    self.edge_send()
        self.assertNotIn(self.pointer, Handler.files)
        self.assertNotIn('/content/release-sets/.history/latest.json', Handler.files)

    def test_history_cas_recovery_and_trust(self):
        openssl = shutil.which("openssl")
        key = self.root.parent / "one.pem"
        rotated = self.root.parent / "two.pem"
        old_public = self.root.parent / "old.pub"
        for k in (key, rotated):
            subprocess.run([openssl, "genrsa", "-out", str(k), "2048"], check=True, capture_output=True)
        old_public.write_bytes(subprocess.check_output([openssl, "rsa", "-in", str(key), "-pubout"]))
        options = dict(clients=["1.2.3"], groups=self.groups, key=key, key_id="qa", channel="internal",
                       platform="demo", sequence=12, expires=int(time.time()) + 3600,
                       revoked=["bad"], rollout=100, openssl=openssl)

        def send(**changes):
            return publish_protected(self.root, "s1", self.origin, **{**options, **changes})

        def refused(**changes):
            before = Handler.files.copy()
            with self.assertRaises((ValueError, RuntimeError)):
                send(**changes)
            self.assertEqual(Handler.files, before)

        state = "/content/release-sets/.history/latest.json"
        immutable = "/content/release-sets/grants/12.json"
        refused()
        first = send(initialize=True)
        digest = hashlib.sha256(first).hexdigest()
        self.assertEqual(Handler.files[state], first)
        refused(initialize=True)
        del Handler.files[self.pointer]
        refused(sequence=13, revoked=[])
        refused(sequence=13)
        refused(sequence=13, recover_sha256="0"*64)
        refused(sequence=13, recover_sha256=digest, revoked=[])
        refused(sequence=11, recover_sha256=digest)
        self.assertEqual(send(recover_sha256=digest), first)
        del Handler.files[state]
        refused(sequence=13)
        self.assertEqual(send(recover_sha256=digest), first)
        Handler.files[immutable] = b"corrupt"
        refused(sequence=13)
        Handler.files[immutable] = first
        wrong = json.loads(first)
        wrong["signature"] = base64.b64encode(bytes(256)).decode()
        Handler.files[state] = Handler.files[self.pointer] = json.dumps(wrong).encode()
        refused(sequence=13)
        Handler.files[state] = Handler.files[self.pointer] = first
        refused(sequence=13, key=rotated, key_id="new")
        Handler.fail = self.pointer
        with self.assertRaises(RuntimeError):
            send(sequence=13, revoked=["bad", "bad2"])
        Handler.fail = None
        next_sha = hashlib.sha256(Handler.files[state]).hexdigest()
        self.assertEqual(Handler.files[self.pointer], first)
        refused(sequence=14)
        refused(sequence=14, recover_sha256=next_sha)
        send(sequence=14, revoked=["bad", "bad2"], recover_sha256=next_sha,
             previous_public_key=old_public, key=rotated, key_id="new")
        self.assertEqual(Handler.files[state], Handler.files[self.pointer])
