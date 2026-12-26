"""Round-trip actual editor releases against a local conditional PUT origin."""
import hashlib
import json
import shutil
import subprocess
import time
import tempfile
import sys
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

from publish import Origin, deploy, publish_protected
from check_edge import verify as check_edge


class Handler(BaseHTTPRequestHandler):
    files = {}
    writes = []
    fail = None
    ranges = False

    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path not in self.files:
            self.send_error(404)
            return
        body = self.files[self.path]
        if self.ranges and self.headers.get("Range"):
            start = int(self.headers["Range"].removeprefix("bytes=").removesuffix("-"))
            self.send_response(206)
            self.send_header("Content-Range", f"bytes {start}-{len(body)-1}/{len(body)}")
            body = body[start:]
        else:
            self.send_response(200)
        self.send_header("ETag", '"' + hashlib.sha256(body).hexdigest() + '"')
        self.end_headers()
        self.wfile.write(body)

    def do_PUT(self):
        data = self.rfile.read(int(self.headers["Content-Length"]))
        if self.path == self.fail:
            self.send_error(500)
            return
        prior = self.files.get(self.path)
        if prior is None:
            valid = self.headers.get("If-None-Match") == "*"
        else:
            valid = self.headers.get("If-Match") == '"' + hashlib.sha256(prior).hexdigest() + '"'
        if not valid:
            self.send_error(412)
            return
        self.files[self.path] = data
        self.writes.append(self.path)
        self.send_response(201)
        self.end_headers()


def exercise_rollout(root, origin, edge):
    openssl = shutil.which("openssl")
    if not openssl:
        raise RuntimeError("Add OpenSSL to PATH for the protected rollout drill")
    with tempfile.TemporaryDirectory() as scratch:
        key = Path(scratch) / "signing.pem"
        subprocess.run([openssl, "genrsa", "-out", str(key), "2048"], check=True, capture_output=True)
        Handler.ranges = True
        last = None
        try:
            for seq, (version, percent, withdrawn) in enumerate([
                    ("v1", 100, []), ("v2", 10, []), ("v2", 100, []),
                    ("v2", 0, []), ("v1", 100, ["v2"])], start=1):
                signed = publish_protected(root, version, origin, clients=["1.2.3"], initialize=seq == 1,
                    groups=["table", "bundle", "asset"], key=key, key_id="ephemeral",
                    channel="drill", platform="demo", sequence=seq, expires=int(time.time()) + 600,
                    revoked=withdrawn, rollout=percent, openssl=openssl,
                    stable_version="v1" if percent < 100 else None, edge_urls=[edge], require_range=True)
                digest = hashlib.sha256(signed).hexdigest()
                result = check_edge(edge, digest, require_range=True)
                assert {c["lane"] for c in result["checks"]} == ({"release", "stable"} if percent < 100 else {"release"})
                assert result["sequence"] == seq and result["version"] == version
                assert {c["group"] for c in result["checks"]} == {"table", "bundle", "asset"}
                if last:
                    try:
                        check_edge(edge, last)
                    except ValueError as error:
                        assert "Stale" in str(error)
                    else:
                        raise AssertionError("Stale envelope accepted")
                last = digest
                print(f"PASS: signed sequence {seq}, {version}, {percent}%, revoked {withdrawn}, Range 206")
        finally:
            Handler.ranges = False


def verify(root, protected=False):
    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            origin = Origin(f"http://127.0.0.1:{server.server_port}/content")
            pointer = "/content/table/current.json"
            deploy(root, "table", "v1", origin)
            baseline = Handler.files[pointer]
            assert Handler.writes[-1] == pointer
            Handler.fail = "/content/table/v2/achieve.zip"
            try:
                deploy(root, "table", "v2", origin)
            except RuntimeError as error:
                assert "HTTP 500" in str(error)
            else:
                raise AssertionError("Failed origin accepted")
            assert Handler.files[pointer] == baseline
            Handler.fail = None
            deploy(root, "table", "v2", origin)
            assert Handler.files[pointer] != baseline
            info = json.loads(Handler.files[pointer])["data"]
            # Older descriptors did not publish incremental ZIPs.
            if info.get("deltaBytes"):
                delta = Handler.files["/content/table/v2/delta.zip"]
                assert info["deltaFrom"] == "v1" and len(delta) == info["deltaBytes"]
                assert hashlib.sha256(delta).hexdigest() == info["deltaSha256"]
                with tempfile.TemporaryDirectory() as scratch:
                    directory = Path(scratch) / "table" / "v2"
                    shutil.copytree(root / "table" / "v2", directory)
                    before = list(Handler.writes)
                    for invalid in (delta[:-1], bytes([delta[0] ^ 1]) + delta[1:]):
                        (directory / "delta.zip").write_bytes(invalid)
                        try:
                            deploy(scratch, "table", "v2", origin)
                        except ValueError as error:
                            assert str(error) in ("Invalid delta size", "Corrupt file: delta.zip")
                        else:
                            raise AssertionError("Broken incremental archive accepted")
                        assert Handler.writes == before
                print("PASS: delta baseline, length, digest and rejection before PUT")
            count = len(Handler.writes)
            deploy(root, "table", "v2", origin)
            assert len(Handler.writes) == count
            deploy(root, "table", "v1", origin)
            assert Handler.files[pointer] == baseline and Handler.writes[count:] == [pointer]
            deploy(root, "asset", "v2", origin)
            assert "/content/asset/v2/Hotfix/Reward_HF.lua" in Handler.files
            print("PASS: upload, verify, partial failure, resume, idempotence, rollback and Lua")
            if (root / "release-sets").is_dir():
                marker = "/content/release-sets/current.json"
                deploy(root, "release-sets", "v1", origin)
                first = Handler.files[marker]
                start = len(Handler.writes)
                Handler.fail = "/content/bundle/v2/showcasehotfix-v2"
                try:
                    deploy(root, "release-sets", "v2", origin)
                except RuntimeError as error:
                    assert "HTTP 500" in str(error)
                else:
                    raise AssertionError("Partial set accepted")
                assert Handler.files[marker] == first
                Handler.fail = None
                deploy(root, "release-sets", "v2", origin)
                assert Handler.files[marker] != first and Handler.writes[-1] == marker
                assert [p for p in Handler.writes[start:] if p.endswith("/current.json")] == [marker]
                count = len(Handler.writes)
                deploy(root, "release-sets", "v2", origin)
                deploy(root, "release-sets", "v1", origin)
                assert Handler.writes[count:] == [marker] and Handler.files[marker] == first
                print("PASS: cross-group upload failure, retry, single pointer and rollback")
                if protected:
                    exercise_rollout(root, origin, f"http://127.0.0.1:{server.server_port}/content/release-sets/protected.json")
                    assert Handler.files[marker] == first
            elif protected:
                raise ValueError("The protected drill requires the Demo's release-sets fixtures")
        finally:
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    verify(Path(sys.argv[1]), "--protected" in sys.argv[2:])
