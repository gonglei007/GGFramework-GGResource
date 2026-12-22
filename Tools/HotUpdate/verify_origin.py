"""Round-trip actual editor releases against a local conditional PUT origin."""
import hashlib
import sys
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

from publish import Origin, deploy


class Handler(BaseHTTPRequestHandler):
    files = {}
    writes = []
    fail = None

    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path not in self.files:
            self.send_error(404)
            return
        body = self.files[self.path]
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


def verify(root):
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
            count = len(Handler.writes)
            deploy(root, "table", "v2", origin)
            assert len(Handler.writes) == count
            deploy(root, "table", "v1", origin)
            assert Handler.files[pointer] == baseline and Handler.writes[count:] == [pointer]
            deploy(root, "asset", "v2", origin)
            assert "/content/asset/v2/Hotfix/Reward_HF.lua" in Handler.files
            print("PASS: upload, verify, partial failure, resume, idempotence, rollback and Lua")
        finally:
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    verify(Path(sys.argv[1]))
