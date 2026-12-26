using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GGFramework.GGNetwork.Transport;

namespace GGFramework.GGHotUpdate
{
    public sealed class DownloadProgress
    {
        public long PlannedBytes { get; internal set; }
        public long ReceivedBytes { get; internal set; }
        public long RemainingBytes { get; internal set; }
        public double BytesPerSecond { get; internal set; }
        public double? SecondsRemaining { get; internal set; }
        public int ActiveRequests { get; internal set; }
        public int Retries { get; internal set; }
        public int MirrorSwitches { get; internal set; }
    }

    // One budget for the descriptor, manifests, archives, integrity failures and all mirrors.
    internal sealed partial class ReleaseDownload : IDisposable
    {
        private readonly UpdateOptions options;
        private readonly CancellationToken token, caller;
        private readonly CancellationTokenSource deadline, session;
        private int concurrency, successes;
        private readonly string cache;
        private readonly Uri endpoint;
        private readonly RangeTransport transport = new RangeTransport();
        private readonly Stopwatch clock = new Stopwatch();
        private readonly Random jitter = new Random();
        private long planned, received, remaining;
        private int retries, active, switches;
        private readonly Dictionary<Uri, long> cooling = new Dictionary<Uri, long>();
        private readonly Dictionary<Uri, (Uri file, long at)> missing = new();
        private readonly Stopwatch uptime = Stopwatch.StartNew();
        internal int MirrorSwitches => Volatile.Read(ref switches);
        private bool unknown;
        internal long PayloadBytes => Interlocked.Read(ref received);
        internal int Retries => Volatile.Read(ref retries);
        internal long ElapsedMilliseconds => clock.ElapsedMilliseconds;
        internal Exception CleanupError { get; private set; }

        internal ReleaseDownload(string root, Uri endpoint, UpdateOptions options, CancellationToken token)
        {
            this.options = options;
            this.endpoint = endpoint;
            cache = Path.Combine(root, ".downloads");
            Directory.CreateDirectory(cache);
            caller = token;
            concurrency = options.Concurrency;
            deadline = new CancellationTokenSource(TimeSpan.FromSeconds(options.SessionTimeoutSeconds));
            session = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            this.token = session.Token;
        }

        public void Dispose()
        {
            transport.Dispose();
            session.Dispose();
            deadline.Dispose();
        }

        private async Task<T> WithinDeadline<T>(Func<Task<T>> operation)
        {
            try
            {
                var result = await operation();
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException e) when (!caller.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new IOException("Download session timed out", new TimeoutException("Session deadline exceeded", e));
            }
        }

        internal async Task Trim()
        {
            try
            {
                await Task.Run(() =>
                {
                    var files = new DirectoryInfo(cache).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc);
                    long available = options.CacheBytes;
                    long partial = available == 0 ? 0 : options.PartialCacheBytes;
                    foreach (var file in files)
                    {
                        if (file.Extension != ".blob" && file.Extension != ".part" &&
                            file.Extension != ".tmp") continue;
                        if (file.Extension == ".part")
                        {
                            if (file.Length > partial) file.Delete();
                            else partial -= file.Length;
                        }
                        else if (file.Extension == ".tmp" || file.Length > available) file.Delete();
                        else available -= file.Length;
                    }
                });
            }
            catch (Exception e) when (ReleaseSetStore.IsStorageError(e)) { CleanupError = e; }
        }

        internal async Task<string> Descriptor(byte[] post = null)
        {
            await Trim();
            return await WithinDeadline(() => Task.Run(() => Text(new[] { endpoint }, "descriptor", null, post), token));
        }

        private async Task<string> Text(Uri[] uris, string name, string digest, byte[] post = null)
        {
            string temp = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await Fetch(uris, name, temp, digest, -1, options.MetadataBytes, false, post);
                return File.ReadAllText(temp);
            }
            finally { File.Delete(temp); }
        }

        // Score the configured base URI (including its path), not individual files.
        // A cooling mirror remains a last resort. After 30s only one request probes
        // the preferred route, while concurrent workers keep using the live route.
        private Uri[] Paths(Uri[] mirrors, string path)
        {
            string relative = string.Join("/", ContentFile.SafePath(path).Split('/').Select(Uri.EscapeDataString));
            lock (cooling)
            {
                bases.UnionWith(mirrors);
                var ordered = mirrors.Distinct().OrderBy(m =>
                    cooling.TryGetValue(m, out long until) && until > uptime.ElapsedMilliseconds).ToArray();
                if (cooling.ContainsKey(ordered[0]))
                    cooling[ordered[0]] = uptime.ElapsedMilliseconds + 30000;
                return ordered.Select(m => new Uri(m, relative)).ToArray();
            }
        }

        private void Observe(Uri url, bool failed, bool notFound = false)
        {
            lock (cooling)
            {
                var origin = bases.Where(m => m.IsBaseOf(url)).OrderByDescending(m => m.AbsolutePath.Length).FirstOrDefault();
                if (origin == null) return;
                long now = uptime.ElapsedMilliseconds;
                if (notFound)
                {
                    // A single absent object says nothing about the rest of the replica.
                    if (!missing.TryGetValue(origin, out var prior) || now - prior.at > 15000)
                    {
                        missing[origin] = (url, now);
                        return;
                    }
                    if (prior.file == url) return;
                    missing.Remove(origin);
                }
                if (failed) cooling[origin] = now + 30000;
                else if (cooling.Remove(origin)) missing.Remove(origin);
            }
        }

        private readonly HashSet<Uri> bases = new HashSet<Uri>();

        private async Task Fetch(Uri[] urls, string label, string part, string hash, long length,
            long limit, bool payload, byte[] post = null)
        {
            bool resumable = length > 0 && hash?.Length == 64;
            int index = 0, extra = 0;
            long credited = resumable && payload ? length - Needed(hash, length) : 0;
            void Record(int count)
            {
                Interlocked.Add(ref received, count);
                credited += count;
                Interlocked.Add(ref remaining, -count);
            }
            for (;;)
            {
                token.ThrowIfCancellationRequested();
                long offset = resumable && File.Exists(part) ? new FileInfo(part).Length : 0;
                if (resumable && offset >= length)
                {
                    if (offset == length && Matches(part, hash, token))
                    {
                        if (payload) Interlocked.Add(ref remaining, credited - length);
                        return;
                    }
                    File.Delete(part);
                    offset = 0;
                }
                if (payload) Interlocked.Add(ref remaining, credited - offset);
                credited = offset;
                try
                {
                    Interlocked.Increment(ref active);
                    try
                    {
                        if (!payload)
                            await transport.ReceiveAsync(urls[index], part, offset, length, limit,
                                options.TimeoutSeconds, token, null, post);
                        else
                        {
                            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                            var timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
                            idle.CancelAfter(timeout);
                            try
                            {
                                await transport.ReceiveAsync(urls[index], part, offset, length, limit,
                                    options.SessionTimeoutSeconds, idle.Token, count =>
                                    {
                                        idle.CancelAfter(timeout);
                                        Record(count);
                                    });
                            }
                            catch (OperationCanceledException e) when (!token.IsCancellationRequested && idle.IsCancellationRequested)
                            {
                                throw new TransferFailure("Payload idle timeout", cause: e);
                            }
                        }
                    }
                    finally { Interlocked.Decrement(ref active); }
                    if (!string.IsNullOrEmpty(hash) && !Matches(part, hash, token))
                        throw new TransferFailure("Digest mismatch", 200, true);
                    Observe(urls[index], false);
                    if (payload && options.AdaptiveConcurrency)
                        lock (jitter)
                            if (concurrency < options.Concurrency && ++successes >= 4)
                            {
                                successes = 0;
                                concurrency++;
                            }
                    return;
                }
                catch (TransferFailure error)
                {
                    token.ThrowIfCancellationRequested();
                    if (error.DiscardPartial || !resumable) File.Delete(part);
                    int status = error.Status;
                    if (status == 401 || status == 403)
                        throw new UnauthorizedAccessException("Authorization rejected for " + label, error);
                    bool transient = status == 0 || status == 408 || status == 429 || status >= 500;
                    if (status == 404) Observe(urls[index], true, true);
                    else if (transient || error.DiscardPartial) Observe(urls[index], true);
                    if (transient && payload && options.AdaptiveConcurrency)
                        lock (jitter)
                        {
                            successes = 0;
                            concurrency = Math.Max(1, concurrency / 2);
                        }
                    bool nextMirror = urls.Length > 1 && index + 1 < urls.Length;
                    bool retryable = transient || error.DiscardPartial;
                    if ((!nextMirror && (!retryable || extra >= options.Retries)) || !TakeRetry(nextMirror))
                        throw new IOException("Transfer failed (" + error.Message + "): " + label, error);
                    if (nextMirror) index++;
                    else { extra++; index = 0; }
                    if (!nextMirror && transient)
                    {
                        int noise;
                        lock (jitter) noise = jitter.Next(100);
                        var delay = TimeSpan.FromMilliseconds(Math.Min(5000, 250 * (1 << (extra - 1))) + noise);
                        if (error.RetryAfter > delay) delay = error.RetryAfter.Value;
                        if (delay.TotalSeconds > options.TimeoutSeconds)
                            throw new IOException("Retry-After exceeds timeout: " + label, error);
                        await Task.Delay(delay, token);
                    }
                }
            }
        }

        private bool TakeRetry(bool switchMirror)
        {
            lock (jitter)
            {
                if (switchMirror)
                {
                    if (switches >= options.MirrorSwitchBudget) return false;
                    switches++;
                    return true;
                }
                if (retries >= options.RetryBudget) return false;
                retries++;
                return true;
            }
        }

        private static bool Matches(string path, string sha, CancellationToken ct) =>
            string.Equals(ContentFile.Digest(path, sha.Length == 32, ct), sha, StringComparison.OrdinalIgnoreCase);

        private void Notify(bool finished)
        {
            if (options.TransferProgress == null) return;
            long bytes = Interlocked.Read(ref received);
            long left = finished ? 0 : unknown ? -1 : Math.Max(0, Interlocked.Read(ref remaining));
            double rate = bytes / Math.Max(0.001, clock.Elapsed.TotalSeconds);
            options.TransferProgress(new DownloadProgress
            {
                PlannedBytes = unknown ? -1 : planned, ReceivedBytes = bytes, RemainingBytes = left,
                BytesPerSecond = rate, SecondsRemaining = left == 0 ? 0 : rate > 0 && left > 0 ? left / rate : (double?)null,
                ActiveRequests = Volatile.Read(ref active), Retries = Volatile.Read(ref retries), MirrorSwitches = this.MirrorSwitches
            });
        }
    }
}
