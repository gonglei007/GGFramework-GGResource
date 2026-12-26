"""Exercise actual desktop RangeTransport against a local failed primary and healthy replica."""
import argparse
from collections import Counter
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
ENTRY = """using GGFramework.GGHotUpdate;
int switches = -1, retries = -1;
using var manager = new HotUpdateManager<MemoryStream>(args[0], "1.2.3", new[] { "asset" },
    (view, _) => Task.FromResult(new MemoryStream()), null, null, e =>
    {
        if (e.Stage == "transfer") { switches = e.MirrorSwitches; retries = e.Retries; }
    });
var options = new UpdateOptions { Concurrency = int.Parse(args[2]) };
if (await manager.UpdateAsync(new Uri(args[1]), options) != UpdateStatus.Installed)
    throw new Exception("Installation failed");
Console.WriteLine($"switches={switches} retries={retries}");
"""


def build(folder):
    network = REPO.parent / "GGFramework-GGNetwork"
    transport = network / "Transport/Runtime/Raw/RangeTransport.cs"
    if not transport.exists():
        transport = network / "GGNetwork/Assets/Scripts/GGNetwork/HTTP/Raw/RangeTransport.cs"
    versioning = REPO / "GGResource/Packages/com.gonglei.ggframework.ggresource.versioning/Runtime"
    for f in [transport, *(REPO / "HotUpdate/Runtime").glob("*.cs"), *versioning.glob("*.cs")]:
        shutil.copyfile(f, folder / f.name)
    shim = (HERE / "RecoveryProbe.cs").read_text(encoding="utf-8")
    (folder / "Entry.cs").write_text(ENTRY + shim[shim.index("namespace UnityEngine"):], encoding="utf-8")
    sdk = subprocess.check_output(["dotnet", "--version"], text=True).split(".")[0]
    (folder / "Probe.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
        <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net{sdk}.0</TargetFramework>
        <ImplicitUsings>enable</ImplicitUsings><NuGetAudit>false</NuGetAudit></PropertyGroup>
        </Project>""", encoding="utf-8")
    subprocess.run(["dotnet", "build", "-v:q", "--nologo", "-p:UseSharedCompilation=false", "-o", "out"],
                   cwd=folder, check=True, timeout=120)


def run(folder, count, concurrency, short, failure=503):
    objects = {}
    manifest = []
    for i in range(count):
        name = f"chunk/{i}"
        data = name.encode()
        manifest.append(f"{name}|{hashlib.sha256(data).hexdigest()}|{len(data)}")
        objects["/up/" + name] = data
    listing = ("\n".join(manifest) + "\n").encode()
    objects["/up/files.txt"] = listing
    group = dict(group="asset", version="v1", plistName="files.txt", enableClientVersions=["1.2.3"],
                 dataUrlList=["/down/", "/up/"], manifestSha256=hashlib.sha256(listing).hexdigest())
    objects["/current.json"] = json.dumps(dict(version="v1", groups=[group])).encode()
    counts = Counter()
    lock = threading.Lock()

    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *args):
            pass

        def do_GET(self):
            with lock:
                counts[self.path.split("/")[1]] += 1
            data = objects.get(self.path)
            self.send_response(200 if data else failure)
            self.send_header("Content-Length", str(len(data or b"")))
            if short:
                self.send_header("Connection", "close")
            self.end_headers()
            if data:
                self.wfile.write(data)

    class LocalOrigin(ThreadingHTTPServer):
        request_queue_size = 64

    with LocalOrigin(("127.0.0.1", 0), Handler) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            endpoint = f"http://127.0.0.1:{server.server_port}/current.json"
            subprocess.run(["dotnet", folder / "out/Probe.dll", folder / "root", endpoint, str(concurrency)],
                           timeout=240, check=True)
        finally:
            server.shutdown()
            print(Handler.protocol_version, "close" if short else "keep-alive", count, dict(counts))
    if counts["up"] < count + 1 or counts["down"] > 32:
        raise RuntimeError("Unexpected request count")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--files", type=int, default=1000)
    parser.add_argument("--concurrency", type=int, default=4)
    parser.add_argument("--short", action="store_true")
    parser.add_argument("--status", type=int, choices=[404, 503], default=503)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        build(root)
        run(root, args.files, args.concurrency, args.short, args.status)
