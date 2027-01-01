"""Deploy one immutable group or a release-sets descriptor to a static HTTP PUT origin."""
import argparse
import base64
import subprocess
import tempfile
import time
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

    def read_envelope(self, key, tag):
        conn = self.connection(self.host, timeout=60)
        try:
            conn.request("GET", self.prefix + "/" + quote(key), headers={**self.headers, "If-Match": tag})
            response = conn.getresponse()
            if response.status != 200 or response.getheader("ETag") != tag:
                raise RuntimeError("Pointer changed during preflight")
            raw = response.read(8 * 1024 * 1024 + 1)
            if len(raw) > 8 * 1024 * 1024:
                raise ValueError("Oversize grant")
            return raw
        finally:
            conn.close()

    def upload(self, key, path, sha, condition):
        with path.open("rb") as data:
            status, _, _ = self.request("PUT", key, data, {
                **condition, "Content-Length": str(path.stat().st_size),
                "Content-Type": "application/json" if key.endswith(".json") else "application/octet-stream",
                "Cache-Control": "no-cache" if key in ("release-sets/protected.json", STATE) or key.endswith("/current.json") else "public,max-age=31536000,immutable",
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


def runtime_contract(release):
    return tuple(release.get(k) or "" for k in ("runtime", "host", "activation"))


def validate_targets(release, clients=(), groups=()):
    """Reject an unusable set before contacting an origin."""
    runtime, host, activation = runtime_contract(release)
    if runtime or host or activation:
        segment(runtime)
        segment(host)
        if activation not in ("Immediate", "NextLaunch", "RestartRequired") or (
                runtime == "HybridCLR" and activation == "Immediate"):
            raise ValueError("Incompatible activation policy")
        if runtime == "HybridCLR" and not any(g["group"] == "code" for g in release["groups"]):
            raise ValueError("Missing HybridCLR code group")
    if groups and set(groups) != {g["group"] for g in release["groups"]}:
        raise ValueError("Required groups differ from the release")
    possible = {("*", "*", "*")}
    for info in release["groups"]:
        patterns = info.get("enableClientVersions")
        if not isinstance(patterns, list) or not patterns or any(
                not isinstance(p, str) or not re.fullmatch(r"(?:[0-9]+|\*)(?:\.(?:[0-9]+|\*)){2}", p)
                for p in patterns):
            raise ValueError("Invalid client patterns")
        possible = {tuple(b if a == "*" else a for a, b in zip(left, right))
                    for left in possible for right in (p.split(".") for p in patterns)
                    if all(a == "*" or b == "*" or a == b for a, b in zip(left, right))}
        if not possible:
            raise ValueError("No common client version")
    for client in clients:
        if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", client) or not any(
                all(a == "*" or a == b for a, b in zip(pattern, client.split("."))) for pattern in possible):
            raise ValueError("Unsupported target client: " + client)


def grant_data(release, *, key_id, channel, platform, sequence, expires, revoked, rollout, stable=None, **_):
    if not 0 < sequence < 2**63 or not time.time() < expires < 2**63 or not 0 <= rollout <= 100:
        raise ValueError("Invalid grant limits")
    if release["version"] in revoked or len(set(revoked)) != len(revoked):
        raise ValueError("Invalid withdrawal list")
    for value in [key_id, channel, platform, *revoked]:
        if not re.fullmatch(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*", value) or value.endswith("."):
            raise ValueError("Invalid grant identifier")
    grant = dict(keyId=key_id, channel=channel, platform=platform, sequence=sequence,
                 expiresUtc=expires, revoked=sorted(revoked), rollout=rollout, release=release)
    if stable is not None:
        if runtime_contract(stable) != runtime_contract(release):
            raise ValueError("Stable release requires the same player and runtime")
        if stable["version"] == release["version"] or stable["version"] in revoked:
            raise ValueError("Stable version must be distinct and not withdrawn")
        grant["stable"] = stable
    return json.dumps(grant, ensure_ascii=False, separators=(",", ":"), sort_keys=True).encode()


def sign_set(release, *, key, key_id, openssl, **options):
    data = grant_data(release, key_id=key_id, **options)
    # Keep signing material outside the artifact tree. OpenSSL signs bytes, never a re-serialized runtime object.
    def run(*args, body=None):
        return subprocess.run([openssl, *args], input=body, stdout=subprocess.PIPE, check=True).stdout
    public = run("rsa", "-in", str(key), "-pubout")
    signature = run("dgst", "-sha256", "-sign", str(key), body=data)
    if len(signature) < 256:
        raise ValueError("An RSA signing key of at least 2048 bits is required")
    with tempfile.TemporaryDirectory() as directory:
        pem, sig = Path(directory) / "pub.pem", Path(directory) / "sig"
        pem.write_bytes(public)
        sig.write_bytes(signature)
        run("dgst", "-sha256", "-verify", str(pem), "-signature", str(sig), body=data)
    return json.dumps(dict(keyId=key_id, payload=base64.b64encode(data).decode(),
                           signature=base64.b64encode(signature).decode()), separators=(",", ":")).encode()


STATE = "release-sets/.history/latest.json"


def verified_prior(raw, options, previous_public_key):
    envelope = json.loads(raw)
    payload = base64.b64decode(envelope["payload"], validate=True)
    signature = base64.b64decode(envelope["signature"], validate=True)
    openssl = options["openssl"]
    with tempfile.TemporaryDirectory() as scratch:
        pem, sig = Path(scratch) / "p.pem", Path(scratch) / "s.bin"
        sig.write_bytes(signature)
        pem.write_bytes(subprocess.check_output([openssl, "rsa", "-in", str(options["key"]), "-pubout"]))
        trusted = [pem] + ([previous_public_key] if previous_public_key else [])
        if not any(subprocess.run([openssl, "dgst", "-sha256", "-verify", str(key), "-signature", str(sig)],
                                  input=payload, capture_output=True).returncode == 0 for key in trusted):
            raise ValueError("Untrusted publication history")
    grant = json.loads(payload)
    if grant["keyId"] != envelope["keyId"] or grant["channel"] != options["channel"] or grant["platform"] != options["platform"]:
        raise ValueError("Mismatched publication scope")
    # Expiry restricts execution, not the lifetime of a withdrawal.
    return grant


def publish_protected(root, version, origin, *, clients, groups, initialize=False,
                      recover_sha256=None, previous_public_key=None, stable_version=None,
                      min_validity_seconds=300, edge_urls=(), require_range=False, deep_edge=False,
                      edge_timeout=300, edge_report=None, **options):
    if not clients or not groups:
        raise ValueError("Protected publication requires target clients and exact groups")
    objects, selected = plan(root, "release-sets", version)
    path, expected = objects[selected]
    raw = path.read_bytes()
    if hashlib.sha256(raw).hexdigest() != expected:
        raise ValueError("Release changed during signing")
    release = json.loads(raw)
    validate_targets(release, clients, groups)
    if Path(options["key"]).resolve().is_relative_to(Path(root).resolve()):
        raise ValueError("Signing key must be outside release root")
    if options["rollout"] < 100 and not stable_version:
        raise ValueError("Partial or paused rollout requires --stable-version")
    if stable_version:
        stable_objects, stable_key = plan(root, "release-sets", stable_version)
        stable_path, expected_stable = stable_objects[stable_key]
        stable_raw = stable_path.read_bytes()
        if hashlib.sha256(stable_raw).hexdigest() != expected_stable:
            raise ValueError("Stable release changed")
        options["stable"] = json.loads(stable_raw)
        validate_targets(options["stable"], clients, groups)
        for name, item in stable_objects.items():
            if name in objects and item[1] != objects[name][1]:
                raise ValueError("Conflicting stable object: " + name)
            objects[name] = item
    if min_validity_seconds < 1:
        raise ValueError("Expected a positive minimum validity")
    from check_edge import EdgeGate, remaining
    if edge_report and not edge_urls:
        raise ValueError("--edge-report requires --edge-url")
    if edge_urls and origin is None:
        raise ValueError("Edge checks require a publication origin")
    gate = EdgeGate(edge_urls, require_range, deep_edge, edge_timeout, edge_report)
    if deep_edge and not edge_urls:
        raise ValueError("--deep-edge requires --edge-url")
    if require_range and not edge_urls:
        raise ValueError("Specify --edge-url with --require-range")

    def check_time():
        # Recheck between the two conditional writes as well as inside HTTP reads.
        if gate.deadline is not None:
            remaining(gate.deadline)
        if options["expires"] - time.time() < min_validity_seconds:
            raise ValueError("Insufficient grant lifetime remaining")

    # Validate metadata and expiration before PUT. Sign only after the immutable
    # content has been read back. Same-sequence retries must match byte for byte.
    grant_data(release, **options)
    check_time()
    with tempfile.TemporaryDirectory() as directory:
        signed_path = Path(directory) / "grant.json"
        selected = f"release-sets/grants/{options['sequence']}.json"

        def issue():
            check_time()
            signed = sign_set(release, **options)
            if len(signed) > 8 * 1024 * 1024:
                raise ValueError("Signed pointer exceeds the default client metadata limit")
            check_time()
            signed_path.write_bytes(signed)
            return signed_path, hashlib.sha256(signed).hexdigest()

        if origin is None:
            return issue()[0].read_bytes()
        # Keep legacy pointers separate. Both endpoints live beside the same relative group URLs.
        upload_plan(objects, selected, "release-sets/protected.json", origin,
                    dict(options, contract=runtime_contract(release)),
                    initialize, recover_sha256, previous_public_key, issue, check_time,
                    gate.preflight if edge_urls else None)
        signed = signed_path.read_bytes()
        if edge_urls:
            gate.run("post", hashlib.sha256(signed).hexdigest())
        check_time()
        return signed


def plan(root, group, version):
    """Validate every file before any PUT. A set never moves standalone group pointers."""
    objects = {}
    if group == "release-sets":
        descriptor = Path(root) / group / (segment(version) + ".json")
        payload = descriptor.read_bytes()
        release = json.loads(payload)
        if version.lower() in ("current", "protected") or release["version"] != version or not release["groups"]:
            raise ValueError("Invalid release set")
        validate_targets(release)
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
    upload_plan(objects, selected, group + "/current.json", origin)


def condition(status, tag):
    if status == 404:
        return {"If-None-Match": "*"}
    if status == 200 and tag and not tag.startswith("W/"):
        return {"If-Match": tag}
    raise RuntimeError("Expected missing pointer or strong ETag")


def upload_plan(objects, selected, current, origin, protection=None, initialize=False,
                recover_sha256=None, previous_public_key=None, issue=None, check_time=None, preflight=None):
    status, tag, previous = origin.request("GET", current)
    switch = condition(status, tag)
    if protection is not None:
        code, etag, head = origin.request("GET", STATE)
        checkpoint = condition(code, etag)
        if initialize:
            if recover_sha256 or status != 404 or code != 404:
                raise ValueError("Initialize only an empty environment")
        else:
            if status == 404 and code == 404:
                raise ValueError("Missing history and pointer. Restore trusted history or explicitly initialize")
            divergent = status != 200 or code != 200 or head != previous
            if divergent and not recover_sha256:
                raise ValueError("Missing or divergent publication state. Require trusted recovery digest")
            authoritative = head if code == 200 else previous
            if recover_sha256 and recover_sha256.lower() != authoritative:
                raise ValueError("Unexpected recovery digest")
            for name, validator, digest_value in [(STATE, etag, head), (current, tag, previous)]:
                if name == STATE and code == 404 or name == current and (status == 404 or not divergent):
                    continue
                raw = origin.read_envelope(name, validator)
                if hashlib.sha256(raw).hexdigest() != digest_value:
                    raise RuntimeError("Publication changed while verifying history")
                prior = verified_prior(raw, protection, previous_public_key)
                # Check both checkpoint and public pointer, including recovery and key rotation.
                # No immutable object or mutable pointer has been uploaded at this point.
                if runtime_contract(prior["release"]) != protection["contract"]:
                    raise ValueError("Player contract changed. Publish to a separate origin prefix")
                immutable = f"release-sets/grants/{prior['sequence']}.json"
                recorded, _, checksum = origin.request("GET", immutable)
                if recorded != 200 or checksum != digest_value:
                    raise ValueError("Inconsistent immutable grant history")
                if not set(prior["revoked"]).issubset(protection["revoked"]):
                    raise ValueError("Withdrawal list must include previously revoked versions")
                sequence = protection["sequence"]
                if prior["sequence"] > sequence or (prior["sequence"] == sequence and digest_value != issue()[1]):
                    raise ValueError("Sequence must advance, including on rollback")
    def ensure_object(key, path, sha):
        code, _, actual = origin.request("GET", key)
        if code == 404:
            origin.upload(key, path, sha, {"If-None-Match": "*"})
        elif code != 200 or actual != sha:
            raise RuntimeError("Immutable object conflict: " + key)
    for key, (path, sha) in objects.items():
        ensure_object(key, path, sha)
    if protection is not None:
        path, sha = issue()
        ensure_object(selected, path, sha)
        if preflight:
            preflight(path, sha)
    else:
        path, sha = objects[selected]
    # CAS the signed checkpoint before advancing the public pointer. A stopped
    # writer leaves a detectable divergence, never an unrecorded public decision.
    if protection is not None and ("If-None-Match" in checkpoint or head != sha):
        check_time()
        origin.upload(STATE, path, sha, checkpoint)
    if status != 200 or previous != sha:
        if protection is not None:
            check_time()
        origin.upload(current, path, sha, switch)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("root", "group", "version", "origin"):
        parser.add_argument(key)
    parser.add_argument("--apply", action="store_true", help="Upload, verify and switch the pointer")
    parser.add_argument("--sign-key", type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--initialize", action="store_true")
    mode.add_argument("--recover-sha256")
    parser.add_argument("--previous-public-key", type=Path)
    parser.add_argument("--stable-version")
    parser.add_argument("--min-validity-seconds", type=int)
    parser.add_argument("--edge-url", action="append", default=[])
    parser.add_argument("--require-range", action="store_true")
    parser.add_argument("--deep-edge", action="store_true")
    parser.add_argument("--edge-timeout", type=float)
    parser.add_argument("--edge-report", type=Path)
    parser.add_argument("--openssl", default="openssl")
    for field in ("key-id", "channel", "platform"):
        parser.add_argument("--" + field)
    for field in ("sequence", "expires", "rollout"):
        parser.add_argument("--" + field, type=int)
    for field in ("client", "require-group", "revoke"):
        parser.add_argument("--" + field, action="append", default=[])
    args = parser.parse_args()
    if (args.edge_timeout is not None or args.edge_report) and not args.edge_url:
        parser.error("Specify --edge-url to configure edge checks")
    if (args.edge_url or args.deep_edge or args.require_range) and not args.apply:
        parser.error("Edge verification requires --apply")
    protected = [args.sign_key, args.key_id, args.channel, args.platform, args.sequence, args.expires, args.rollout]
    if any(v is not None for v in protected + [args.stable_version, args.min_validity_seconds]) or args.edge_url or args.deep_edge or args.require_range or args.client or args.require_group or args.revoke or args.initialize or args.recover_sha256 or args.previous_public_key:
        if args.group != "release-sets" or any(v is None for v in protected):
            parser.error("Specify all signing options for release-sets, including --rollout")
        signed = publish_protected(args.root, args.version,
            Origin(args.origin, os.getenv("GG_RELEASE_TOKEN")) if args.apply else None,
            clients=args.client, groups=args.require_group, initialize=args.initialize,
            stable_version=args.stable_version, edge_urls=args.edge_url, require_range=args.require_range, deep_edge=args.deep_edge,
            edge_timeout=300 if args.edge_timeout is None else args.edge_timeout, edge_report=args.edge_report,
            min_validity_seconds=300 if args.min_validity_seconds is None else args.min_validity_seconds,
            recover_sha256=args.recover_sha256, previous_public_key=args.previous_public_key, key=args.sign_key, key_id=args.key_id,
            channel=args.channel, platform=args.platform, sequence=args.sequence, expires=args.expires,
            revoked=args.revoke, rollout=args.rollout, openssl=args.openssl)
        print("Selected protected" if args.apply else "Verified locally", args.version, hashlib.sha256(signed).hexdigest())
    elif args.apply:
        deploy(args.root, args.group, args.version, Origin(args.origin, os.getenv("GG_RELEASE_TOKEN")))
        print("Selected", args.group, args.version)
    else:
        print("Local verification only", list(plan(args.root, args.group, args.version)[0]))
