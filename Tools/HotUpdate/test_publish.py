"""Preflight compatibility: no network requests or production origin required."""
import hashlib
import json
from pathlib import Path
import tempfile
import unittest

from publish import plan


class MixedReleaseTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        directory = self.root / "table/v1"
        directory.mkdir(parents=True)
        body = b"id,coins\n1,10\n"
        (directory / "items.csv").write_bytes(body)
        listing = f"items.csv|{hashlib.sha256(body).hexdigest()}|{len(body)}\n".encode()
        (directory / "files.txt").write_bytes(listing)
        old = dict(group="table", version="v1", plistName="files.txt",
                   manifestSha256=hashlib.sha256(listing).hexdigest(), dataUrlList=["./v1/"],
                   enableClientVersions=["1.2.*"])
        self.source = directory / "release.json"
        self.original = json.dumps(dict(code=200, data=old)).encode()
        self.source.write_bytes(self.original)
        self.pinned = dict(old, dataUrlList=["../table/./v1/"], archiveBytes=0,
                           deltaBytes=0, deltaFrom="", deltaSha256="")
        (self.root / "release-sets").mkdir()

    def verify(self, **changes):
        descriptor = dict(version="s1", groups=[dict(self.pinned, **changes)])
        (self.root / "release-sets/s1.json").write_text(json.dumps(descriptor), encoding="utf-8")
        return plan(self.root, "release-sets", "s1")

    def test_editor_defaults_preserve_immutable_group(self):
        for changes in ({}, dict(deltaFrom=None, deltaSha256=None)):
            objects, key = self.verify(**changes)
            self.assertEqual(key, "release-sets/s1.json")
            self.assertIn("table/v1/items.csv", objects)
            self.assertEqual(self.original, self.source.read_bytes())

    def test_reject_real_differences_before_upload(self):
        for key, value in dict(archiveBytes=1, deltaBytes=1, deltaFrom="v0", deltaSha256="a"*64,
                               dataUrlList=["/elsewhere/"], enableClientVersions=["*.*.*"],
                               manifestSha256="0"*64, other="unknown").items():
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "differs from group"):
                self.verify(**{key: value})

    def test_false_is_not_a_numeric_length(self):
        with self.assertRaisesRegex(ValueError, "Invalid archive length"):
            self.verify(archiveBytes=False)
