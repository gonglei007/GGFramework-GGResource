using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using GGFramework.GGResource;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

public class NativeBundleLoaderTests
{
    private const string Shared = "shared";
    private const string Lobby = "lobby";

    [UnityTest]
    public IEnumerator LoadsLocalAndRemoteBundlesAndUnloadsBoth()
    {
        string id = "NativeBundlesTest_" + Guid.NewGuid().ToString("N");
        string assets = "Assets/" + id;
        string output = Path.Combine(Path.GetTempPath(), id);
        var httpPolicy = PlayerSettings.insecureHttpOption;
        Directory.CreateDirectory(output);
        AssetDatabase.CreateFolder("Assets", id);

        try
        {
            BuildFixtures(assets, output);
            PlayerSettings.insecureHttpOption = InsecureHttpOption.DevelopmentOnly;

            yield return ReadAndUnload(new Uri(output + Path.DirectorySeparatorChar));

            using (var http = new BundleServer(output))
            {
                var requests = http.ServeAsync();
                yield return ReadAndUnload(http.DirectoryUri);
                double deadline = Time.realtimeSinceStartupAsDouble + 5;
                while (!requests.IsCompleted && Time.realtimeSinceStartupAsDouble < deadline) yield return null;
                Assert.That(requests.IsCompleted, Is.True, "The loopback server completed both responses.");
                Assert.That(requests.GetAwaiter().GetResult(), Is.EqualTo(new[] { Shared, Lobby }));
            }
        }
        finally
        {
            PlayerSettings.insecureHttpOption = httpPolicy;
            AssetDatabase.DeleteAsset(assets);
            Directory.Delete(output, true);
        }
    }

    private static void BuildFixtures(string assets, string output)
    {
        var definitions = new List<AssetBundleBuild>();
        foreach (string name in new[] { Shared, Lobby })
        {
            string asset = $"{assets}/{name}.txt";
            File.WriteAllText(asset, name);
            AssetDatabase.ImportAsset(asset, ImportAssetOptions.ForceSynchronousImport);
            definitions.Add(new AssetBundleBuild { assetBundleName = name, assetNames = new[] { asset } });
        }

        var manifest = BuildPipeline.BuildAssetBundles(output, definitions.ToArray(),
            BuildAssetBundleOptions.ChunkBasedCompression, EditorUserBuildSettings.activeBuildTarget);
        Assert.That(manifest, Is.Not.Null, "Build the ordinary AssetBundle fixtures for the active target.");
    }

    private static IEnumerator ReadAndUnload(Uri directory)
    {
        using var loader = new NativeBundleLoader(directory);
        yield return AwaitBundleLoad(loader.Load(Lobby, new[] { Shared }));
        var shared = loader.GetLoadedBundle(Shared);
        var lobby = loader.GetLoadedBundle(Lobby);
        Assert.That(shared != null && lobby != null, Is.True, "Both bundles are preloaded.");
        var payload = lobby.LoadAsset<TextAsset>(Lobby);
        Assert.That(payload.text, Is.EqualTo(Lobby));

        // Repeated preloads reuse both bundles and send no additional HTTP requests.
        yield return AwaitBundleLoad(loader.Load(Lobby, new[] { Shared }));
        Assert.That(loader.GetLoadedBundle(Shared), Is.SameAs(shared));
        Assert.That(loader.GetLoadedBundle(Lobby), Is.SameAs(lobby));

        loader.Dispose();
        Assert.That(shared == null && lobby == null && payload == null, Is.True,
            "Disposal unloads both bundles and their loaded assets.");
    }

    private static IEnumerator AwaitBundleLoad(IEnumerator load)
    {
        // The Edit Mode runner does not wait on native AsyncOperation yields.
        using var lifetime = load as IDisposable;
        double deadline = EditorApplication.timeSinceStartup + 20;
        while (load.MoveNext())
        {
            if (load.Current is IEnumerator dependency)
            {
                yield return AwaitBundleLoad(dependency);
                continue;
            }

            var operation = (AsyncOperation)load.Current;
            while (!operation.isDone && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(operation.isDone, Is.True, "The native Bundle operation timed out.");
        }
    }

    private sealed class BundleServer : IDisposable
    {
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly Dictionary<string, byte[]> bundles;

        public Uri DirectoryUri => new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");

        public BundleServer(string directory)
        {
            bundles = new Dictionary<string, byte[]>
            {
                [Shared] = File.ReadAllBytes(Path.Combine(directory, Shared)),
                [Lobby] = File.ReadAllBytes(Path.Combine(directory, Lobby))
            };
            listener.Start();
        }

        public async Task<List<string>> ServeAsync()
        {
            var requested = new List<string>();
            for (int i = 0; i < bundles.Count; i++)
            {
                using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                string request = await reader.ReadLineAsync().ConfigureAwait(false);
                string name = request.Split(' ')[1].TrimStart('/');
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync().ConfigureAwait(false))) { }

                requested.Add(name);
                byte[] body = bundles[name];
                byte[] headers = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, 0, headers.Length).ConfigureAwait(false);
                await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            }
            return requested;
        }

        public void Dispose() => listener.Stop();
    }
}
