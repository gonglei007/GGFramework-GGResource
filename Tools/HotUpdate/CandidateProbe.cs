// Process-death harness. Keep the real manager, installer, selector, journal and signature
// verification. Replace only the network boundary with deterministic local fixture bytes.
using GGFramework.GGHotUpdate;
using GGFramework.GGNetwork.Transport;
using UnityEngine;

internal sealed class CandidateProbe : IDisposable
{
    public void Dispose() { }

    internal static async Task Run(string root, string phase)
    {
        RangeTransport.Source = root;
        var policy = JsonUtility.FromJson<ReleaseProtection>(File.ReadAllText(Path.Combine(root, "keys.json")));
        using var manager = new HotUpdateManager<CandidateProbe>(root, "1.2.3", new[] { "table" },
            (view, _) =>
            {
                if (view.Version == "v2")
                {
                    if (phase == "manager-reject") throw new InvalidDataException("Rejected content");
                    // The next process must first restore v1 without forgiving the failed v2.
                    Environment.Exit(77);
                }
                return Task.FromResult(new CandidateProbe());
            }, null, policy);
        if (phase == "manager-offline" || phase == "manager-blocked")
        {
            bool expected = phase == "manager-offline";
            if (await manager.RestoreAsync() != expected || (manager.Active != null) != expected)
                throw new Exception("Unexpected offline decision");
            if (expected) manager.ConfirmHealthy();
            return;
        }
        try
        {
            var options = phase == "manager-renew" ? new UpdateOptions { AvailableBytes = _ => 0 } : null;
            var status = await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json"), options);
            if (phase == "manager-renew" && status != UpdateStatus.Current)
                throw new Exception("Renewal staged another installation");
            if (phase != "manager-initial" && phase != "manager-renew")
                throw new Exception("Unexpected successful update");
        }
        catch (InvalidDataException ex) when (phase == "manager-rescue" &&
            ex.Message == "Release withdrawn or quarantined: v2") { }
        catch (InvalidDataException ex) when (phase == "manager-reject" &&
            ex.Message == "Rejected content") { }
        if (manager.Active?.Files.Version != "v1") throw new Exception("Missing healthy fallback");
        manager.ConfirmHealthy();
    }
}

namespace GGFramework.GGNetwork.Transport
{
    internal sealed class TransferFailure : IOException
    {
        public int Status { get; }
        public bool DiscardPartial { get; }
        public TimeSpan? RetryAfter => null;
        public TransferFailure(string message, int status = 0, bool discard = false, Exception cause = null)
            : base(message, cause) { Status = status; DiscardPartial = discard; }
    }

    internal sealed class RangeTransport : IDisposable
    {
        internal static string Source;
        public void Dispose() { }
        public Task ReceiveAsync(Uri uri, string part, long offset, long length, long limit, int timeout,
            CancellationToken token, Action<int> progress, byte[] post = null)
        {
            token.ThrowIfCancellationRequested();
            if (offset != 0 || uri.Host != "fixture.invalid") throw new InvalidOperationException();
            var bytes = File.ReadAllBytes(Path.Combine(Source, Path.GetFileName(uri.AbsolutePath)));
            File.WriteAllBytes(part, bytes);
            progress?.Invoke(bytes.Length);
            return Task.CompletedTask;
        }
    }
}
