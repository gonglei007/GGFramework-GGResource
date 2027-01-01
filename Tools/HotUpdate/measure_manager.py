"""Time real signed manager polls, cold promotion and rollback in isolated processes."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess

from test_recovery import ProcessRecoveryTests


def measure(case, count, repeats):
    case.setUp()
    case.create_policy()
    root = case.root
    policy = root / "keys.json"
    policy.write_text(json.dumps(dict(json.loads(policy.read_bytes()), requireRollback=True)))
    digest = hashlib.sha256(bytes(128)).hexdigest()
    for n in (1, 2, 3):
        name = f"v{n}"
        manifest = "".join(f"{name}-{i:06d}|{digest}|128\n" for i in range(count)).encode()
        (root / (name + ".txt")).write_bytes(manifest)
        group = dict(group="table", version=name, plistName="files.txt", dataUrlList=["./"],
                     enableClientVersions=["1.*.*"], manifestSha256=hashlib.sha256(manifest).hexdigest())
        release = dict(version=name, groups=[group], runtime="None", host="matrix", activation="NextLaunch")
        (root / (name + ".grant")).write_bytes(case.issue(release, n))
    result = {"filesPerVersion": count, "fileBytes": 128, "confirmed": ["v1", "v2"]}
    for action in ("poll", "promote", "rollback"):
        raw = subprocess.check_output(["dotnet", case.exe, root, "benchmark-" + action, str(repeats)],
                                      text=True, timeout=1800)
        result[action] = json.loads(raw)
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--counts", type=int, nargs="+", default=[1000])
    parser.add_argument("--repeat", type=int, default=10)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    if not 1 <= args.repeat <= 1000 or any(not 1 <= n <= 50000 for n in args.counts):
        parser.error("Use 1..50000 files per version and 1..1000 repetitions")
    data = []
    try:
        ProcessRecoveryTests.setUpClass()
        for count in args.counts:
            record = measure(ProcessRecoveryTests(), count, args.repeat)
            print(record, flush=True)
            data.append(record)
            args.output.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    finally:
        ProcessRecoveryTests.doClassCleanups()
