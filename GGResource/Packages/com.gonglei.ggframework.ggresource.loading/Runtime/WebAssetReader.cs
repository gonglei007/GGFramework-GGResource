using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;
using Object = UnityEngine.Object;

namespace GGFramework.GGResource.Loading
{
    /// <summary>Coroutine adapter for UnityWebRequest. The caller supplies paths and decoding policy.</summary>
    public sealed class WebAssetReader<T> where T : Object
    {
        readonly MonoBehaviour host;
        readonly Func<string, UnityWebRequest> create;
        readonly Func<string, byte[], (T Asset, long Bytes)> decode;

        public WebAssetReader(MonoBehaviour host, Func<string, UnityWebRequest> create,
            Func<string, byte[], (T Asset, long Bytes)> decode)
        {
            this.host = host ? host : throw new ArgumentNullException(nameof(host));
            this.create = create ?? throw new ArgumentNullException(nameof(create));
            this.decode = decode ?? throw new ArgumentNullException(nameof(decode));
        }

        public IDisposable Begin(string key, Action<T, long, Exception> complete)
        {
            if (complete == null) throw new ArgumentNullException(nameof(complete));
            var operation = new Operation(host, create(key));
            try
            {
                operation.Start(key, decode, complete);
                return operation;
            }
            catch { operation.Dispose(); throw; }
        }

        sealed class Operation : IDisposable
        {
            readonly MonoBehaviour host;
            UnityWebRequest request;
            Coroutine routine;

            public Operation(MonoBehaviour host, UnityWebRequest request)
            {
                this.host = host;
                this.request = request ?? throw new InvalidOperationException("No request");
            }

            public void Start(string key, Func<string, byte[], (T Asset, long Bytes)> decode,
                Action<T, long, Exception> complete)
            {
                if (!host || !host.gameObject.activeInHierarchy)
                    throw new InvalidOperationException("Inactive coroutine host");
                var pending = request.SendWebRequest();
                routine = host.StartCoroutine(Wait(pending, key, decode, complete));
                if (routine == null) throw new InvalidOperationException("Cannot start asset read");
            }

            IEnumerator Wait(UnityWebRequestAsyncOperation pending, string key,
                Func<string, byte[], (T Asset, long Bytes)> decode, Action<T, long, Exception> complete)
            {
                yield return pending;
                routine = null;
                if (request == null) yield break;
                (T Asset, long Bytes) result = default;
                Exception failure = null;
                try
                {
                    if (request.result != UnityWebRequest.Result.Success)
                        throw new InvalidOperationException(request.error);
                    result = decode(key, request.downloadHandler.data);
                }
                catch (Exception error) { failure = error; }
                complete(result.Asset, result.Bytes, failure);
            }

            public void Dispose()
            {
                var owned = request;
                request = null;
                if (owned == null) return;
                try
                {
                    if (routine != null && host) host.StopCoroutine(routine);
                    if (!owned.isDone) owned.Abort();
                }
                finally { owned.Dispose(); }
            }
        }
    }
}
