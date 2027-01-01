"""Publish bounded NUnit identities without parameters, failure text, paths or logs."""
import json
import re
import sys
from pathlib import Path
from xml.etree import ElementTree

IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]*(?:[.+][A-Za-z_][A-Za-z0-9_]*){0,24}")


def summarize(private):
    stages = []
    for xml in sorted(Path(private).glob("*.xml"))[:32]:
        stage = xml.stem if re.fullmatch(r"[A-Za-z0-9_-]{1,64}", xml.stem) else "unknown"
        row = dict(stage=stage, failed=0, cases=[], result="unreadable")
        stages.append(row)
        try:
            if xml.stat().st_size > 32 * 1024 * 1024:
                continue
            root = ElementTree.parse(xml).getroot()
        except (OSError, ElementTree.ParseError):
            continue
        if root.tag not in ("test-run", "test-suite"):
            continue
        row["result"] = "parsed"
        for case in root.iter("test-case"):
            if case.get("result") not in ("Failed", "Error", "Failure", "Cancelled"):
                continue
            row["failed"] += 1
            name = case.get("fullname", case.get("name", "")).split("(", 1)[0]
            if len(row["cases"]) < 20 and len(name) <= 240 and IDENTIFIER.fullmatch(name):
                if name not in row["cases"]:
                    row["cases"].append(name)
    return {"stages": stages}


if __name__ == "__main__":
    root = Path(sys.argv[1])
    output = root / "public" / "nunit-failures.json"
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(summarize(root / "private"), indent=2) + "\n", encoding="utf-8")
