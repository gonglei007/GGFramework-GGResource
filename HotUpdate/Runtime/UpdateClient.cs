using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GGFramework.GGResource.Versioning;
using UnityEngine;
using Snapshot = GGFramework.GGResource.Versioning.BundleVersionStore<GGFramework.GGHotUpdate.Installation>.Snapshot;

namespace GGFramework.GGHotUpdate
{
    public enum UpdateStatus { Installed, Current, Incompatible, Declined, Prepared, NoUsableRelease, NextLaunch, RestartRequired, RollbackUnavailable }

    public sealed class UpdateResult
    {
        public UpdateStatus Status { get; internal set; }
        public Snapshot Selected { get; internal set; }
        public string Directory => Selected == null ? null : Path.Combine(Selected.DirectoryPath, "content");
        public int Reused { get; internal set; }
        public int Downloaded { get; internal set; }
        public int Cached { get; internal set; }
        public bool UsedDelta { get; internal set; }
        public bool UsedArchive { get; internal set; }
        public bool ArchiveFailed { get; internal set; }
    }

    public sealed class UpdateOptions
    {
        public bool AllowLegacyMd5;
        public string SeedDirectory;
        // TimeoutSeconds bounds metadata attempts and payload inactivity, not a healthy stream.
        public int TimeoutSeconds = 30, Retries = 2;
        public int SessionTimeoutSeconds = 1800;
        public long PartialCacheBytes = 4L * 1024 * 1024 * 1024;
        public bool AdaptiveConcurrency = true;
        public long MaxBytes = 4L * 1024 * 1024 * 1024;
        public long MaxSetBytes = 8L * 1024 * 1024 * 1024;
        public long CacheBytes = 512L * 1024 * 1024, ReserveBytes = 16L * 1024 * 1024;
        public int Concurrency = 4, RetryBudget = 16, MirrorSwitchBudget = 32, MetadataBytes = 8 * 1024 * 1024;
        // Protected sets only. Reject the stale grant but restore locally verified content.
        public bool RestoreOnStaleGrant;
        public bool PreferFullArchive;
        public Func<string, long> AvailableBytes;
        public Action<DownloadProgress> TransferProgress;
        // Optional policy hook after verified manifests and before legacy confirmation.
        public Func<ReleasePlan, CancellationToken, Task<PlanDecision>> ReviewPlan;
        public Func<int, long, CancellationToken, Task<bool>> Confirm;
        public Action<string, int, int> Progress;
        public Func<ReleaseInfo, bool> Authorize;
        // Throw on an invalid table schema or a Lua compile error before changing the selected version.
        public Action<string, string> ValidateContent;
    }

    // One store per group. The writer lease spans discovery through promotion,
    // so an older attempt cannot supersede a later selection.
    public sealed class UpdateClient
    {
        private readonly string root, group;
        private readonly BundleVersionStore<Installation> store;

        public UpdateClient(string directory, string group)
        {
            if (ContentFile.SafePath(group).Contains("/")) throw new ArgumentException(nameof(group));
            this.group = group;
            root = Path.GetFullPath(Path.Combine(directory, group));
            store = new BundleVersionStore<Installation>(root, "installed.json", Installation.Parse);
        }

        public Snapshot ReadActive() => store.ReadActiveVersion();

        // GET for a static CDN descriptor. Supply a query for GetHotfixInfo POST.
        public async Task<UpdateResult> UpdateAsync(Uri endpoint, string clientVersion, UpdateOptions options = null,
            CancellationToken token = default, HotfixQuery query = null)
        {
            var o = options ?? new UpdateOptions();
            CheckOptions(o);
            token.ThrowIfCancellationRequested();
            CheckOrigin(endpoint);
            Directory.CreateDirectory(root);
            using var lease = new FileStream(Path.Combine(root, "update.writer"), FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None);
            using var session = new ReleaseDownload(root, endpoint, o, token);
            var result = new UpdateResult { Selected = await Task.Run(ReadActive, token), Status = UpdateStatus.Incompatible };
            o.Progress?.Invoke("check", 0, 1);
            if (query != null && (query.group != group || query.version != clientVersion))
                throw new ArgumentException("Query group and version must match");
            var json = await session.Descriptor(query == null ? null : Encoding.UTF8.GetBytes(JsonUtility.ToJson(query)));
            var envelope = JsonUtility.FromJson<HotfixResponse>(json);
            if (envelope?.code != 200 || envelope.data == null) throw new InvalidDataException("Invalid GetHotfixInfo");
            var info = envelope.data;
            if (string.IsNullOrEmpty(info.group)) info.group = group;
            if (o.Authorize != null && !o.Authorize(info)) throw new InvalidDataException("Untrusted release");
            if (!string.IsNullOrEmpty(info.group) && info.group != group) throw new InvalidDataException("Wrong group");
            if (!info.Accepts(clientVersion)) return result;
            string staging = store.CreateStagingDirectory();
            try
            {
                var installations = await session.Prepare(new[] { info }, Path.Combine(staging, "content"),
                    _ => result.Directory ?? o.SeedDirectory, _ => result.Selected?.Version, result, null);
                if (installations == null) return result;
                var installation = installations[0];
                string catalog = Path.Combine(staging, "installed.json");
                File.WriteAllText(catalog, JsonUtility.ToJson(installation));
                var hashes = installation.files.ToDictionary(f => "content/" + f.path, f => f.hash);
                hashes.Add("installed.json", ContentFile.Digest(catalog));
                token.ThrowIfCancellationRequested();
                o.Progress?.Invoke("activate", installation.files.Length, installation.files.Length);
                token.ThrowIfCancellationRequested();
                result.Selected = await Task.Run(() => store.Activate(staging, hashes), token);
                result.Status = UpdateStatus.Installed;
                return result;
            }
            finally
            {
                await session.Trim();
                if (Directory.Exists(staging)) await Task.Run(() => Directory.Delete(staging, true));
            }
        }

        internal static void CheckOptions(UpdateOptions options)
        {
            if (options.MaxBytes <= 0 || options.MaxSetBytes <= 0 || options.CacheBytes < 0 ||
                options.ReserveBytes < 0 || options.MetadataBytes <= 0 || options.RetryBudget < 0 || options.MirrorSwitchBudget < 0 ||
                options.PartialCacheBytes < 0 || options.SessionTimeoutSeconds <= 0 ||
                options.SessionTimeoutSeconds > int.MaxValue / 1000 || options.TimeoutSeconds > int.MaxValue / 1000 ||
                options.Concurrency < 1 || options.Concurrency > 32 || options.TimeoutSeconds <= 0 || options.Retries < 0 || options.Retries > 10)
                throw new ArgumentOutOfRangeException(nameof(options));
        }

        internal static void CheckOrigin(Uri uri)
        {
            if (!uri.IsAbsoluteUri || (uri.Scheme != "https" && !(uri.IsLoopback && uri.Scheme == "http")) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidDataException("Use HTTPS or loopback HTTP");
        }

    }
}
