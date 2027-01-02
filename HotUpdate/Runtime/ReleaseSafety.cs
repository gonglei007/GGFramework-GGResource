using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace GGFramework.GGHotUpdate
{
    [Serializable]
    public sealed class ReleaseKey
    {
        public string id, modulus, exponent;
    }

    [Serializable]
    public sealed class ReleaseProtection
    {
        public string channel, platform;
        public ReleaseKey[] keys;
        public int failureLimit = 2;
        // Stable installation bucket, assigned by the host. A negative value opts out of partial rollouts.
        public int bucket = -1;
        public long minimumSequence;
        // A fresh verified response is required in each manager before local recovery.
        public bool requireOnline;
        // Require a confirmed, restorable local version before replacing an existing selection.
        public bool requireRollback;
        // Zero uses the default (60 seconds for strict mode, otherwise expiry only).
        public int minimumRollbackSeconds;
    }

    [Serializable]
    public sealed class SignedRelease
    {
        public string keyId, payload, signature;
    }

    [Serializable]
    public sealed class ReleaseGrant
    {
        public string keyId, channel, platform;
        public long sequence, expiresUtc;
        public int rollout;
        public string[] revoked;
        public ReleaseSet release;
        // Optional for pre-preview.9 grants. Both lanes share one signed sequence and revocation set.
        public ReleaseSet stable;
    }

    public sealed class ReleaseEvent
    {
        public string Stage { get; }
        public string OperationId { get; internal set; }
        public string StartupAttemptId { get; internal set; }
        public string Channel { get; internal set; }
        public string Platform { get; internal set; }
        public long Sequence { get; internal set; }
        public string Role { get; internal set; }
        public long VerificationMilliseconds { get; internal set; }
        public long CommitMilliseconds { get; internal set; }
        public int HashedFiles { get; internal set; }
        public int ReusedFiles { get; internal set; }
        public string Version { get; }
        public string Reason { get; }
        public long PayloadBytes { get; }
        public int Retries { get; }
        public int MirrorSwitches { get; }
        public long TransferMilliseconds { get; }
        internal ReleaseEvent(string stage, string version, string reason, long bytes = 0, int retries = 0, long elapsed = 0, int switches = 0)
        {
            Stage = stage;
            Version = version;
            Reason = reason;
            PayloadBytes = bytes;
            Retries = retries;
            MirrorSwitches = switches;
            TransferMilliseconds = elapsed;
        }
    }

    // Owned by one manager under the selector's writer lease. This journal is independent of
    // the rollback pointers: restoring a stale selector must never undo a learned withdrawal.
    internal sealed class ReleaseSafety
    {
        internal sealed class ScopeMismatch : Exception { }
        private readonly RuntimeBinding binding;
        private void CheckBinding(ReleaseSet set)
        {
            if (binding == null ? !string.IsNullOrEmpty(set.runtime) : !binding.Matches(set))
                throw new ScopeMismatch();
        }

        [Serializable]
        private class LegacyJournal
        {
            public string channel, platform, fingerprint, pending, healthy, checksum;
            public long sequence;
            public int attempts;
            public string[] denied = Array.Empty<string>();
        }

        [Serializable]
        private sealed class Failure
        {
            public string version;
            public int count;
        }

        [Serializable]
        private class JournalV7 : LegacyJournal
        {
            public int schema;
            public Failure[] failures;
            public string priorHealthy;
        }

        [Serializable]
        private sealed class Journal : JournalV7
        {
            public string attemptId, rejectedAttempt, rejectedVersion;
        }

        internal string Channel => policy.channel;
        internal string Platform => policy.platform;
        internal string PendingId => state.attemptId;
        internal string RejectedAttempt => state.rejectedAttempt;
        internal string RejectedVersion => state.rejectedVersion;
        private string recoveredFailure;
        internal string RecoveredAttempt { get; private set; }

        // A verified withdrawal takes effect before either write. A second copy survives
        // a locked primary journal or termination between the two atomic replacements.
        private Journal withdrawal;
        private string Intent => path + ".withdrawal";
        private bool intentWritten;
        private readonly System.Collections.Generic.HashSet<string> counted = new();

        private readonly string path;
        private readonly ReleaseProtection policy;
        private Journal state;
        private readonly Action<string, string, string> report;

        internal static string PathFor(string root) => Path.Combine(root, "release-safety.json");

        internal ReleaseSafety(string root, ReleaseProtection settings, Action<string, string, string> report,
            RuntimeBinding binding = null)
        {
            this.binding = binding;
            this.report = report;
            path = PathFor(root);
            policy = JsonUtility.FromJson<ReleaseProtection>(JsonUtility.ToJson(settings));
            ReleaseSet.Identifier(policy.channel);
            ReleaseSet.Identifier(policy.platform);
            if (policy.failureLimit < 1 || policy.bucket < -1 || policy.bucket >= 100 ||
                policy.minimumRollbackSeconds < 0 || policy.minimumSequence < 0 || policy.keys == null || policy.keys.Length == 0 ||
                policy.keys.Any(k => k == null || string.IsNullOrWhiteSpace(k.id)) ||
                policy.keys.Select(k => k.id).Distinct().Count() != policy.keys.Length)
                throw new ArgumentException("Invalid release protection settings");

            string text = ReadOptional(path);
            string intent = ReadOptional(Intent);
            if (text == null)
            {
                if (intent != null || File.Exists(Path.Combine(root, "release-selection.json")) ||
                    File.Exists(Path.Combine(root, "release-selection.json.bak")))
                    throw new InvalidDataException("Missing safety journal. Use a separate root for protected releases.");
                Save(new Journal { channel = policy.channel, platform = policy.platform,
                    schema = 8, failures = Array.Empty<Failure>() });
                return;
            }
            state = Decode(text);
            if (intent != null)
            {
                withdrawal = Decode(intent);
                if (withdrawal.sequence < state.sequence ||
                    withdrawal.sequence == state.sequence && withdrawal.fingerprint != state.fingerprint ||
                    state.denied.Except(withdrawal.denied).Any())
                    throw new InvalidDataException("Conflicting withdrawal journal");
                intentWritten = true;
                EnsureDurable();
            }
            // Only the last open startup at process exit counts. Switching from a restored
            // VM to a candidate in the same launch does not charge the restored version.
            if (!string.IsNullOrEmpty(state.pending))
            {
                var next = Copy();
                string failed = state.pending;
                string attemptId = state.attemptId;
                Record(next, failed, state.attempts);
                ClearPending(next);
                Save(next);
                if (Blocked(failed))
                {
                    recoveredFailure = failed;
                    RecoveredAttempt = string.IsNullOrEmpty(attemptId) ? null : attemptId;
                }
            }
        }

        // Called only after the owning manager has its journal and operation context.
        internal void ReportRecovery()
        {
            if (recoveredFailure != null) report("quarantined", recoveredFailure, "unconfirmed-starts");
        }

        private static string ReadOptional(string file)
        {
            try { return File.ReadAllText(file); }
            catch (FileNotFoundException) { return null; }
        }

        private static string Checksum(LegacyJournal value)
        {
            value.checksum = "";
            return Digest(Encoding.UTF8.GetBytes(JsonUtility.ToJson(value)));
        }

        private Journal Decode(string text)
        {
            var value = JsonUtility.FromJson<Journal>(text);
            if (value == null || value.channel != policy.channel || value.platform != policy.platform ||
                value.denied == null || value.attempts < 0 || value.sequence < 0 ||
                value.sequence > 0 && string.IsNullOrEmpty(value.fingerprint))
                throw new InvalidDataException("Invalid or mismatched safety journal");
            string expected = value.checksum;
            // Verify preview.6 in its original field order before adding any new fields.
            bool legacy = value.schema == 0;
            if (string.IsNullOrEmpty(expected) || expected != Checksum(legacy ?
                JsonUtility.FromJson<LegacyJournal>(text) : value.schema == 7 ? JsonUtility.FromJson<JournalV7>(text) : value))
                throw new InvalidDataException("Corrupt safety journal");
            if (legacy)
            {
                value.schema = 7;
                value.failures = Array.Empty<Failure>();
                value.priorHealthy = "";
            }
            if (value.schema == 7)
            {
                // Never import unsigned extension fields from an earlier schema.
                value.attemptId = value.rejectedAttempt = value.rejectedVersion = "";
                value.schema = 8;
            }
            if (value.schema != 8 || value.failures == null ||
                value.failures.Any(f => f == null || string.IsNullOrEmpty(f.version) || f.count <= 0))
                throw new InvalidDataException("Invalid startup history");
            value.checksum = expected;
            return value;
        }

        private Journal Copy() => JsonUtility.FromJson<Journal>(JsonUtility.ToJson(state));

        private void Save(Journal next)
        {
            next.checksum = Checksum(next);
            ReleaseSetStore.Replace(path, next, default);
            state = next;
        }

        internal void EnsureDurable()
        {
            if (withdrawal == null) return;
            if (!intentWritten)
            {
                withdrawal.checksum = Checksum(withdrawal);
                try
                {
                    ReleaseSetStore.Replace(Intent, withdrawal, default);
                    intentWritten = true;
                }
                catch (Exception intentError) when (ReleaseSetStore.IsStorageError(intentError))
                {
                    // Failure can be specific to the sidecar path. The primary journal
                    // alone is a durable fence, even if the application exits immediately.
                    try { Save(withdrawal); }
                    catch (Exception primaryError) when (ReleaseSetStore.IsStorageError(primaryError))
                    {
                        report("withdrawal-storage-failed", null, "both");
                        throw new IOException("Cannot persist withdrawal",
                            new AggregateException(intentError, primaryError));
                    }
                    withdrawal = null;
                    report("withdrawal-persisted", null, "primary-only");
                    return;
                }
            }
            Save(withdrawal);
            File.Delete(Intent);
            withdrawal = null;
            intentWritten = false;
        }

        internal bool RequireRollback => policy.requireRollback;
        internal long Sequence => state?.sequence ?? 0;
        internal int RollbackWindow => policy.minimumRollbackSeconds > 0 ? policy.minimumRollbackSeconds :
            RequireRollback ? 60 : 0;
        internal bool NeedsOnline => policy.requireOnline && !authorized;
        private bool authorized;

        // Factory startup is covered by Begin. Do not charge this VM for time spent
        // waiting for an unrelated candidate. Resume only if handed back to the caller.
        internal bool Suspend(string version)
        {
            if (state.pending != version) return false;
            var next = Copy();
            ClearPending(next);
            Save(next);
            report("standby", version, null);
            return true;
        }

        internal bool Blocked(string version) => (withdrawal ?? state).denied.Contains(version);
        internal bool Healthy(string version) =>
            (version == state.healthy || version == state.priorHealthy) && !Blocked(version);

        private void Record(Journal next, string version, int count)
        {
            next.failures = next.failures.Where(f => f.version != version).ToArray();
            if (count >= policy.failureLimit)
                next.denied = next.denied.Append(version).Distinct().ToArray();
            else if (count > 0 && !next.denied.Contains(version))
                next.failures = next.failures.Append(new Failure { version = version, count = count }).ToArray();
        }

        internal Action<bool> Begin(string version, string attemptId = null)
        {
            EnsureDurable();
            Check(version);
            var prior = state;
            var next = Copy();
            next.attempts = checked(1 + (next.failures.FirstOrDefault(f => f.version == version)?.count ?? 0));
            next.pending = version;
            next.attemptId = attemptId ?? Guid.NewGuid().ToString("N");
            Save(next);
            if (attemptId == null) report("startup", version, null);
            return contentFailure =>
            {
                if (!contentFailure || counted.Contains(version))
                {
                    Save(prior);
                    return;
                }
                // Preserve the other, still live VM's confirmation while remembering a
                // deterministic factory rejection. IO and cancellation never charge it.
                var failed = JsonUtility.FromJson<Journal>(JsonUtility.ToJson(prior));
                Record(failed, version, next.attempts);
                Save(failed);
                counted.Add(version);
                if (Blocked(version)) report("quarantined", version, "invalid-content");
            };
        }

        // Begin covers the factory (including irreversible loads). Once it returns,
        // a kill during file IO is not evidence of a bad runtime. Re-arm the exact attempt
        // at the public API boundary, after selector, mirror and transfer maintenance.
        internal void PauseForVerification(string version)
        {
            if (state.pending != version) throw new InvalidOperationException("Missing startup attempt");
            var idle = Copy();
            ClearPending(idle);
            Save(idle);
            report("commit-verifying", version, null);
        }

        internal void RejectStartup(string version, string attemptId)
        {
            if (state.pending != version || state.attemptId != attemptId)
                throw new InvalidOperationException("Stale startup failure");
            var next = Copy();
            Record(next, version, policy.failureLimit);
            next.rejectedAttempt = attemptId;
            next.rejectedVersion = version;
            ClearPending(next);
            // Reuse the two-copy denial fence. If the primary is locked, a new
            // process must replay the intent before opening any runtime.
            withdrawal = next;
            EnsureDurable();
        }

        private static void ClearPending(Journal next)
        {
            next.pending = "";
            next.attemptId = "";
            next.attempts = 0;
        }

        internal void Finish(string version, bool healthy)
        {
            Check(version);
            if (state.pending != version) throw new InvalidOperationException("No matching startup");
            var next = Copy();
            if (healthy)
            {
                Record(next, version, 0);
                if (next.healthy != version)
                {
                    if (!Blocked(next.healthy)) next.priorHealthy = next.healthy;
                    next.healthy = version;
                }
            }
            ClearPending(next);
            Save(next);
            report(healthy ? "healthy" : "abandoned", version, null);
        }

        internal void Check(string version)
        {
            if (Blocked(version)) throw new InvalidDataException("Release withdrawn or quarantined: " + version);
        }

        private static string Digest(byte[] data)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        private ReleaseGrant Verify(string proof, out string fingerprint)
        {
            try
            {
                var envelope = JsonUtility.FromJson<SignedRelease>(proof);
                var key = policy.keys.FirstOrDefault(k => k.id == envelope?.keyId);
                if (key == null) throw new InvalidDataException("Unknown release key");
                var data = Convert.FromBase64String(envelope.payload);
                using var rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = Convert.FromBase64String(key.modulus),
                    Exponent = Convert.FromBase64String(key.exponent)
                });
                if (rsa.KeySize < 2048 || !rsa.VerifyData(data, Convert.FromBase64String(envelope.signature),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    throw new InvalidDataException("Invalid release signature");
                var grant = JsonUtility.FromJson<ReleaseGrant>(new UTF8Encoding(false, true).GetString(data));
                if (grant?.release == null || grant.keyId != key.id || grant.channel != policy.channel || grant.platform != policy.platform ||
                    grant.sequence <= 0 || grant.sequence < policy.minimumSequence ||
                    grant.expiresUtc <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
                    grant.rollout < 0 || grant.rollout > 100 || grant.revoked == null)
                    throw new InvalidDataException("Invalid, expired or out-of-scope release grant");
                grant.release.Validate();
                foreach (var id in grant.revoked) ReleaseSet.Identifier(id);
                if (grant.revoked.Contains(grant.release.version))
                    throw new InvalidDataException("Cannot select a withdrawn release");
                if (!string.IsNullOrEmpty(grant.stable?.version))
                {
                    grant.stable.Validate();
                    if (grant.stable.runtime != grant.release.runtime || grant.stable.host != grant.release.host ||
                        grant.stable.activation != grant.release.activation ||
                        grant.stable.version == grant.release.version || grant.revoked.Contains(grant.stable.version))
                        throw new InvalidDataException("Invalid stable release");
                }
                else grant.stable = null;
                fingerprint = Digest(data);
                return grant;
            }
            catch (Exception e) when (e is ArgumentException || e is FormatException || e is CryptographicException)
            {
                throw new InvalidDataException("Malformed signed release", e);
            }
        }

        internal ReleaseSet Accept(string proof, out bool eligible, bool distinguishStale = false) =>
            Accept(proof, out eligible, out _, distinguishStale);

        internal ReleaseSet Accept(string proof, out bool eligible, out ReleaseSet stable, bool distinguishStale)
        {
            stable = null;
            EnsureDurable();
            var grant = Verify(proof, out var fingerprint);
            // Even a valid signature from a sibling host must not advance this installation's floor,
            // apply withdrawals, satisfy requireOnline or trigger restoration.
            CheckBinding(grant.release);
            if (distinguishStale && grant.sequence < state.sequence)
            {
                eligible = false;
                return null;
            }
            if (grant.sequence < state.sequence || grant.sequence == state.sequence && fingerprint != state.fingerprint)
                throw new InvalidDataException("Stale or conflicting release sequence");
            if (grant.sequence > state.sequence)
            {
                var next = Copy();
                next.sequence = grant.sequence;
                next.fingerprint = fingerprint;
                next.denied = next.denied.Concat(grant.revoked).Distinct().ToArray();
                var added = grant.revoked.Except(state.denied).ToArray();
                // The latest sequence and payload fingerprint are also a fence for forward
                // promotion. Journal the intent even when the decision only stops a rollout.
                withdrawal = next;
                EnsureDurable();
                foreach (var id in added) report("withdrawn", id, null);
            }
            stable = grant.stable;
            authorized = true;
            eligible = Eligible(grant);
            return grant.release;
        }

        // A bundled full rollout can bootstrap an empty installation. A historical
        // proof never lowers the journal floor or satisfies a live authorization requirement.
        internal ReleaseSet Bootstrap(string proof)
        {
            EnsureDurable();
            if (NeedsOnline) throw new UnauthorizedAccessException("Online authorization required");
            var grant = Verify(proof, out var fingerprint);
            CheckBinding(grant.release);
            if (grant.rollout != 100 || grant.sequence == state.sequence && state.fingerprint != fingerprint)
                throw new InvalidDataException("Expected a trusted full bootstrap grant");
            if (grant.sequence > state.sequence)
            {
                if (policy.requireOnline) throw new InvalidDataException("Bootstrap newer than online decision");
                Accept(proof, out _);
            }
            Check(grant.release.version);
            return grant.release;
        }

        private bool Eligible(ReleaseGrant grant) =>
            grant.rollout == 100 || policy.bucket >= 0 && policy.bucket < grant.rollout;

        // An older authenticated catalog is a valid offline rollback unless explicitly revoked.
        private static bool Matches(ReleaseGrant grant, ReleaseSet saved)
        {
            var selected = grant.stable?.version == saved.version ? grant.stable : grant.release;
            return JsonUtility.ToJson(selected) == JsonUtility.ToJson(saved);
        }

        internal void VerifySaved(ReleaseCatalog catalog, bool manifestsVerified = false)
        {
            var grant = Verify(catalog.proof, out var fingerprint);
            if (grant.sequence > state.sequence || grant.sequence == state.sequence && fingerprint != state.fingerprint ||
                !Matches(grant, catalog.release))
                throw new InvalidDataException("Catalog does not match signed release");
            catalog.expiresUtc = grant.expiresUtc;
            // Restore/rollback may use historical grants. A queued upgrade must prove it
            // is the release (not the stable lane) of the last durable, eligible decision.
            catalog.currentOffer = grant.sequence == state.sequence && fingerprint == state.fingerprint &&
                grant.release.version == catalog.release.version && Eligible(grant);
            Check(catalog.release.version);
            // The manager only reuses this comparison for byte-identical catalogs on a
            // warm poll. Proof, grant, files and directory membership are checked every time.
            if (manifestsVerified) return;
            for (int i = 0; i < catalog.contents.Length; ++i)
            {
                var item = catalog.contents[i];
                if (item.manifest == null || !string.Equals(Digest(Encoding.UTF8.GetBytes(item.manifest)),
                    catalog.release.groups[i].manifestSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unsigned installation manifest");
                var expected = ContentFile.Parse(item.manifest);
                if (expected.Length != item.files.Length || expected.Where((f, j) =>
                    f.path != item.files[j].path || f.length != item.files[j].length || f.hash != item.files[j].hash).Any())
                    throw new InvalidDataException("Installation differs from signed manifest");
            }
        }
    }
}
