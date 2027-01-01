"""Filesystem microbenchmark, run explicitly on an otherwise idle volume."""
import argparse
import json
import subprocess
import tempfile
from pathlib import Path

from test_recovery import ProcessRecoveryTests


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--full", action="store_true", help="Include 10k/50k files and 500 MiB/2 GiB objects")
    parser.add_argument("--repeat", type=int, default=100)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    if not 1 <= args.repeat <= 1000:
        parser.error("--repeat must be 1..1000")
    layouts = [(1000, 128), (1, 50 << 20)]
    if args.full:
        layouts.extend([(10000, 128), (1, 500 << 20), (50000, 128), (1, 2 << 30)])
    records = []
    try:
        ProcessRecoveryTests.setUpClass()
        for count, size in layouts:
            with tempfile.TemporaryDirectory() as root:
                raw = subprocess.check_output(["dotnet", ProcessRecoveryTests.exe, root, "measure",
                                               str(count), str(size), str(args.repeat)], text=True)
                row = json.loads(raw)
                print(row, flush=True)
                records.append(row)
                args.output.write_text(json.dumps(records, indent=2) + "\n", encoding="utf-8")
    finally:
        ProcessRecoveryTests.doClassCleanups()


if __name__ == "__main__":
    main()
