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
    }

    public sealed class ReleaseEvent
    {
        public string Stage { get; }
        public string Version { get; }
        public string Reason { get; }
        public long PayloadBytes { get; }
        public int Retries { get; }
        public long TransferMilliseconds { get; }
        internal ReleaseEvent(string stage, string version, string reason, long bytes = 0, int retries = 0, long elapsed = 0)
        {
            Stage = stage;
            Version = version;
            Reason = reason;
            PayloadBytes = bytes;
            Retries = retries;
            TransferMilliseconds = elapsed;
        }
    }

    // Owned by one manager under the selector's writer lease. This journal is independent of
    // the rollback pointers: restoring a stale selector must never undo a learned withdrawal.
    internal sealed class ReleaseSafety
    {
        [Serializable]
        private sealed class Journal
        {
            public string channel, platform, fingerprint, pending, healthy, checksum;
            public long sequence;
            public int attempts;
            public string[] denied = Array.Empty<string>();
        }

        private readonly string path;
        private readonly ReleaseProtection policy;
        private Journal state;
        private string startedHere;
        private readonly Action<string, string, string> report;

        internal static string PathFor(string root) => Path.Combine(root, "release-safety.json");

        internal ReleaseSafety(string root, ReleaseProtection settings, Action<string, string, string> report)
        {
            this.report = report;
            path = PathFor(root);
            policy = JsonUtility.FromJson<ReleaseProtection>(JsonUtility.ToJson(settings));
            ReleaseSet.Identifier(policy.channel);
            ReleaseSet.Identifier(policy.platform);
            if (policy.failureLimit < 1 || policy.bucket < -1 || policy.bucket >= 100 ||
                policy.minimumSequence < 0 || policy.keys == null || policy.keys.Length == 0 ||
                policy.keys.Any(k => k == null || string.IsNullOrWhiteSpace(k.id)) ||
                policy.keys.Select(k => k.id).Distinct().Count() != policy.keys.Length)
                throw new ArgumentException("Invalid release protection settings");

            string text;
            try { text = File.ReadAllText(path); }
            catch (FileNotFoundException)
            {
                if (File.Exists(Path.Combine(root, "release-selection.json")) ||
                    File.Exists(Path.Combine(root, "release-selection.json.bak")))
                    throw new InvalidDataException("Missing safety journal. Use a separate root for protected releases.");
                Save(new Journal { channel = policy.channel, platform = policy.platform });
                return;
            }
            state = JsonUtility.FromJson<Journal>(text);
            if (state == null || state.channel != policy.channel || state.platform != policy.platform ||
                state.denied == null || state.attempts < 0 || state.sequence < 0 ||
                state.sequence > 0 && string.IsNullOrEmpty(state.fingerprint))
                throw new InvalidDataException("Invalid or mismatched safety journal");
            string expected = state.checksum;
            state.checksum = "";
            if (string.IsNullOrEmpty(expected) || expected != Digest(Encoding.UTF8.GetBytes(JsonUtility.ToJson(state))))
                throw new InvalidDataException("Corrupt safety journal");
            state.checksum = expected;
            if (!string.IsNullOrEmpty(state.pending) && state.attempts >= policy.failureLimit)
            {
                string failed = state.pending;
                var next = Copy();
                next.denied = next.denied.Append(failed).Distinct().ToArray();
                ClearPending(next);
                Save(next);
                report("quarantined", failed, "unconfirmed-starts");
            }
        }

        private Journal Copy() => JsonUtility.FromJson<Journal>(JsonUtility.ToJson(state));

        private void Save(Journal next)
        {
            next.checksum = "";
            next.checksum = Digest(Encoding.UTF8.GetBytes(JsonUtility.ToJson(next)));
            ReleaseSetStore.Replace(path, next, default);
            state = next;
        }

        internal bool Blocked(string version) => state.denied.Contains(version);
        internal bool Healthy(string version) => version == state.healthy && !Blocked(version);

        internal Action Begin(string version)
        {
            Check(version);
            var prior = state;
            var priorStarted = startedHere;
            var next = Copy();
            next.attempts = next.pending == version ? checked(next.attempts + (startedHere == version ? 0 : 1)) : 1;
            next.pending = version;
            Save(next);
            report("startup", version, null);
            startedHere = version;
            return () => { Save(prior); startedHere = priorStarted; };
        }

        private static void ClearPending(Journal next)
        {
            next.pending = "";
            next.attempts = 0;
        }

        internal void Finish(string version, bool healthy)
        {
            Check(version);
            if (state.pending != version) throw new InvalidOperationException("No matching startup");
            var next = Copy();
            if (healthy) next.healthy = version;
            ClearPending(next);
            Save(next);
            startedHere = null;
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
                fingerprint = Digest(data);
                return grant;
            }
            catch (Exception e) when (e is ArgumentException || e is FormatException || e is CryptographicException)
            {
                throw new InvalidDataException("Malformed signed release", e);
            }
        }

        internal ReleaseSet Accept(string proof, out bool eligible)
        {
            var grant = Verify(proof, out var fingerprint);
            if (grant.sequence < state.sequence || grant.sequence == state.sequence && fingerprint != state.fingerprint)
                throw new InvalidDataException("Stale or conflicting release sequence");
            if (grant.sequence > state.sequence)
            {
                var next = Copy();
                next.sequence = grant.sequence;
                next.fingerprint = fingerprint;
                next.denied = next.denied.Concat(grant.revoked).Distinct().ToArray();
                Save(next);
                foreach (var id in grant.revoked) report("withdrawn", id, null);
            }
            eligible = grant.rollout == 100 || policy.bucket >= 0 && policy.bucket < grant.rollout;
            return grant.release;
        }

        // An older authenticated catalog is a valid offline rollback unless explicitly revoked.
        internal void VerifySaved(ReleaseCatalog catalog)
        {
            var grant = Verify(catalog.proof, out var fingerprint);
            if (grant.sequence > state.sequence || grant.sequence == state.sequence && fingerprint != state.fingerprint ||
                JsonUtility.ToJson(grant.release) != JsonUtility.ToJson(catalog.release))
                throw new InvalidDataException("Catalog does not match signed release");
            Check(grant.release.version);
            for (int i = 0; i < catalog.contents.Length; ++i)
            {
                var item = catalog.contents[i];
                if (item.manifest == null || !string.Equals(Digest(Encoding.UTF8.GetBytes(item.manifest)),
                    grant.release.groups[i].manifestSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unsigned installation manifest");
                var expected = ContentFile.Parse(item.manifest);
                if (expected.Length != item.files.Length || expected.Where((f, j) =>
                    f.path != item.files[j].path || f.length != item.files[j].length || f.hash != item.files[j].hash).Any())
                    throw new InvalidDataException("Installation differs from signed manifest");
            }
        }
    }
}
