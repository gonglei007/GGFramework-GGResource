"""Deploy one immutable group or a release-sets descriptor to a static HTTP PUT origin."""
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
                or name in entries or name in ("release.json", "files.txt", "achieve.zip", "delta.zip")):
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
        if info.get("archiveBytes") and (directory / "achieve.zip").stat().st_size != info["archiveBytes"]:
            raise ValueError("Invalid archive size")
        entries["achieve.zip"] = info["archiveSha256"]
    if info.get("deltaBytes"):
        segment(info["deltaFrom"])
        if (directory / "delta.zip").stat().st_size != info["deltaBytes"]:
            raise ValueError("Invalid delta size")
        entries["delta.zip"] = info["deltaSha256"]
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


def normalized_group(info):
    # Older immutable descriptors omit the fields added in preview.4. Unity
    # materializes missing strings as "" and missing Int64 fields as zero.
    result = dict(info)
    for name in ("archiveBytes", "deltaBytes"):
        if name in result and type(result[name]) is not int:
            raise ValueError("Invalid archive length")
        result.setdefault(name, 0)
    for name in ("deltaFrom", "deltaSha256"):
        if result.get(name) is None:
            result[name] = ""
    return result


def plan(root, group, version):
    """Validate every file before any PUT. A set never moves standalone group pointers."""
    objects = {}
    if group == "release-sets":
        descriptor = Path(root) / group / (segment(version) + ".json")
        payload = descriptor.read_bytes()
        release = json.loads(payload)
        if version.lower() == "current" or release["version"] != version or not release["groups"]:
            raise ValueError("Invalid release set")
        names = set()
        for pinned in release["groups"]:
            name, rev = pinned["group"], pinned["version"]
            if name.lower() in names or name.lower() == group:
                raise ValueError("Duplicate or reserved group")
            names.add(name.lower())
            files, key = plan(root, name, rev)
            expected = json.loads(files[key][0].read_bytes())["data"]
            expected["dataUrlList"] = [url if urlsplit(url).scheme or url.startswith("/") else f"../{name}/{url}"
                                       for url in expected["dataUrlList"]]
            if normalized_group(expected) != normalized_group(pinned):
                raise ValueError("Release set differs from group: " + name)
            objects.update(files)
        key = f"{group}/{version}.json"
        objects[key] = descriptor, hashlib.sha256(payload).hexdigest()
        return objects, key
    directory, entries = release_files(root, group, version)
    for name, sha in entries.items():
        objects[f"{group}/{version}/{name}"] = directory / name, sha
    return objects, f"{group}/{version}/release.json"


def deploy(root, group, version, origin):
    objects, selected = plan(root, group, version)
    current = group + "/current.json"
    status, tag, previous = origin.request("GET", current)
    if status == 404:
        condition = {"If-None-Match": "*"}
    elif status == 200 and tag and not tag.startswith("W/"):
        condition = {"If-Match": tag}
    else:
        raise RuntimeError("Expected missing pointer or strong ETag")
    for key, (path, sha) in objects.items():
        code, _, actual = origin.request("GET", key)
        if code == 404:
            origin.upload(key, path, sha, {"If-None-Match": "*"})
        elif code != 200 or actual != sha:
            raise RuntimeError("Immutable object conflict: " + key)
    path, sha = objects[selected]
    if status != 200 or previous != sha:
        origin.upload(current, path, sha, condition)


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
        print("Local verification only", list(plan(args.root, args.group, args.version)[0]))
