using System.Collections.Generic;
using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

using Loxodon.Framework.Bundles;
using Loxodon.Framework.Contexts;
using Loxodon.Framework.Asynchronous;
using GGFramework.GGResource;
using GGFramework.GGResource.Groups;

/**
 * 优先从Persistent加载，如果没有，从Streaming加载。
 * 支持异步加载。
 * 支持资源缓存。
 * 要可以根据清单加载。清单用表格维护，按系统模块分表（如UI、特效。。。）。加字段：分组、版本。
 * 支持分批加载。
 * 资源分组：通用，大厅，房间。可获取组加载状态和进度。
 * 加载异常处理。各个系统保障自己的容错。
 * 各个管理系统要在合适的时机Object实例化，在合适的时机进行Object卸载。重要：有的对象要用于持续创建实体，所以要考虑如何存储和释放。
 * TODO: 要支持多线程。
 */
public class ResourceSystem : Singleton<ResourceSystem>
{
    //public enum Stage
    //{
    //    Framework,
    //    Lobby,
    //    Room,
    //    Float,
    //}

    public enum Tag {
        UI,
        Model,
        VFX,
        Other,
    }

    public enum State {
        Unloaded,
        Loading,
        Loaded,
        Failed,
    }

    private string FrameworkBundleName = "";

    public Action<Exception> onHighResourceLoaded = null; //0优先级的资源完成加载。
    public Action<Exception> onAllResourceLoaded = null;
    public Action<ResourceItem> onResourceLoaded = null;
    //public LuaFunction onResourceLoadedX = null;

    private IResources resources;

    private ResourceGroups<Tag, ResourceItem, ResourceObject> groups;
    private ResourceGroups<Tag, ResourceItem, ResourceObject> Groups =>
        groups ??= new ResourceGroups<Tag, ResourceItem, ResourceObject>(
            (bundle, name, loaded, complete) => ReadBundleAssetsAsync(bundle, name, loaded,
                success => complete(success ? null : new IOException("Unable to load resource Bundle: " + bundle))),
            (bundle, name, asset) => new ResourceObject(bundle, name, asset),
            ownsLoadedAssets: true);

    private Dictionary<string, string> assetBundleMap = new Dictionary<string, string>(1000);

    public const string DefaultGroup = "all";
    private string group = DefaultGroup;

    public string Group
    {
        get => group;
        set => group = string.IsNullOrWhiteSpace(value) ? DefaultGroup : value;
    }

    public int LoadNumber => Groups.Progress(Group).Completed;
    public int LoadTotal => Groups.Progress(Group).Total;

    public new void OnDestroy()
    {
        groups?.Dispose();
        base.OnDestroy();
    }

    public void Init(string FrameworkBundleName)
    {
        Init(FrameworkBundleName, null);
    }

    public void Init(string FrameworkBundleName, BundleVersionStore versionStore)
    {
        this.FrameworkBundleName = FrameworkBundleName;
        this.resources = CreateResources(versionStore);

        ApplicationContext context = Context.GetApplicationContext();
        context.GetContainer().Unregister<IResources>();
        context.GetContainer().Register<IResources>(this.resources);
    }

    IResources CreateResources(BundleVersionStore versionStore)
    {
//        IResources resources = null;
#if UNITY_EDITOR
        if (SimulationSetting.IsSimulationMode)
        {
            Debug.Log("Use SimulationResources. Run In Editor");

            /* Create a PathInfoParser. */
            //IPathInfoParser pathInfoParser = new SimplePathInfoParser("@");
            IPathInfoParser pathInfoParser = new GSimulationAutoMappingPathInfoParser();

            /* Create a BundleManager */
            IBundleManager manager = new SimulationBundleManager();

            /* Create a BundleResources */
            resources = new SimulationResources(pathInfoParser, manager);
        }
        else
#endif
        {
            BundleVersionStore.Snapshot version = (versionStore ?? BundleVersionStore.OpenDefault()).ReadActiveVersion();
            BundleManifest manifest;
            ILoaderBuilder builder;
            if (version != null)
            {
                manifest = version.Manifest;
                var location = new Uri(version.DirectoryPath + System.IO.Path.DirectorySeparatorChar);
                // A selected manifest and its bundles must come from the same directory.
                builder = new FileAsyncBundleLoaderBuilder(location);
            }
            else
            {
                string path = BundleUtil.GetStorableDirectory() + BundleSetting.ManifestFilename;
                if (!File.Exists(path)) path = BundleUtil.GetReadOnlyDirectory() + BundleSetting.ManifestFilename;
                manifest = new BundleManifestLoader().Load(path);
                builder = new GBundleBuilder(new Uri(BundleUtil.GetReadOnlyDirectory()), false, null);
            }

            //manifest.ActiveVariants = new string[] { "", "sd" };
            manifest.ActiveVariants = new string[] { "", "hd" };

            /* Create a PathInfoParser. */
            //IPathInfoParser pathInfoParser = new SimplePathInfoParser("@");
            IPathInfoParser pathInfoParser = new GMappingPathInfoParser(manifest);

            /* Create a BundleManager */
            IBundleManager manager = new BundleManager(manifest, builder);

            /* Create a BundleResources */
            resources = new BundleResources(pathInfoParser, manager);
        }
        GenerateAssetBundleMap();
        return resources;
    }

    public bool IsHighResourceLoaded() => Groups.Progress(Group).HighComplete;
    public bool IsAllResourceLoaded() => Groups.Progress(Group).Complete;

    public ResourceObject[] GetAssets<T>(Tag tag, string bundleName) =>
        Groups.FindBundle<T>(Group, tag, bundleName);

    public void GenerateAssetBundleMap() {
#if UNITY_EDITOR
        if (SimulationSetting.IsSimulationMode)
        {
            //GL - 编辑器版本不需要做这个优化。
        }
        else
#endif
        {
            AbstractResources aResources = this.resources as AbstractResources;
            if (aResources != null)
            {
                GMappingPathInfoParser pathParser = aResources.PathInfoParser as GMappingPathInfoParser;
                if (pathParser != null) {
                    foreach (BundleInfo bundleInfo in pathParser.BundleManifest.GetAll())
                    {
                        foreach (string assetName in bundleInfo.Assets) {
                            const string pattern = @"/Prefab/";     //GL - 只对Prefab目录下的资源做处理！！！
                            Match m = Regex.Match(assetName, pattern, RegexOptions.IgnoreCase);
                            if (m.Success) {
                                string finalAssetName = Loxodon.Framework.Bundles.Path.GetFileNameWithoutExtension(assetName);
                                assetBundleMap[finalAssetName] = bundleInfo.Name;
                                //Debug.LogWarning("--->Asset:" + finalAssetName + " | Bundle:" + bundleInfo.Name);
                            }
                        }
                    }
                }
            }
        }
    }

    public void ReorderDownloadListByAssetName(string assetName) {
        Debug.LogWarning("===>针对Asset排序:" + assetName);
        if (assetBundleMap.ContainsKey(assetName)) {
            string bundleName = assetBundleMap[assetName];
            ReorderDownloadListByBundleName(bundleName);
        }
    }

    public void ReorderDownloadListByBundleName(string bundleName) => Groups.Prioritize(Group, bundleName);
    public void DoLoading() => Groups.Resume(Group);
    public string GetKeyByGroupTag(string group, Tag tag) => group + "-" + tag;
    public bool Initialized() => true;
    [Obsolete("Snapshot only. Use FindAsset or AcquireAsset and register with SetObject.")]
    public Dictionary<string, ResourceObject> GetResourceTable(string group, Tag tag) => Groups.GetTable(group, tag);
    public void SetObject(string group, Tag tag, ResourceObject resourceObject) => Groups.Put(group, tag, resourceObject);
    public UnityEngine.Object FindAsset(Tag tag, string name) => Groups.FindAsset(Group, tag, name);
    [Obsolete("Use FindAsset for borrowed assets.")]
    public ResourceObject GetObject(Tag tag, string name) => Groups.Find(Group, tag, name);

    public IDisposable AcquireAsset(Tag tag, string name, Action<UnityEngine.Object> callback) =>
        Groups.AcquireAsset(Group, tag, name, callback);

    public void ListenObject(string name, Action<ResourceObject> callback)
    {
        if (callback != null) Groups.Listen(Group, Tag.UI, name, callback);
    }

    public IDisposable AcquireObject(Tag tag, string name, Action<ResourceObject> callback) =>
        Groups.Listen(Group, tag, name, callback, retain: true);

    public void OnObjectLoaded(string name, ResourceObject obj) => Groups.Publish(Group, Tag.UI, name, obj);
    public void Retain(Tag tag, string name) => Groups.Retain(Group, tag, name);
    public void DestroyObject(Tag tag, string name) => Groups.Release(Group, tag, name);
    public void ClearObjects(string group) => Groups.Clear(group);
    public void Reset() => Groups.Reset(Group);
    public void AddResourceItem(ResourceItem resourceItem) => Groups.Add(Group, resourceItem);
    public void ClearResources() => ClearObjects(Group);

    public void StartLoading(Action<Exception> onHighResourceLoaded, Action<Exception> onAllResourceLoaded)
    {
        this.onHighResourceLoaded = onHighResourceLoaded;
        this.onAllResourceLoaded = onAllResourceLoaded;
        // The legacy callbacks signal completion. The standalone API also exposes backend errors.
        Groups.Start(Group, _ => onHighResourceLoaded?.Invoke(null), _ => onAllResourceLoaded?.Invoke(null),
            (item, name, asset) =>
            {
                var notification = item.name == name ? item : new ResourceItem(name, item.tag, item.path, item.priority)
                {
                    prefab = asset, loading = true, onLoaded = item.onLoaded
                };
                onResourceLoaded?.Invoke(notification);
            }, replaceBatch: true);
    }

    public void LoadBundleAssetsAsync(string bundleName, string assetName, System.Action<UnityEngine.Object> onLoaded, System.Action onFinish, bool unload = true)
    {
        ReadBundleAssetsAsync(bundleName, assetName, onLoaded, _ => onFinish?.Invoke());
    }

    private void ReadBundleAssetsAsync(string bundleName, string assetName, Action<UnityEngine.Object> onLoaded,
        Action<bool> onFinish)
    {
        bool finished = false;
        void Complete(bool succeeded)
        {
            if (finished) return;
            finished = true;
            onFinish(succeeded);
        }

        Debug.Log("LoadBundleAssetsAsync bundleName: " + bundleName + ", asset:" + assetName);
        string[] assetList = null;
        IProgressResult<float, UnityEngine.Object[]> result = null;
#if UNITY_EDITOR
        if (SimulationSetting.IsSimulationMode)
        {
            if (assetName != null)
            {
                assetList = UnityEditor.AssetDatabase.GetAssetPathsFromAssetBundleAndAssetName(bundleName, assetName);
            }
            else {
                assetList = UnityEditor.AssetDatabase.GetAssetPathsFromAssetBundle(bundleName);
            }
            result = resources.LoadAssetsAsync<UnityEngine.Object>(assetList);
            result.Callbackable().OnProgressCallback(p =>
            {
                //Debug.LogFormat("Progress:{0}%", p * 100);
            });
            result.Callbackable().OnCallback((r) =>
            {
                bool succeeded = false;
                try
                {
                    if (r.Exception != null) {
                        throw r.Exception;
                    }

                    //Debug.LogWarningFormat("--->b-{0};a-{1}", bundleName, assetName);
                    foreach (UnityEngine.Object template in r.Result)
                    {
                        onLoaded?.Invoke(template);
                    }
                    succeeded = true;
                }
                catch (System.Exception e)
                {
                    Debug.LogErrorFormat("LoadBundleAssetsAsync bundleName: " + bundleName + ", asset:" + assetName
                        + ", Load failure.Error:{0}", e);
                }
                Complete(succeeded);
            });
        }
        else
#endif
        {
            IProgressResult<float, IBundle> bundleResult = resources.LoadBundle(bundleName);

            bundleResult.Callbackable().OnCallback((br) => {
                try
                {
                    // P1 修复：运行时分支此前缺少与编辑器分支对等的异常/空结果处理，且 onFinish 未判空——
                    // LoadFloatAssetAsync 传入 onFinish=null 时真机必抛 NullReferenceException。
                    if (br.Exception != null)
                    {
                        throw br.Exception;
                    }
                    if (br.Result == null)
                    {
                        throw new Exception("Load bundle failed, result is null: " + bundleName);
                    }

                    FixShaders(br);

                    if (assetName != null)
                    {
                        IProgressResult<float, UnityEngine.Object> assetResult = br.Result.LoadAssetAsync<UnityEngine.Object>(assetName);
                        assetResult.Callbackable().OnCallback((ar) => {
                            bool succeeded = false;
                            try
                            {
                                if (ar.Exception != null)
                                {
                                    throw ar.Exception;
                                }
                                if (onLoaded != null)
                                {
                                    onLoaded(ar.Result);
                                }
                                succeeded = ar.Result != null;
                            }
                            catch (System.Exception e)
                            {
                                Debug.LogErrorFormat("LoadBundleAssetsAsync bundleName: {0}, asset:{1}, load asset failure. Error:{2}", bundleName, assetName, e);
                            }
                            Complete(succeeded);
                        });
                    }
                    else
                    {
                        IProgressResult<float, UnityEngine.Object[]> assetResult = br.Result.LoadAllAssetsAsync<UnityEngine.Object>();
                        assetResult.Callbackable().OnCallback((ar) => {
                            bool succeeded = false;
                            try
                            {
                                if (ar.Exception != null)
                                {
                                    throw ar.Exception;
                                }
                                foreach (UnityEngine.Object prefab in ar.Result)
                                {
                                    if (onLoaded != null)
                                    {
                                        onLoaded(prefab);
                                    }
                                }
                                succeeded = true;
                            }
                            catch (System.Exception e)
                            {
                                Debug.LogErrorFormat("LoadBundleAssetsAsync bundleName: {0}, load all assets failure. Error:{1}", bundleName, e);
                            }
                            Complete(succeeded);
                        });
                    }
                }
                catch (System.Exception e)
                {
                    Debug.LogErrorFormat("LoadBundleAssetsAsync bundleName: {0}, asset:{1}, load bundle failure. Error:{2}", bundleName, assetName, e);
                    // 失败也要推进加载队列，避免 Whilst 管道因 onFinish 未触发而停滞。
                    Complete(false);
                }
            });
        }
    }

    //------------------------------------------------------ public ----------------------------------------------

    /**
     * 这个是用于加载基础（框架）资源的。
     * TODO: Async loading?
     */
    public UnityEngine.Object Load(string stage, Tag tag, string name, string path) {
        UnityEngine.Object obj = Resources.Load(path);
        if (obj == null) {
            throw new Exception(string.Format("Load Resource failed!-{0}-{1}", name, path));
        }
        SetObject(stage, tag, new ResourceObject(this.FrameworkBundleName, name, obj));
        return obj;
    }

    public void LoadFloatAssetAsync(string bundle, string asset, Action<UnityEngine.Object> callback, bool unLoad = true)
    {
        Debug.Assert(callback != null, "callback will not be null!");
        string bundleName = bundle.ToLower();
        LoadBundleAssetsAsync(bundleName, asset, (UnityEngine.Object prefab) => {
            //Debug.LogWarningFormat("F****>{0}-{1}", bundle, asset);
        //StartCoroutine(LoadObjectAsync(bundleName, asset, (UnityEngine.Object prefab) => {
            if (prefab == null)
            {
                //throw new Exception("Load bundle failed!-" + name);
                callback(null);
                return;
            }
            // 判断prefab是否为GameObject类型。
            if (prefab.GetType() == typeof(GameObject))
            {
                GameObject objectInstance = Instantiate(prefab) as GameObject;
                if (objectInstance == null)
                {
                    throw new Exception("Instantiate bundle failed!-" + name);
                }
                callback(objectInstance);
            }
            else
            {
                callback(prefab);
            }
        //}, unLoad));
        }, null, unLoad);
    }

    /**
    * 加载float(随时加载的)资源。
    * 这种资源每一个都独立打成bundle，所以bundle名和asset名保持相同。
    * 如果是GameObject类型的资源，就实例化，实例化之后就释放内存资源。
    */
    public void LoadFloatAssetAsync(string name, Action<UnityEngine.Object> callback,bool unLoad = true)
    {
        string bundleName = name.ToLower();
        LoadFloatAssetAsync(bundleName, name, callback, unLoad);
    }

    //public void LoadFloatAssetAsyncX(string bundle, string asset, LuaFunction callback)
    //{
    //    LoadFloatAssetAsync(bundle, asset, (UnityEngine.Object assetObject) => {
    //        callback.Call(assetObject);
    //    });
    //}

    /**
     * 参考接口：LoadFloatAssetAsync
     */
    //public void LoadFloatAssetAsyncX(string name, LuaFunction callback)
    //{
    //    string bundleName = name.ToLower();
    //    LoadFloatAssetAsync(bundleName, name, (UnityEngine.Object assetObject) => {
    //        callback.Call(assetObject);
    //    });
    //}

    /**
     * 此方法只是针对编辑器环境做的一种临时修复方案，确保shader不会出问题。
     */
    public void FixShaders(IProgressResult<float, IBundle> br)
    {
        if (Application.platform != RuntimePlatform.WindowsEditor && Application.platform != RuntimePlatform.OSXEditor)
        {
            return;
        }
        IProgressResult<float, UnityEngine.Material[]> matResult = br.Result.LoadAllAssetsAsync<UnityEngine.Material>();
        matResult.Callbackable().OnCallback((ar) => {
            foreach (Material material in ar.Result)
            {
                var shaderName = material.shader.name;
                //Debug.LogWarning("-->fix shader:" + shaderName);
                var newShader = Shader.Find(shaderName);
                if (newShader != null)
                {
                    material.shader = newShader;
                }
                else
                {
                    Debug.LogWarning("unable to refresh shader: " + shaderName + " in material " + material.name);
                }
            }
        });
    }
}
