using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace GGFramework.GGResource
{
    /// <summary>Owns ordinary Unity AssetBundles from one local directory or HTTP endpoint.</summary>
    public sealed class NativeBundleLoader : IDisposable
    {
        private readonly Uri directory;
        private readonly Dictionary<string, AssetBundle> bundles = new Dictionary<string, AssetBundle>(StringComparer.Ordinal);
        private readonly List<AssetBundle> loadOrder = new List<AssetBundle>();
        private UnityWebRequest pendingDownload;
        private AssetBundleCreateRequest pendingFile;
        private bool loading;
        private bool disposed;

        public NativeBundleLoader(Uri directory)
        {
            if (directory == null || !directory.IsAbsoluteUri ||
                (!directory.IsFile && directory.Scheme != Uri.UriSchemeHttp && directory.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(directory.Query) || !string.IsNullOrEmpty(directory.Fragment))
                throw new ArgumentException("An absolute file or HTTP directory URI is required.", nameof(directory));

            var builder = new UriBuilder(directory);
            if (!builder.Path.EndsWith("/", StringComparison.Ordinal)) builder.Path += "/";
            this.directory = builder.Uri;
        }

        /// <summary>Preloads ordered dependencies, then the requested Bundle. Run one load at a time per loader.</summary>
        public IEnumerator Load(string bundleName, IReadOnlyList<string> orderedDependencies = null)
        {
            if (disposed) throw new ObjectDisposedException(nameof(NativeBundleLoader));
            if (loading || pendingFile != null || pendingDownload != null)
                throw new InvalidOperationException("Only one Bundle preload can run at a time.");

            // Check all names before opening any files or requests.
            Resolve(bundleName);
            if (orderedDependencies != null)
                foreach (string dependency in orderedDependencies) Resolve(dependency);

            loading = true;
            try
            {
                if (orderedDependencies != null)
                    foreach (string dependency in orderedDependencies) yield return LoadOne(dependency);
                yield return LoadOne(bundleName);
            }
            finally
            {
                loading = false;
            }
        }

        public AssetBundle GetLoadedBundle(string bundleName)
        {
            if (disposed) throw new ObjectDisposedException(nameof(NativeBundleLoader));
            return bundles.TryGetValue(bundleName, out var bundle) ? bundle : null;
        }

        private IEnumerator LoadOne(string name)
        {
            if (disposed) throw new ObjectDisposedException(nameof(NativeBundleLoader));
            if (bundles.ContainsKey(name)) yield break;

            Uri uri = Resolve(name);
            AssetBundle bundle;
            if (uri.IsFile)
            {
                if (!File.Exists(uri.LocalPath)) throw new FileNotFoundException("Bundle file not found.", uri.LocalPath);
                var request = AssetBundle.LoadFromFileAsync(uri.LocalPath);
                pendingFile = request;
                try
                {
                    yield return request;
                    if (disposed) yield break;
                    bundle = request.assetBundle;
                    pendingFile = null;
                }
                finally
                {
                    if (ReferenceEquals(pendingFile, request)) ReleasePendingFile();
                }
            }
            else
            {
                var request = UnityWebRequestAssetBundle.GetAssetBundle(uri);
                pendingDownload = request;
                try
                {
                    yield return request.SendWebRequest();
                    if (disposed) yield break;
                    if (request.result != UnityWebRequest.Result.Success)
                        throw new IOException($"Bundle download failed ({request.responseCode}): {name}.");
                    bundle = DownloadHandlerAssetBundle.GetContent(request);
                }
                finally
                {
                    if (ReferenceEquals(pendingDownload, request))
                    {
                        pendingDownload = null;
                        request.Dispose();
                    }
                }
            }

            if (bundle == null) throw new InvalidDataException("Could not load Unity AssetBundle: " + name);
            bundles.Add(name, bundle);
            loadOrder.Add(bundle);
        }

        private Uri Resolve(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '\\', ':', '?', '#' }) >= 0)
                throw new ArgumentException("A relative Bundle name is required.", nameof(name));
            string[] parts = name.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0 || parts[i] == "." || parts[i] == "..")
                    throw new ArgumentException("A relative Bundle name is required.", nameof(name));
                parts[i] = Uri.EscapeDataString(parts[i]);
            }
            return new Uri(directory, string.Join("/", parts));
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            if (pendingDownload != null)
            {
                var request = pendingDownload;
                pendingDownload = null;
                request.Abort();
                request.Dispose();
            }
            if (pendingFile != null) ReleasePendingFile();
            for (int i = loadOrder.Count - 1; i >= 0; i--)
                loadOrder[i].Unload(true);
            loadOrder.Clear();
            bundles.Clear();
        }

        private void ReleasePendingFile()
        {
            var request = pendingFile;
            pendingFile = null;
            // A native file request cannot be aborted. Release its Bundle on completion.
            request.completed += _ => request.assetBundle?.Unload(true);
        }
    }
}
