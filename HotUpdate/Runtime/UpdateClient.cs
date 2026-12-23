using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GGFramework.GGNetwork.Transport;
using GGFramework.GGResource.Versioning;
using UnityEngine;
using Snapshot = GGFramework.GGResource.Versioning.BundleVersionStore<GGFramework.GGHotUpdate.Installation>.Snapshot;

namespace GGFramework.GGHotUpdate
{
    public enum UpdateStatus { Installed, Current, Incompatible, Declined, Prepared }

    public sealed class UpdateResult
    {
        public UpdateStatus Status { get; internal set; }
        public Snapshot Selected { get; internal set; }
        public string Directory => Selected == null ? null : Path.Combine(Selected.DirectoryPath, "content");
        public int Reused { get; internal set; }
        public int Downloaded { get; internal set; }
        public bool UsedArchive { get; internal set; }
        public bool ArchiveFailed { get; internal set; }
    }

    public sealed class UpdateOptions
    {
        public bool AllowLegacyMd5;
        public string SeedDirectory;
        public int TimeoutSeconds = 30, Retries = 2;
        public long MaxBytes = 4L * 1024 * 1024 * 1024;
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
            var result = new UpdateResult { Selected = ReadActive(), Status = UpdateStatus.Incompatible };
            o.Progress?.Invoke("check", 0, 1);
            var info = await Discover(endpoint, clientVersion, query, o, token);
            if (o.Authorize != null && !o.Authorize(info)) throw new InvalidDataException("Untrusted release");
            if (!string.IsNullOrEmpty(info.group) && info.group != group) throw new InvalidDataException("Wrong group");
            if (!info.Accepts(clientVersion)) return result;
            string staging = store.CreateStagingDirectory();
            try
            {
                var installation = await PrepareAsync(endpoint, info, group, staging, Path.Combine(staging, "content"),
                    result.Directory ?? o.SeedDirectory, result, o, token);
                if (installation == null) return result;
                string catalog = Path.Combine(staging, "installed.json");
                File.WriteAllText(catalog, JsonUtility.ToJson(installation));
                var hashes = installation.files.ToDictionary(f => "content/" + f.path, f => f.hash);
                hashes.Add("installed.json", ContentFile.Digest(catalog));
                token.ThrowIfCancellationRequested();
                o.Progress?.Invoke("activate", installation.files.Length, installation.files.Length);
                token.ThrowIfCancellationRequested();
                result.Selected = store.Activate(staging, hashes);
                result.Status = UpdateStatus.Installed;
                return result;
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }

        internal static void CheckOptions(UpdateOptions options)
        {
            if (options.MaxBytes <= 0 || options.TimeoutSeconds <= 0 || options.Retries < 0 || options.Retries > 10)
                throw new ArgumentOutOfRangeException(nameof(options));
        }

        // Transfer only. A release set prepares every group before publishing a single selection.
        internal static async Task<Installation> PrepareAsync(Uri endpoint, ReleaseInfo info, string group,
            string staging, string content, string source, UpdateResult result, UpdateOptions o, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(info.version) || info.dataUrlList == null || info.dataUrlList.Length == 0)
                throw new InvalidDataException("Missing release metadata");
            var mirrors = info.dataUrlList.Select(s =>
            {
                if (string.IsNullOrWhiteSpace(s)) throw new InvalidDataException("Empty mirror");
                var uri = new Uri(endpoint, s.TrimEnd('/') + "/");
                CheckOrigin(uri);
                return uri;
            }).ToArray();

            using var transfer = new FileDownloadClient(o.TimeoutSeconds, o.Retries);
            string list = Path.Combine(staging, "plist");
            string digest = info.manifestSha256;
            if (o.AllowLegacyMd5 && string.IsNullOrEmpty(digest)) digest = info.tablesMD5;
            if (!o.AllowLegacyMd5 && digest?.Length != 64) throw new InvalidDataException("Missing SHA-256");
            await Fetch(transfer, mirrors, info.plistName, list, digest, o, token);
            var files = ContentFile.Parse(File.ReadAllText(list), o.AllowLegacyMd5);
            File.Delete(list);
            if (files.Sum(x => Math.Max(0, x.length)) > o.MaxBytes)
                throw new InvalidDataException("Release exceeds size limit");
            Directory.CreateDirectory(content);
            var missing = new List<ContentFile>();
            var reusable = new List<ContentFile>();
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (source != null && file.Matches(Path.Combine(source, file.path)))
                    reusable.Add(file);
                else missing.Add(file);
            }
            result.Reused = reusable.Count;

            if (missing.Count == 0 && result.Selected?.Version == info.version &&
                result.Selected.Manifest.files.Length == files.Length &&
                new HashSet<string>(result.Selected.Manifest.files.Select(f => f.path)).SetEquals(files.Select(f => f.path)))
            {
                token.ThrowIfCancellationRequested();
                result.Status = UpdateStatus.Current;
                return null;
            }
            if (missing.Count > 0 && o.Confirm != null &&
                !await o.Confirm(missing.Count, missing.Any(x => x.length < 0) ? -1 : missing.Sum(x => x.length), token))
            {
                token.ThrowIfCancellationRequested();
                result.Status = UpdateStatus.Declined;
                return null;
            }

            foreach (var file in files)
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(content, file.path)));
            foreach (var file in reusable)
            {
                token.ThrowIfCancellationRequested();
                File.Copy(Path.Combine(source, file.path), Path.Combine(content, file.path));
            }
            string archive = info.archive;
            if (string.IsNullOrEmpty(archive) && o.AllowLegacyMd5 && group == "table" &&
                string.IsNullOrEmpty(info.manifestSha256)) archive = "achieve.zip";
            if (missing.Count > 0 && !string.IsNullOrEmpty(archive))
            {
                string zip = Path.Combine(staging, "payload.zip");
                try
                {
                    o.Progress?.Invoke("archive", 0, missing.Count);
                    if (!o.AllowLegacyMd5 && info.archiveSha256?.Length != 64)
                        throw new InvalidDataException("Missing archive SHA-256");
                    await Fetch(transfer, mirrors, archive, zip, info.archiveSha256, o, token);
                    TableArchive.Extract(zip, content, files, missing, o.MaxBytes, token);
                    result.UsedArchive = true;
                }
                catch (Exception error) when (error is InvalidDataException || error is IOException)
                {
                    result.ArchiveFailed = true;
                    o.Progress?.Invoke("fallback", 0, missing.Count);
                }
                finally { File.Delete(zip); }
            }

            foreach (var file in missing)
            {
                string target = Path.Combine(content, file.path);
                if (file.Matches(target)) continue;
                o.Progress?.Invoke(file.path, result.Downloaded, missing.Count);
                await Fetch(transfer, mirrors, file.path, target, file.hash, o, token);
                result.Downloaded++;
            }

            long bytes = 0;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                string target = Path.Combine(content, file.path);
                if (!file.Matches(target)) throw new InvalidDataException("Invalid content: " + file.path);
                file.length = new FileInfo(target).Length;
                if (file.length <= 0 || (bytes = checked(bytes + file.length)) > o.MaxBytes)
                    throw new InvalidDataException("Invalid installed size");
                if (file.hash.Length == 32) file.hash = ContentFile.Digest(target);
            }
            token.ThrowIfCancellationRequested();
            o.ValidateContent?.Invoke(info.version, content);
            return new Installation { version = info.version, files = files };
        }

        private static void CheckOrigin(Uri uri)
        {
            if (!uri.IsAbsoluteUri || (uri.Scheme != "https" && !(uri.IsLoopback && uri.Scheme == "http")) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidDataException("Use HTTPS or loopback HTTP");
        }

        private async Task<ReleaseInfo> Discover(Uri endpoint, string version, HotfixQuery query,
            UpdateOptions o, CancellationToken token)
        {
            if (query != null && (query.group != group || query.version != version))
                throw new ArgumentException("Query group and version must match");
            var json = await ReadDescriptorAsync(endpoint, query, o, token);
            var envelope = JsonUtility.FromJson<HotfixResponse>(json);
            if (envelope?.code != 200 || envelope.data == null) throw new InvalidDataException("Invalid GetHotfixInfo");
            return envelope.data;
        }

        internal static async Task<string> ReadDescriptorAsync(Uri endpoint, HotfixQuery query,
            UpdateOptions o, CancellationToken token)
        {
            CheckOrigin(endpoint);
            using var http = new RawHttpClient();
            var request = new RawHttpRequest(endpoint.AbsoluteUri, query == null ? "GET" : "POST",
                query == null ? null : Encoding.UTF8.GetBytes(JsonUtility.ToJson(query)),
                new Dictionary<string, string> { ["Content-Type"] = "application/json" }, o.TimeoutSeconds, redirectLimit: 0);
            for (int i = 0; ; i++)
            {
                token.ThrowIfCancellationRequested();
                using var exchange = http.Create(request);
                var response = await exchange.SendAsync(token);
                token.ThrowIfCancellationRequested();
                if (!response.Succeeded)
                {
                    if (i < o.Retries && (response.StatusCode == 0 || response.StatusCode >= 500)) continue;
                    throw new IOException("Discovery failed: " + response.StatusCode);
                }
                return response.Text;
            }
        }

        private static async Task Fetch(FileDownloadClient client, Uri[] mirrors, string relative,
            string destination, string expected, UpdateOptions o, CancellationToken token)
        {
            string path = string.Join("/", ContentFile.SafePath(relative).Split('/').Select(Uri.EscapeDataString));
            foreach (var mirror in mirrors)
            {
                string url = new Uri(mirror, path).AbsoluteUri;
                for (int attempt = 0; attempt <= o.Retries; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    string committed = null;
                    var task = client.Download(url, destination, complete: value => committed = value);
                    using var cancel = token.Register(() => task.Cancel());
                    while (!task.IsDone) await Task.Yield();
                    token.ThrowIfCancellationRequested();
                    if (committed != url) break; // Transport already exhausted its network retries.
                    if (new FileInfo(destination).Length > o.MaxBytes) throw new InvalidDataException("File too large");
                    if (string.IsNullOrEmpty(expected) || string.Equals(ContentFile.Digest(destination, expected.Length == 32),
                        expected, StringComparison.OrdinalIgnoreCase)) return;
                    File.Delete(destination);
                }
            }
            throw new IOException("Transfer or digest failed: " + relative);
        }
    }
}
