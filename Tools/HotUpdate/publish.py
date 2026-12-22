"""Deploy one immutable GGHotUpdate release to a static HTTP PUT origin."""
import argparse
import hashlib
import http.client
import json
import os
import re
from pathlib import Path
from urllib.parse import quote, urlsplit


def digest(reader):
    sha = hashlib.sha256()
    for block in iter(lambda: reader.read(1024 * 1024), b""):
        sha.update(block)
    return sha.hexdigest()


def segment(value):
    if not re.fullmatch(r"[\w-][\w.-]*", value) or value.endswith("."):
        raise ValueError("Invalid group/version")
    return value


def release_files(root, group, version):
    directory = Path(root) / segment(group) / segment(version)
    descriptor = directory / "release.json"
    info = json.loads(descriptor.read_bytes())["data"]
    if (info["version"], info["group"], info["plistName"]) != (version, group, "files.txt"):
        raise ValueError("Mismatched descriptor")
    listing = directory / "files.txt"
    contents = listing.read_bytes()
    if hashlib.sha256(contents).hexdigest() != info["manifestSha256"]:
        raise ValueError("Corrupt file list")
    entries = {}
    for line in contents.decode("utf-8").splitlines():
        name, sha, length = line.split("|")
        if (any(part in ("", ".", "..") for part in name.split("/")) or "\\" in name or ":" in name
                or name in entries or name in ("release.json", "files.txt", "achieve.zip")):
            raise ValueError("Invalid file path")
        path = directory / name
        if not path.resolve().is_relative_to(directory.resolve()) or path.stat().st_size != int(length):
            raise ValueError("Invalid file: " + name)
        entries[name] = sha
    if not entries:
        raise ValueError("Empty release")
    if info.get("archive"):
        if info["archive"] != "achieve.zip":
            raise ValueError("Unknown archive")
        entries["achieve.zip"] = info["archiveSha256"]
    entries["files.txt"] = info["manifestSha256"]
    entries["release.json"] = hashlib.sha256(descriptor.read_bytes()).hexdigest()
    for name, sha in entries.items():
        path = directory / name
        if not path.resolve().is_relative_to(directory.resolve()):
            raise ValueError("Outside release directory")
        with path.open("rb") as reader:
            if digest(reader) != sha:
                raise ValueError("Corrupt file: " + name)
    return directory, entries


class Origin:
    def __init__(self, url, token=None):
        parsed = urlsplit(url)
        local = parsed.scheme == "http" and parsed.hostname in ("127.0.0.1", "::1", "localhost")
        if (not local and parsed.scheme != "https") or parsed.username or parsed.query or parsed.fragment or not parsed.hostname:
            raise ValueError("Expected HTTPS origin or local HTTP test server")
        self.host = parsed.netloc
        self.connection = http.client.HTTPConnection if local else http.client.HTTPSConnection
        self.prefix = parsed.path.rstrip("/")
        self.headers = {"Authorization": "Bearer " + token} if token else {}

    def request(self, method, key, body=None, headers=None):
        conn = self.connection(self.host, timeout=60)
        try:
            conn.request(method, self.prefix + "/" + quote(key), body, {**self.headers, **(headers or {})})
            result = conn.getresponse()
            return result.status, result.getheader("ETag"), digest(result)
        finally:
            conn.close()

    def upload(self, key, path, sha, condition):
        with path.open("rb") as data:
            status, _, _ = self.request("PUT", key, data, {
                **condition, "Content-Length": str(path.stat().st_size),
                "Content-Type": "application/json" if key.endswith(".json") else "application/octet-stream",
                "Cache-Control": "no-cache" if key.endswith("/current.json") else "public,max-age=31536000,immutable",
            })
        if status not in (200, 201, 204):
            raise RuntimeError(f"PUT {key}: HTTP {status}")
        status, _, actual = self.request("GET", key)
        if status != 200 or actual != sha:
            raise RuntimeError("Read-back mismatch: " + key)


def deploy(root, group, version, origin):
    directory, entries = release_files(root, group, version)
    current = group + "/current.json"
    status, tag, previous = origin.request("GET", current)
    if status == 404:
        condition = {"If-None-Match": "*"}
    elif status == 200 and tag and not tag.startswith("W/"):
        condition = {"If-Match": tag}
    else:
        raise RuntimeError("Expected missing pointer or strong ETag")
    for name, sha in entries.items():
        key = f"{group}/{version}/{name}"
        code, _, actual = origin.request("GET", key)
        if code == 404:
            origin.upload(key, directory / name, sha, {"If-None-Match": "*"})
        elif code != 200 or actual != sha:
            raise RuntimeError("Immutable object conflict: " + key)
    if status != 200 or previous != entries["release.json"]:
        origin.upload(current, directory / "release.json", entries["release.json"], condition)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("root", "group", "version", "origin"):
        parser.add_argument(key)
    parser.add_argument("--apply", action="store_true", help="Upload, verify and switch the pointer")
    args = parser.parse_args()
    if args.apply:
        deploy(args.root, args.group, args.version, Origin(args.origin, os.getenv("GG_RELEASE_TOKEN")))
        print("Selected", args.group, args.version)
    else:
        print("Local verification only", list(release_files(args.root, args.group, args.version)[1]))
