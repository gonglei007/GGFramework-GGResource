"""Crash the writer at a transaction boundary and recover in a fresh process."""
import json
import hashlib
import base64
import time
from publish import sign_set
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import uuid

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]


class ProcessRecoveryTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        scratch = tempfile.TemporaryDirectory()
        cls.addClassCleanup(scratch.cleanup)
        cls.build = Path(scratch.name)
        sdk = int(subprocess.check_output(["dotnet", "--version"], text=True).split(".")[0])
        if sdk < 8:
            raise RuntimeError("Requires .NET SDK 8 or newer")
        runtime = REPO / "HotUpdate/Runtime"
        manifest = REPO / "GGResource/Packages/com.gonglei.ggframework.ggresource.versioning/Runtime"
        for source in [HERE / "RecoveryProbe.cs", HERE / "CandidateProbe.cs", HERE / "ReadinessProbe.cs", HERE / "PollProbe.cs",
                       *runtime.glob("*.cs"), *manifest.glob("*.cs")]:
            shutil.copyfile(source, cls.build / source.name)
        (cls.build / "Recovery.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net{sdk}.0</TargetFramework>
          <ImplicitUsings>enable</ImplicitUsings><NuGetAudit>false</NuGetAudit></PropertyGroup>
        </Project>""", encoding="utf-8")
        subprocess.run(["dotnet", "build", "-v:q", "--nologo", "-p:UseSharedCompilation=false", "-o", "out"],
                       cwd=cls.build, check=True, timeout=100)
        cls.exe = cls.build / "out/Recovery.dll"

    def setUp(self):
        self.root = self.build / uuid.uuid4().hex
        self.root.mkdir()

    def invoke(self, phase):
        candidate = uuid.uuid4().hex
        result = subprocess.run(["dotnet", self.exe, self.root, phase, candidate], timeout=20)
        self.assertEqual(result.returncode, 0 if phase == "recover" else 77)
        return self.root / candidate

    def create_policy(self, key_id="demo"):
        openssl = shutil.which("openssl")
        self.assertIsNotNone(openssl)
        key = self.root / (key_id + ".pem")
        subprocess.run([openssl, "genrsa", "-out", str(key), "2048"], check=True, capture_output=True)
        modulus = subprocess.check_output([openssl, "rsa", "-in", str(key), "-noout", "-modulus"],
                                          text=True).strip().split("=")[1]
        policy = dict(channel="qa", platform="test", failureLimit=2, bucket=5,
                      keys=[dict(id=key_id, exponent="AQAB",
                                 modulus=base64.b64encode(bytes.fromhex(modulus)).decode())])
        (self.root / "keys.json").write_text(json.dumps(policy))
        return openssl, key

    def test_signed_grant_interop_and_process_death_after_startup(self):
        openssl, key = self.create_policy()
        grant = sign_set(dict(version="s1", groups=[dict(group="table", version="v1", manifestSha256="0"*64)]),
                         key=key, key_id="demo", channel="qa", platform="test", sequence=1,
                         expires=int(time.time()) + 3600, revoked=["old"], rollout=10, openssl=openssl)
        (self.root / "signed.json").write_bytes(grant)
        for phase, expected in [("start", 77), ("confirm", 0), ("start", 77), ("start", 77), ("recover", 0)]:
            result = subprocess.run(["dotnet", self.exe, self.root, "protected-" + phase, "unused"], timeout=20)
            self.assertEqual(result.returncode, expected)

    def publish(self, key, version, sequence, key_id="demo", ttl=3600, revoked=None, **contract):
        body = version.encode()
        listing = f"x|{hashlib.sha256(body).hexdigest()}|{len(body)}\n".encode()
        (self.root / "x").write_bytes(body)
        (self.root / "files.txt").write_bytes(listing)
        group = dict(group="table", version=version, plistName="files.txt", dataUrlList=["./"],
                     enableClientVersions=["1.*.*"], manifestSha256=hashlib.sha256(listing).hexdigest())
        grant = sign_set(dict(version=version, groups=[group], **contract), key=key, key_id=key_id,
                         channel="qa", platform="test", sequence=sequence,
                         expires=int(time.time()) + ttl, revoked=revoked or ["old"], rollout=100, openssl=shutil.which("openssl"))
        (self.root / "signed.json").write_bytes(grant)

    def queue(self, host="matrix"):
        _, key = self.create_policy()
        self.publish(key, "v1", 1, runtime="None", host="matrix", activation="NextLaunch")
        self.manager("next-install")
        self.publish(key, "v2", 2, runtime="None", host=host, activation="NextLaunch")
        self.manager("next-queue" if host == "matrix" else "next-mismatch")

    def test_delayed_upgrade_and_rollback_across_processes(self):
        self.queue()
        self.manager("next-back")
        self.manager("next-original")
        self.manager("next-original")

    def test_delayed_bad_factory_preserves_previous(self):
        self.queue()
        self.manager("next-reject")
        self.manager("next-original")

    def test_delayed_corrupt_bytes_preserve_previous(self):
        self.queue()
        entry = json.loads((self.root / "release-selection.json").read_text())["queued"]
        (self.root / entry["id"] / "table/x").write_bytes(b"xx")
        self.manager("next-original")

    def test_mismatched_host_never_queued(self):
        self.queue("other")
        self.manager("next-original")

    def manager(self, stage, expected=0):
        result = subprocess.run(["dotnet", self.exe, self.root, "manager-" + stage, "unused"], timeout=30)
        self.assertEqual(result.returncode, expected)

    def test_misrouted_grant_cannot_mutate_or_activate(self):
        self.queue()
        state = [self.root / name for name in ("release-selection.json", "release-safety.json")]
        before = [p.read_bytes() for p in state]
        self.manager("next-wrong-root")
        self.assertEqual([p.read_bytes() for p in state], before)
        for runtime, host, mode in [("None", "other", "NextLaunch"), ("ToLua", "matrix", "NextLaunch"),
                                    ("None", "matrix", "Immediate")]:
            self.publish(self.root / "demo.pem", "v2", 90, runtime=runtime, host=host, activation=mode,
                         revoked=["v1"])
            self.manager("next-mismatch")
            self.manager("next-bootstrap-mismatch")
            self.assertEqual([p.read_bytes() for p in state], before)
        self.publish(self.root / "demo.pem", "v2", 3, runtime="None", host="matrix", activation="NextLaunch")
        self.manager("next-renew")

    def test_delayed_entry_exception_recovers_and_counts(self):
        self.queue()
        self.manager("next-fault")
        journal = json.loads((self.root / "release-safety.json").read_bytes())
        self.assertIn({"version": "v2", "count": 1}, journal["failures"])
        self.manager("next-original")

    def test_delayed_storage_failure_keeps_candidate_and_baseline(self):
        self.queue()
        pending = json.loads((self.root / "release-selection.json").read_bytes())["queued"]
        path = self.root / pending["id"] / ".grant"
        path.mkdir()
        self.manager("next-locked")
        path.rmdir()
        self.manager("next-back")

    def test_online_rollback_override_reports_decision(self):
        self.queue()
        keys = self.root / "keys.json"
        keys.write_text(json.dumps(dict(json.loads(keys.read_bytes()), requireOnline=True)))
        self.manager("next-online-back")
        self.manager("next-held-back")

    def test_irreversible_file_load_rejects_then_quarantines(self):
        self.queue()
        for attempt in range(2):
            self.manager("next-load")
            self.manager("next-original")
            journal = json.loads((self.root / "release-safety.json").read_bytes())
            if attempt == 0:
                self.assertIn({"version": "v2", "count": 1}, journal["failures"])
                self.manager("next-queue")
            else:
                self.assertIn("v2", journal["denied"])

    def test_missing_candidate_does_not_block_new_target(self):
        for whole in (False, True):
            self.setUp()
            self.queue()
            candidate = self.root / json.loads((self.root / "release-selection.json").read_bytes())["queued"]["id"]
            if whole:
                candidate.rename(candidate.with_suffix(".lost"))
            else:
                (candidate / ".catalog").unlink()
            self.publish(self.root / "demo.pem", "v3", 3, runtime="None", host="matrix", activation="NextLaunch")
            self.manager("next-queue")
            new = json.loads((self.root / "release-selection.json").read_bytes())["queued"]
            self.assertEqual(json.loads((self.root / new["id"] / ".catalog").read_bytes())["release"]["version"], "v3")

    def blocked_baseline(self, path):
        self.queue()
        selector = self.root / "release-selection.json"
        before = selector.read_bytes()
        base = self.root / json.loads(before)["active"]["id"]
        baseline = json.loads((base / ".catalog").read_bytes())["release"]
        current = self.payload()["release"]
        with patch("time.time", return_value=time.time() - 7200):
            (base / ".grant").write_bytes(self.issue(baseline, 1))
        fresh = self.issue(current, 4, baseline)
        self.manager("next-blocked-" + path)
        self.assertEqual(before, selector.read_bytes())
        self.manager("next-stable-back")
        self.assertEqual((base / ".grant").read_bytes(), fresh)
        self.manager("next-original")

    def test_busy_rollback_catalog_blocks_promotion(self):
        self.blocked_baseline(".catalog")

    def test_busy_rollback_proof_blocks_promotion(self):
        self.blocked_baseline(".grant")

    def test_busy_rollback_payload_blocks_promotion(self):
        self.blocked_baseline("table/x")

    def test_active_identity_conflict_keeps_unrelated_queue(self):
        self.queue()
        selector = self.root / "release-selection.json"
        before = selector.read_bytes()
        saved = json.loads(before)
        self.publish(self.root / "demo.pem", "v3", 3, runtime="None", host="matrix", activation="NextLaunch")
        self.issue(dict(self.payload()["release"], version="v1"), 4)
        self.manager("next-conflict")
        self.assertEqual(before, selector.read_bytes())
        self.assertTrue((self.root / saved["queued"]["id"] / "table/x").exists())

    def test_unselected_offer_still_checks_queue_identity(self):
        self.queue()
        selector = self.root / "release-selection.json"
        before = selector.read_bytes()
        base = self.root / json.loads(before)["active"]["id"]
        baseline = json.loads((base / ".catalog").read_bytes())["release"]
        self.publish(self.root / "demo.pem", "v3", 3, runtime="None", host="matrix", activation="NextLaunch")
        self.issue(dict(self.payload()["release"], version="v2"), 4, baseline, rollout=0)
        self.manager("next-conflict")
        self.assertEqual(before, selector.read_bytes())
        self.assertFalse((base / ".grant").exists())

    def test_strict_immediate_upgrade_checks_baseline_even_without_stable_lane(self):
        _, key = self.create_policy()
        config = self.root / "keys.json"
        config.write_text(json.dumps(dict(json.loads(config.read_text()), requireRollback=True)))
        self.publish(key, "v1", 1)
        self.manager("initial")
        selector = self.root / "release-selection.json"
        before = selector.read_bytes()
        self.publish(key, "v2", 2)
        self.manager("strict")
        self.assertEqual(before, selector.read_bytes())
        self.manager("offline")

    def poll_payload(self, action):
        _, key = self.create_policy()
        fields = dict(runtime="None", host="matrix", activation="NextLaunch")
        self.publish(key, "v1", 1, **fields)
        self.manager("next-install")
        self.publish(key, "v2", 2, **fields)
        grant = self.root / "signed.json"
        old = grant.read_bytes()
        (self.root / "new.json").write_bytes(self.issue(self.payload()["release"], 3))
        grant.write_bytes(old)
        self.manager("next-poll-" + action)
        self.manager("next-back")

    def test_expired_baseline_cannot_promote_offline_before_renewal(self):
        self.queue()
        selector = self.root / "release-selection.json"
        before = selector.read_bytes()
        base = self.root / json.loads(before)["active"]["id"]
        baseline = json.loads((base / ".catalog").read_bytes())["release"]
        current = self.payload()["release"]
        with patch("time.time", return_value=time.time() - 7200):
            (base / ".grant").write_bytes(self.issue(baseline, 1))
        self.manager("next-offline-expired")
        self.assertEqual(before, selector.read_bytes())
        self.issue(current, 4, baseline)
        self.manager("next-stable-back")
        self.manager("next-original")

    def test_queue_poll_cached_corrupt(self):
        self.poll_payload("cached-corrupt")

    def test_queue_poll_cached_missing(self):
        self.poll_payload("cached-missing")

    def test_queue_poll_missing(self):
        self.poll_payload("missing")

    def test_queue_poll_corrupt(self):
        self.poll_payload("corrupt")

    def test_queue_poll_missing_renew(self):
        self.poll_payload("missing-renew")

    def test_queue_poll_corrupt_renew(self):
        self.poll_payload("corrupt-renew")

    def test_queue_poll_locked(self):
        self.poll_payload("locked")

    def test_queue_poll_valid_renew(self):
        self.poll_payload("valid-renew")

    def test_queue_poll_valid(self):
        self.poll_payload("valid")

    def stalled_modal(self, action):
        _, key = self.create_policy()
        self.publish(key, "v1", 1, runtime="None", host="matrix", activation="NextLaunch")
        self.manager("next-dialog-" + action)

    def test_dialog_confirm_timeout(self):
        self.stalled_modal("confirm-timeout")

    def test_dialog_review_timeout(self):
        self.stalled_modal("review-timeout")

    def test_dialog_confirm_cancel(self):
        self.stalled_modal("confirm-cancel")

    def test_dialog_review_cancel(self):
        self.stalled_modal("review-cancel")

    def test_missing_queue_during_poll(self):
        _, key = self.create_policy()
        fields = dict(runtime="None", host="matrix", activation="NextLaunch")
        self.publish(key, "v1", 1, **fields)
        self.manager("next-install")
        self.publish(key, "v2", 2, **fields)
        self.manager("next-same-process-missing")
        self.manager("next-back")

    def test_legacy_bound_root_refuses_unbound_before_charging_start(self):
        self.queue()
        marker = self.root / "release-binding.json"
        marker.unlink()  # preview.11
        state = [self.root / file for file in ("release-selection.json", "release-safety.json")]
        before = [p.read_bytes() for p in state]
        self.manager("next-legacy")
        self.assertEqual(before, [p.read_bytes() for p in state])
        self.assertFalse(marker.exists())
        self.manager("next-back")
        self.assertTrue(marker.exists())

    def test_cold_same_id_different_manifest_keeps_queue(self):
        self.queue()
        selector = self.root / "release-selection.json"
        before = selector.read_bytes()
        key = self.root / "demo.pem"
        self.publish(key, "v3", 3, runtime="None", host="matrix", activation="NextLaunch")
        grant = self.payload()
        grant["release"]["version"] = "v2"
        self.issue(grant["release"], 4)
        self.manager("next-conflict")
        self.assertEqual(before, selector.read_bytes())
        # A durable newer fingerprint must prevent promotion even for a reused ID.
        self.manager("next-original")
        self.assertEqual(json.loads(before)["queued"], json.loads(selector.read_bytes())["queued"])

    def decision_fixture(self, mode="NextLaunch", queue=True):
        _, key = self.create_policy()
        config = self.root / "keys.json"
        config.write_text(json.dumps(dict(json.loads(config.read_bytes()), requireRollback=True)))
        (self.root / "mode").write_text(mode)
        fields = {} if mode == "Immediate" else dict(runtime="None", host="matrix", activation=mode)

        def send(n):
            self.publish(key, "v" + str(n), n, **fields)
            return self.payload()["release"]

        first = send(1)
        self.manager("readiness-install")
        second = send(2)
        if mode == "Immediate" or not queue:
            return first, second
        self.manager("readiness-stage")
        self.manager("readiness-promote")
        third = send(3)
        self.manager("readiness-stage")
        return first, second, third

    def test_pause_and_replacement_survive_busy_prior_and_process_exit(self):
        for mode in ("NextLaunch", "RestartRequired"):
            for replace in (False, True):
                for action in ("held-busy", "held-exit"):
                    with self.subTest(mode=mode, replace=replace, action=action):
                        self.setUp()
                        _, active, queued = self.decision_fixture(mode)
                        target = dict(queued, version="v4") if replace else queued
                        self.issue(target, 4, active, rollout=100 if replace else 0)
                        self.manager("readiness-" + action, 77 if action == "held-exit" else 0)
                        journal = json.loads((self.root / "release-safety.json").read_bytes())
                        self.assertEqual(journal["sequence"], 4)
                        self.manager("readiness-held-offline")
                        self.issue(queued, 5, active)
                        self.manager("readiness-resume")

    def test_pause_without_withdrawal_recovers_durable_intent_and_obeys_online_policy(self):
        _, active, queued = self.decision_fixture()
        self.issue(queued, 4, active, rollout=0)
        self.manager("readiness-held-intent")
        config = self.root / "keys.json"
        policy = json.loads(config.read_bytes())
        config.write_text(json.dumps(dict(policy, requireOnline=True)))
        self.manager("readiness-require-online")
        self.assertFalse((self.root / "release-safety.json.withdrawal").exists())
        config.write_text(json.dumps(policy))
        self.manager("readiness-held-offline")

    def test_current_renewal_survives_busy_previous_grant_or_catalog(self):
        for item in (".catalog", ".grant"):
            self.setUp()
            first, second = self.decision_fixture(queue=False)
            self.manager("readiness-stage")
            self.manager("readiness-promote")
            state = json.loads((self.root / "release-selection.json").read_bytes())
            (self.root / state["previous"]["id"] / ".grant").write_bytes(self.issue(first, 1))
            active = self.root / state["active"]["id"] / ".grant"
            with patch("time.time", return_value=time.time() - 7200):
                active.write_bytes(self.issue(second, 2))
            fresh = self.issue(second, 4, first)
            self.manager("readiness-renew-" + item)
            self.assertEqual(active.read_bytes(), fresh)
            self.manager("readiness-offline-current")

    def test_policy_changes_during_baseline_validation(self):
        for mode in ("Immediate", "NextLaunch", "RestartRequired"):
            self.setUp()
            self.decision_fixture(mode, queue=False)
            self.manager("readiness-policy")
            if mode != "Immediate":
                self.manager("readiness-stage")
                self.manager("readiness-policy")
                self.manager("readiness-promote")

    def test_selector_mirror_and_host_handoff_accounting(self):
        self.decision_fixture("Immediate")
        for stage in ("selection-applied", "mirror-checked", "activated"):
            for _ in range(2):
                self.manager("readiness-kill-" + stage, 77)
                state = json.loads((self.root / "release-safety.json").read_bytes())
                self.assertFalse(state["pending"] or state["failures"] or "v1" in state["denied"])
        self.manager("readiness-inspect")
        self.manager("readiness-abandon")
        for _ in range(2):
            self.manager("readiness-maintenance-exit", 77)
            state = json.loads((self.root / "release-safety.json").read_bytes())
            self.assertFalse(state["pending"] or state["failures"])
        for _ in range(2):
            self.manager("readiness-handoff", 77)
        self.manager("readiness-trace")

    def test_v7_upgrade_preserves_health_and_floor(self):
        self.decision_fixture("Immediate")
        journal = self.root / "release-safety.json"
        before = json.loads(journal.read_bytes())
        record = {k: v for k, v in before.items() if k not in ("attemptId", "rejectedAttempt", "rejectedVersion")}
        record.update(schema=7, checksum="")
        record["checksum"] = hashlib.sha256(json.dumps(record, separators=(",", ":")).encode()).hexdigest()
        journal.write_text(json.dumps(record))
        self.manager("readiness-inspect")
        after = json.loads(journal.read_bytes())
        self.assertEqual(after["schema"], 8)
        for k in ("healthy", "sequence", "fingerprint", "denied"):
            self.assertEqual(after[k], before[k])

    def test_final_rollback_policy_loss(self):
        for mode in ("Immediate", "NextLaunch", "RestartRequired"):
            for scope in ("old", "both"):
                self.setUp()
                self.decision_fixture(mode, queue=False)
                self.manager("readiness-loss-stage-" + scope)
                if mode != "Immediate":
                    self.manager("readiness-loss-poll-old")
                    self.manager("readiness-loss-cold-" + scope)

    def test_business_failure_before_health_and_offline_recovery(self):
        for mode in ("NextLaunch", "RestartRequired"):
            for action in ("bad", "bad-interrupted", "bad-missing", "bad-first"):
                self.setUp()
                self.decision_fixture(mode, queue=False)
                if action != "bad-first":
                    self.manager("readiness-stage")
                self.manager("readiness-" + action, 77 if action == "bad-interrupted" else 0)
                state = json.loads((self.root / "release-safety.json").read_bytes())
                self.assertEqual(state["healthy"], "v1")
                self.assertFalse(state["pending"])
                self.assertIn("v1" if action == "bad-first" else "v2", state["denied"])
                self.manager("readiness-rescue-required" if action in ("bad-missing", "bad-first") else "readiness-inspect")

    def test_business_failure_replays_intent_after_primary_write_failure(self):
        self.decision_fixture("NextLaunch", queue=False)
        self.manager("readiness-stage")
        self.manager("readiness-bad-unwritable")
        journal = self.root / "release-safety.json"
        intent = self.root / "release-safety.json.withdrawal"
        self.assertNotIn("v2", json.loads(journal.read_bytes())["denied"])
        self.assertIn("v2", json.loads(intent.read_bytes())["denied"])
        self.manager("readiness-inspect")
        self.assertFalse(intent.exists())
        self.assertIn("v2", json.loads(journal.read_bytes())["denied"])

    def test_targeted_rollback_retries_in_all_modes(self):
        for mode in ("Immediate", "NextLaunch", "RestartRequired"):
            self.setUp()
            self.decision_fixture(mode, queue=False)
            if mode != "Immediate":
                self.manager("readiness-stage")
            self.manager("readiness-target")
            self.manager("readiness-again")

    def test_kills_during_commit_verification_do_not_charge_candidate(self):
        self.decision_fixture("Immediate")
        for _ in range(3):
            self.manager("readiness-stop", 77)
            journal = json.loads((self.root / "release-safety.json").read_bytes())
            self.assertFalse(journal["pending"])
            self.assertFalse(journal["failures"])
            self.assertNotIn("v2", journal["denied"])
        self.manager("readiness-retry")

    def test_signed_manager_benchmark_covers_both_pointers_and_restart(self):
        from measure_manager import measure
        result = measure(self, 16, 2)
        self.assertEqual(result["promote"]["expected"], "v3")
        self.assertEqual(result["rollback"]["expected"], "v2")
        self.assertGreaterEqual(result["rollback"]["maintenanceMs"], 0)
        self.assertEqual(result["poll"]["hashed"], 32)
        self.assertEqual(result["poll"]["reused"], 64)
        state = json.loads((self.root / "release-selection.json").read_bytes())
        self.assertEqual({p.parent.name for p in self.root.glob("*/.gg-owned")},
                         {state["active"]["id"], state["previous"]["id"]})

    def test_poll_budget(self):
        result = subprocess.check_output(["dotnet", self.exe, self.root, "measure", "1000", "128", "3"],
                                         timeout=120, text=True)
        record = json.loads(result)
        self.assertEqual(record["count"], 1000)
        self.assertGreater(record["allocated"], 0)
        print("POLL", result.strip())

    def readiness(self, action, mode="NextLaunch", strict=True, queue=True):
        _, key = self.create_policy()
        policy = self.root / "keys.json"
        options = dict(json.loads(policy.read_bytes()), requireRollback=strict)
        if action == "window":
            options["minimumRollbackSeconds"] = 600
        policy.write_text(json.dumps(options))
        (self.root / "mode").write_text(mode)
        contract = {} if mode == "Immediate" else dict(runtime="None", host="matrix", activation=mode)

        def push(n, ttl=3600):
            self.publish(key, "v" + str(n), n, ttl=ttl, **contract)
            return self.payload()["release"]

        def run(name):
            self.manager("readiness-" + name)

        first = push(1, 120 if action == "window" else 3600)
        run("install")
        with patch("time.time", return_value=time.time() - 7200):
            (self.root / "expired").write_bytes(self.issue(first, 1))
        second = push(2)
        if action.startswith(("fallback-", "previous-")):
            run("stage")
            run("promote")
            third = push(3)
            if queue:
                run("stage")
            if action.startswith("fallback-"):
                state = json.loads((self.root / "release-selection.json").read_bytes())
                path = self.root / state["active"]["id"] / "table/x"
                if "missing" in action:
                    path.unlink()
                else:
                    path.write_bytes(b"xx")
            else:
                self.issue(third, 4, first if action.endswith(".grant") else second)
                if action.endswith(".grant"):
                    state = json.loads((self.root / "release-selection.json").read_bytes())
                    (self.root / state["previous"]["id"] / ".grant").write_bytes(self.issue(first, 1))
                    self.issue(third, 4, first)
        elif action.startswith("commit-") and mode != "Immediate":
            run("stage")
        run(action)

    def test_ready_fallback_online_missing_nextlaunch(self):
        self.readiness("fallback-online-missing", "NextLaunch", strict=False)

    def test_ready_fallback_online_missing_restartrequired(self):
        self.readiness("fallback-online-missing", "RestartRequired", strict=True)

    def test_ready_fallback_online_corrupt_nextlaunch(self):
        self.readiness("fallback-online-corrupt", "NextLaunch", strict=False)

    def test_ready_fallback_online_corrupt_restartrequired(self):
        self.readiness("fallback-online-corrupt", "RestartRequired", strict=True)

    def test_ready_fallback_offline_missing_nextlaunch(self):
        self.readiness("fallback-offline-missing", "NextLaunch", strict=False)

    def test_ready_fallback_offline_missing_restartrequired(self):
        self.readiness("fallback-offline-missing", "RestartRequired", strict=True)

    def test_ready_fallback_offline_corrupt_nextlaunch(self):
        self.readiness("fallback-offline-corrupt", "NextLaunch", strict=False)

    def test_ready_fallback_offline_corrupt_restartrequired(self):
        self.readiness("fallback-offline-corrupt", "RestartRequired", strict=True)

    def test_ready_poll_baseline_busy_nextlaunch(self):
        self.readiness("poll-busy", "NextLaunch")

    def test_ready_poll_baseline_busy_restartrequired(self):
        self.readiness("poll-busy", "RestartRequired")

    def test_ready_poll_baseline_missing_nextlaunch(self):
        self.readiness("poll-missing", "NextLaunch")

    def test_ready_poll_baseline_missing_restartrequired(self):
        self.readiness("poll-missing", "RestartRequired")

    def test_ready_poll_baseline_corrupt_nextlaunch(self):
        self.readiness("poll-corrupt", "NextLaunch")

    def test_ready_poll_baseline_corrupt_restartrequired(self):
        self.readiness("poll-corrupt", "RestartRequired")

    def test_ready_poll_baseline_proof_nextlaunch(self):
        self.readiness("poll-proof", "NextLaunch")

    def test_ready_poll_baseline_proof_restartrequired(self):
        self.readiness("poll-proof", "RestartRequired")

    def test_ready_late_missing_immediate(self):
        self.readiness("commit-missing", "Immediate")

    def test_ready_late_missing_nextlaunch(self):
        self.readiness("commit-missing", "NextLaunch")

    def test_ready_late_corrupt_immediate(self):
        self.readiness("commit-corrupt", "Immediate")

    def test_ready_late_corrupt_nextlaunch(self):
        self.readiness("commit-corrupt", "NextLaunch")

    def test_ready_late_proof_immediate(self):
        self.readiness("commit-proof", "Immediate")

    def test_ready_late_proof_nextlaunch(self):
        self.readiness("commit-proof", "NextLaunch")

    def test_ready_history_busy_catalog_queue_true_strict_true(self):
        self.readiness("previous-.catalog", queue=True, strict=True)

    def test_ready_history_busy_catalog_queue_true_strict_false(self):
        self.readiness("previous-.catalog", queue=True, strict=False)

    def test_ready_history_busy_grant_queue_true_strict_true(self):
        self.readiness("previous-.grant", queue=True, strict=True)

    def test_ready_history_busy_grant_queue_true_strict_false(self):
        self.readiness("previous-.grant", queue=True, strict=False)

    def test_ready_history_busy_catalog_queue_false_strict_true(self):
        self.readiness("previous-.catalog", queue=False, strict=True)

    def test_ready_history_busy_catalog_queue_false_strict_false(self):
        self.readiness("previous-.catalog", queue=False, strict=False)

    def test_ready_history_busy_grant_queue_false_strict_true(self):
        self.readiness("previous-.grant", queue=False, strict=True)

    def test_ready_history_busy_grant_queue_false_strict_false(self):
        self.readiness("previous-.grant", queue=False, strict=False)

    def test_ready_minimum_window(self):
        self.readiness("window", "Immediate")

    def payload(self):
        return json.loads(base64.b64decode(json.loads((self.root / "signed.json").read_bytes())["payload"]))

    def issue(self, release, sequence, stable=None, key_id="demo", revoked=None, rollout=100):
        raw = sign_set(release, key=self.root / (key_id + ".pem"), key_id=key_id, channel="qa",
                       platform="test", sequence=sequence, expires=int(time.time()) + 3600,
                       revoked=revoked or ["old"], rollout=rollout, openssl=shutil.which("openssl"), stable=stable)
        (self.root / "signed.json").write_bytes(raw)
        return raw

    def test_stable_renewal_before_promotion_and_after_rotation(self):
        for rotated in (False, True):
            self.setUp()
            self.queue()
            release = self.payload()["release"]
            selector = self.root / "release-selection.json"
            saved = json.loads(selector.read_bytes())
            side = self.root / saved["active"]["id"] / ".grant"
            baseline = json.loads((side.parent / ".catalog").read_bytes())["release"]
            with patch("time.time", return_value=time.time() - 7200):
                self.issue(baseline, 1)
            side.write_bytes((self.root / "signed.json").read_bytes())
            if rotated:
                self.create_policy("new")
            raw = self.issue(release, 4, baseline, "new" if rotated else "demo")
            self.manager("next-stable-back")
            self.assertEqual(raw, side.read_bytes())
            self.manager("next-original")

    def test_new_grant_cannot_renew_a_previously_withdrawn_baseline(self):
        self.queue()
        current = self.payload()["release"]
        saved = json.loads((self.root / "release-selection.json").read_bytes())
        base = self.root / saved["active"]["id"]
        stable = json.loads((base / ".catalog").read_bytes())["release"]
        self.issue(current, 3, revoked=["old", "v1"])
        self.manager("next-withdrawn-back")
        # Even an incorrectly issued subsequent grant cannot erase a learned withdrawal.
        self.issue(current, 4, stable)
        self.manager("next-withdrawn-back")
        self.assertFalse((base / ".grant").exists())

    def test_rollback_grant_write_failure_and_restart_after_renewal(self):
        self.queue()
        selection = self.root / "release-selection.json"
        before = selection.read_bytes()
        queue = json.loads(before)
        base = self.root / queue["active"]["id"]
        side = base / ".grant"
        stable = json.loads((base / ".catalog").read_bytes())["release"]
        new = self.issue(self.payload()["release"], 3, stable)
        side.mkdir()
        self.manager("next-renew-locked")
        self.assertEqual(before, selection.read_bytes())
        side.rmdir()
        self.manager("next-renew-kill", 77)
        self.assertEqual(new, side.read_bytes())
        self.assertEqual(before, selection.read_bytes())
        self.manager("next-stable-back")
        self.manager("next-original")

    def test_delayed_poll_and_cancel(self):
        for mode, prefix in [("NextLaunch", ""), ("RestartRequired", "restart-")]:
            self.root = self.build / uuid.uuid4().hex
            self.root.mkdir()
            _, key = self.create_policy()
            for n in (1, 2):
                self.publish(key, f"v{n}", n, runtime="None", host="matrix", activation=mode)
                action = prefix + "install" if n == 1 else ("poll" if not prefix else "restart-queue")
                self.manager("next-" + action)

    def test_renew_expired_queue_without_another_restart(self):
        _, key = self.create_policy()
        fields = dict(runtime="None", host="matrix", activation="NextLaunch")
        self.publish(key, "v1", 1, **fields)
        self.manager("next-install")
        self.publish(key, "v2", 2, **fields)
        self.manager("next-queue")
        path = self.root / "release-selection.json"
        queued = json.loads(path.read_bytes())["queued"]
        # Simulate an expired, previously renewed proof with a real signature. No race with wall time.
        with patch("time.time", return_value=time.time() - 3600):
            self.publish(key, "v2", 3, ttl=60, **fields)
        sidecar = self.root / queued["id"] / ".grant"
        sidecar.write_bytes((self.root / "signed.json").read_bytes())
        self.publish(key, "v2", 4, **fields)
        self.manager("next-renew")
        self.assertEqual(queued, json.loads(path.read_bytes())["active"])
        self.assertEqual(sidecar.read_bytes(), (self.root / "signed.json").read_bytes())

    def test_renewal_survives_rotation_and_refuses_damaged_sidecar(self):
        _, key = self.create_policy()
        keys = self.root / "keys.json"
        initial = json.loads(keys.read_bytes())
        self.publish(key, "v1", 1)
        self.manager("initial")
        old_selection = (self.root / "release-selection.json").read_bytes()
        _, rotated = self.create_policy("next")
        new = json.loads(keys.read_bytes())
        keys.write_text(json.dumps(dict(new, keys=initial["keys"] + new["keys"])))
        self.publish(rotated, "v1", 2, "next")
        self.manager("renew")
        self.assertEqual(old_selection, (self.root / "release-selection.json").read_bytes())
        keys.write_text(json.dumps(dict(new, minimumSequence=2)))
        self.manager("offline")
        # With both keys enabled, a broken renewal must still not revive the original grant.
        keys.write_text(json.dumps(dict(new, keys=initial["keys"] + new["keys"])))
        (self.root / json.loads(old_selection)["active"]["id"] / ".grant").write_text("{}")
        self.manager("blocked")

    def candidate_failure(self, phase, legacy=False):
        _, key = self.create_policy()
        journal = self.root / "release-safety.json"
        self.publish(key, "v1", 1)
        self.manager("initial")
        self.publish(key, "v2", 2)
        self.manager(phase, 77 if phase == "crash" else 0)
        if legacy:
            data = json.loads(journal.read_bytes())
            original = {k: data[k] for k in ("channel", "platform", "fingerprint", "pending", "healthy",
                                             "checksum", "sequence", "attempts", "denied")}
            original["checksum"] = ""
            raw = json.dumps(original, separators=(",", ":")).encode()
            original["checksum"] = hashlib.sha256(raw).hexdigest()
            journal.write_text(json.dumps(original))
        self.manager(phase, 77 if phase == "crash" else 0)
        self.manager("rescue")
        result = json.loads(journal.read_bytes())
        self.assertEqual(result["healthy"], "v1")
        self.assertEqual(set(result["denied"]), {"old", "v2"})
        self.assertEqual(result["schema"], 8)

    def interrupted(self, stage):
        _, key = self.create_policy()
        self.publish(key, "v1", 1)
        self.manager("initial")
        self.publish(key, "v2", 2)
        for _ in range(2):
            self.manager(stage, 77)
        self.manager("offline")
        self.assertNotIn("v1", json.loads((self.root / "release-safety.json").read_bytes())["denied"])

    def test_restore_then_transfer_death_preserves_rescue(self):
        self.interrupted("restore-kill")

    def test_restore_then_prompt_death_preserves_rescue(self):
        self.interrupted("restore-prompt")

    def test_temporary_io_then_two_candidate_deaths(self):
        self.temporary_read_error("temporary")

    def test_busy_catalog_after_restore_then_two_candidate_deaths(self):
        self.temporary_read_error("late-io")

    def temporary_read_error(self, phase):
        _, key = self.create_policy()
        self.publish(key, "v1", 1)
        self.manager("initial")
        selection = self.root / "release-selection.json"
        healthy = json.loads(selection.read_bytes())["active"]
        self.publish(key, "v2", 2)
        self.manager(phase, 77)
        self.assertEqual(json.loads(selection.read_bytes())["previous"], healthy)
        self.assertTrue((self.root / healthy["id"]).is_dir())
        self.manager("reopen", 77)
        self.manager("offline")
        self.assertEqual(json.loads(selection.read_bytes())["active"], healthy)
        self.assertIn("v2", json.loads((self.root / "release-safety.json").read_bytes())["denied"])

    def test_transfer_death_preserves_rescue(self):
        self.interrupted("kill")

    def test_confirmation_death_preserves_rescue(self):
        self.interrupted("prompt")

    def test_classified_bundle_failure_counts(self):
        self.candidate_failure("classify")

    def test_preview6_schema_value_is_not_a_schema_field(self):
        _, key = self.create_policy()
        self.publish(key, "schema", 1)
        self.manager("normal")
        journal = self.root / "release-safety.json"
        data = json.loads(journal.read_bytes())
        legacy = {k: data[k] for k in ("channel", "platform", "fingerprint", "pending",
                                       "healthy", "checksum", "sequence", "attempts", "denied")}
        legacy["checksum"] = ""
        legacy["checksum"] = hashlib.sha256(json.dumps(legacy, separators=(",", ":")).encode()).hexdigest()
        journal.write_text(json.dumps(legacy))
        self.manager("offline")
        self.assertEqual(json.loads(journal.read_bytes())["healthy"], "schema")

    def test_factory_process_death_before_commit(self):
        self.candidate_failure("crash")

    def test_factory_process_death_across_preview6_upgrade(self):
        self.candidate_failure("crash", legacy=True)

    def test_factory_rejection_counts_even_after_confirming_fallback(self):
        self.candidate_failure("reject")

    def test_stable_grant_python_to_csharp_and_offline_restart(self):
        openssl, key = self.create_policy()
        self.publish(key, "v1", 1)
        signed = self.root / "signed.json"
        old = json.loads(base64.b64decode(json.loads(signed.read_bytes())["payload"]))
        candidate = dict(old["release"], version="v2")
        signed.write_bytes(sign_set(candidate, stable=old["release"], key=key, key_id="demo", channel="qa",
                                    platform="test", sequence=2, expires=int(time.time())+3600, revoked=["old"],
                                    rollout=5, openssl=openssl))
        self.manager("stable")
        self.manager("offline")
        self.assertEqual(json.loads((self.root / "release-safety.json").read_bytes())["healthy"], "v1")

    def package(self, key):
        self.publish(key, "v1", 1)
        folder = self.root / "table/v1"
        folder.mkdir(parents=True)
        for name in ["files.txt", "x"]:
            shutil.copyfile(self.root / name, folder / name)
        return (self.root / "signed.json").read_bytes()

    def test_quarantine_without_active_can_use_trusted_package(self):
        _, key = self.create_policy()
        grant = self.package(key)
        self.publish(key, "v2", 2)
        for _ in range(2):
            self.manager("crash", 77)
        self.manager("unavailable")
        (self.root / "signed.json").write_bytes(grant)
        self.manager("package-valid")
        self.manager("offline")
        state = json.loads((self.root / "release-safety.json").read_bytes())
        self.assertEqual(state["sequence"], 2)
        self.assertIn("v2", state["denied"])

    def test_paused_stable_renewal_preserves_selection_and_survives_new_floor(self):
        openssl, key = self.create_policy()
        grant = self.package(key)
        self.manager("initial")
        selector = self.root / "release-selection.json"
        before = selector.read_bytes()
        stable = json.loads(base64.b64decode(json.loads(grant)["payload"]))["release"]
        renewed = sign_set(dict(stable, version="v2"), stable=stable, key=key, key_id="demo", channel="qa",
                           platform="test", sequence=2, expires=int(time.time())+7200, revoked=["old"],
                           rollout=0, openssl=openssl)
        (self.root / "signed.json").write_bytes(renewed)
        self.manager("held")
        self.assertEqual(before, selector.read_bytes())
        proof = self.root / json.loads(before)["active"]["id"] / ".grant"
        self.assertEqual(json.loads(proof.read_bytes()), json.loads(renewed))
        keys = self.root / "keys.json"
        keys.write_text(json.dumps(dict(json.loads(keys.read_bytes()), minimumSequence=2)))
        self.manager("offline")

    def test_retired_installation_survives_until_explicit_maintenance(self):
        _, key = self.create_policy()
        selector = self.root / "release-selection.json"
        for n in [1, 2, 3]:
            self.publish(key, "v" + str(n), n)
            self.manager("normal")
            if n == 1:
                original = self.root / json.loads(selector.read_bytes())["active"]["id"]
        self.assertTrue(original.is_dir())
        self.manager("offline")
        self.assertTrue(original.exists())
        (self.root / "maintenance").touch()
        self.manager("offline")
        self.assertFalse(original.exists())

    def test_only_temporarily_unavailable_healthy_candidate_survives(self):
        _, key = self.create_policy()
        self.publish(key, "v1", 1)
        self.manager("initial")
        self.publish(key, "v2", 2)
        self.manager("normal")
        selector = self.root / "release-selection.json"
        pair = json.loads(selector.read_bytes())
        (self.root / pair["active"]["id"] / "table/x").write_bytes(b"zz")
        self.publish(key, "v3", 3)
        self.manager("mixed", 77)
        self.assertEqual(json.loads(selector.read_bytes())["previous"], pair["previous"])
        self.manager("v3-retry", 77)
        self.manager("offline")
        self.assertEqual(json.loads(selector.read_bytes())["active"], pair["previous"])

    def test_explicit_repair_rechecks_package_and_keeps_withdrawals(self):
        _, key = self.create_policy()
        grant = self.package(key)
        self.manager("initial")
        self.publish(key, "v2", 2)
        self.manager("normal")
        files = [self.root / n for n in ("release-selection.json", "release-selection.json.bak")]
        for f in files:
            f.write_text("{}")
        (self.root / "signed.json").write_bytes(grant)
        self.manager("locked")
        (self.root / "table/v1/x").write_bytes(b"zz")
        self.manager("repair-invalid")
        self.assertTrue(all(f.read_text() == "{}" for f in files))
        (self.root / "table/v1/x").write_bytes(b"v1")
        self.manager("repair")
        self.manager("offline")
        self.assertTrue(all(Path(str(f) + ".damaged").read_text() == "{}" for f in files))
        state = json.loads((self.root / "release-safety.json").read_bytes())
        self.assertEqual(state["sequence"], 2)
        self.assertIn("old", state["denied"])

    def test_package_integrity_online_gate_and_no_network(self):
        _, key = self.create_policy()
        self.publish(key, "v1", 1)
        tree = self.root / "table" / "v1"
        tree.mkdir(parents=True)
        shutil.copyfile(self.root / "files.txt", tree / "files.txt")
        (tree / "x").write_bytes(b"v0")
        self.manager("package-invalid")
        self.assertFalse((self.root / "release-selection.json").exists())
        shutil.copyfile(self.root / "x", tree / "x")
        keys = self.root / "keys.json"
        initial = keys.read_bytes()
        keys.write_text(json.dumps(dict(json.loads(initial), requireOnline=True)))
        self.manager("package-online")
        keys.write_bytes(initial)
        self.manager("package-valid")
        self.manager("offline")

    def test_mirror_health_and_separate_budgets(self):
        for mode in ["0", "408", "429", "500", "502", "503", "504", "digest", "404", "401", "403", "limit"]:
            with self.subTest(mode=mode):
                self.root = self.build / uuid.uuid4().hex
                self.root.mkdir()
                lines = []
                for index in range(50):
                    name = "item" + str(index)
                    body = name.encode()
                    (self.root / name).write_bytes(body)
                    lines.append(f"sub/{name}|{hashlib.sha256(body).hexdigest()}|{len(body)}")
                manifest = ("\n".join(lines) + "\n").encode()
                (self.root / "files.txt").write_bytes(manifest)
                group = dict(group="table", version="v1", plistName="files.txt",
                             dataUrlList=["/bad/", "/good/"], enableClientVersions=["1.*.*"],
                             manifestSha256=hashlib.sha256(manifest).hexdigest())
                (self.root / "current.json").write_text(json.dumps(dict(version="v1", groups=[group])))
                self.manager("route-" + mode)

    def test_uncommitted_installs_are_collected_on_reopen(self):
        unknown = self.root / uuid.uuid4().hex
        unknown.mkdir()
        (unknown / ".gg-pending").write_text(unknown.name)
        for phase in ("copy", "prepared"):
            orphan = self.invoke(phase)
            self.assertTrue((orphan / "table/data").exists())
            self.invoke("recover")
            self.assertFalse(orphan.exists())
            self.assertTrue(unknown.exists())

    def test_rename_protects_new_primary_and_stale_mirror(self):
        first = self.invoke("mirrored")
        second = self.invoke("mirrored")
        third = self.invoke("committed")
        self.invoke("recover")
        for folder in (first, second, third):
            self.assertTrue((folder / "table/data").exists())
        for suffix, expected in [("", third), (".bak", second)]:
            selection = json.loads((self.root / ("release-selection.json" + suffix)).read_bytes())
            self.assertEqual(selection["active"]["id"], expected.name)
