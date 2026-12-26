using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Loxodon.Framework.Bundles;
using Loxodon.Framework.Contexts;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace GGFramework.GGResource.Tests
{
    /// <summary>
    /// ResourceSystem 的最小 EditMode 测试。
    /// 覆盖缓存、资源持有和实际 AssetBundle 加载。
    /// </summary>
    public class ResourceSystemTests
    {
        private GameObject hostGo;
        private ResourceSystem sys;
        private readonly List<Object> createdAssets = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            hostGo = new GameObject("ResourceSystemTestHost");
            sys = hostGo.AddComponent<ResourceSystem>();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (Object a in createdAssets)
            {
                if (a != null)
                {
                    Object.DestroyImmediate(a);
                }
            }
            createdAssets.Clear();

            if (hostGo != null)
            {
                Object.DestroyImmediate(hostGo);
            }

            // Singleton.OnDestroy 会把全局退出标记置 true，复位以免污染后续用例。
            SingletonLifetime.IsQuitting = false;
            sys = null;
        }

        private Texture2D NewTexture()
        {
            Texture2D t = new Texture2D(1, 1);
            createdAssets.Add(t);
            return t;
        }

        private GameObject NewGameObject()
        {
            GameObject g = new GameObject("asset");
            createdAssets.Add(g);
            return g;
        }

        [Test]
        public void GetKeyByGroupTag_FormatsGroupDashTag()
        {
            Assert.AreEqual("lobby-UI", sys.GetKeyByGroupTag("lobby", ResourceSystem.Tag.UI));
            Assert.AreEqual("all-Model", sys.GetKeyByGroupTag("all", ResourceSystem.Tag.Model));
        }

        [Test]
        public void GetResourceTable_ReturnsIsolatedCompatibilitySnapshots()
        {
            Dictionary<string, ResourceObject> t1 = sys.GetResourceTable("all", ResourceSystem.Tag.UI);
            Dictionary<string, ResourceObject> t2 = sys.GetResourceTable("all", ResourceSystem.Tag.UI);
            Dictionary<string, ResourceObject> t3 = sys.GetResourceTable("all", ResourceSystem.Tag.Model);

            Assert.IsNotNull(t1);
            Assert.AreNotSame(t1, t2);
            t1.Add("outside", null);
            Assert.IsFalse(t2.ContainsKey("outside"));
            Assert.IsFalse(sys.GetResourceTable("all", ResourceSystem.Tag.UI).ContainsKey("outside"));
            Assert.AreNotSame(t1, t3, "不同 tag 应是不同的表");
        }

        [Test]
        public void SetObject_GetObject_Roundtrip()
        {
            ResourceObject ro = new ResourceObject("bundle1", "hero", NewTexture());
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, ro);

            ResourceObject got = sys.GetObject(ResourceSystem.Tag.UI, "hero");
            Assert.IsNotNull(got);
            Assert.AreSame(ro, got);
        }

        [Test]
        public void SetObject_Null_IsIgnored()
        {
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, null);
            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "hero"));
        }

        [Test]
        public void GetObject_Unknown_ReturnsNull()
        {
            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "missing"));
        }

        [Test]
        public void ListenObject_WhenAlreadyLoaded_InvokesImmediately()
        {
            ResourceObject ro = new ResourceObject("b", "panel", NewTexture());
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, ro);

            ResourceObject received = null;
            sys.ListenObject("panel", o => received = o);

            Assert.AreSame(ro, received, "已加载时监听应立即回调");
        }

        [Test]
        public void ListenObject_WhenNotLoaded_DefersUntilSetObject()
        {
            ResourceObject received = null;
            sys.ListenObject("deferred", o => received = o);
            Assert.IsNull(received, "未加载时不应立即回调");

            ResourceObject ro = new ResourceObject("b", "deferred", NewTexture());
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, ro);

            Assert.AreSame(ro, received, "加载完成后应触发挂起的监听");
        }

        [Test]
        public void ListenObject_DeliversOnceToEachWaitingPage()
        {
            var calls = new List<string>();
            sys.ListenObject("atlas", _ => calls.Add("first"));
            sys.ListenObject("atlas", _ => calls.Add("second"));
            var atlas = new ResourceObject("shared", "atlas", NewTexture());

            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, atlas);
            sys.OnObjectLoaded("atlas", atlas);

            CollectionAssert.AreEqual(new[] { "first", "second" }, calls);
        }

        [Test]
        public void AcquireObject_KeepsSharedAtlasAliveUntilTheLastPageCloses()
        {
            var atlas = new ResourceObject("shared", "atlas", NewTexture());
            ResourceObject secondPageAtlas = null;
            IDisposable firstPage = null;
            firstPage = sys.AcquireObject(ResourceSystem.Tag.UI, "atlas", _ => firstPage.Dispose());
            using var secondPage = sys.AcquireObject(ResourceSystem.Tag.UI, "atlas", resource => secondPageAtlas = resource);

            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, atlas);

            Assert.AreSame(atlas, secondPageAtlas);
            Assert.AreEqual(1, atlas.refCount);
            sys.DestroyObject(ResourceSystem.Tag.UI, "atlas");
            Assert.IsTrue(atlas.assetObject != null, "Legacy release must not consume another page's handle.");
            secondPage.Dispose();
            Assert.IsTrue(atlas.assetObject == null);
            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "atlas"));
        }

        [Test]
        public void AcquireObject_CancelsPendingPageAndDoesNotReleaseReplacement()
        {
            const string group = "ui-room";
            var oldAtlas = new ResourceObject("shared", "atlas", NewTexture());
            var newAtlas = new ResourceObject("shared", "atlas", NewTexture());
            var calls = new List<ResourceObject>();
            var cancelled = sys.AcquireObject(ResourceSystem.Tag.UI, "atlas", calls.Add);
            cancelled.Dispose();
            using var oldPage = sys.AcquireObject(ResourceSystem.Tag.UI, "atlas", calls.Add);
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, oldAtlas);

            sys.ClearObjects(group);
            Assert.IsTrue(oldAtlas.assetObject != null, "Clearing another group must leave this one live.");
            sys.ClearResources();
            using var newPage = sys.AcquireObject(ResourceSystem.Tag.UI, "atlas", calls.Add);
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, newAtlas);
            oldPage.Dispose();

            CollectionAssert.AreEqual(new[] { oldAtlas, newAtlas }, calls);
            Assert.AreEqual(1, newAtlas.refCount);
            Assert.AreSame(newAtlas, sys.GetObject(ResourceSystem.Tag.UI, "atlas"));
            Assert.IsTrue(newAtlas.assetObject != null);
        }

        [Test]
        public void AcquireObject_SurvivesReplacementAndReleaseFromAnotherGroup()
        {
            var original = NewTexture();
            var replacement = NewTexture();
            sys.Group = "lobby";
            sys.SetObject("lobby", ResourceSystem.Tag.UI, new ResourceObject("shared", "atlas", original));
            sys.SetObject("room", ResourceSystem.Tag.UI, new ResourceObject("shared", "atlas", original));
            using var page = sys.AcquireObject(ResourceSystem.Tag.UI, "atlas", _ => { });

            sys.SetObject("lobby", ResourceSystem.Tag.UI, new ResourceObject("shared", "atlas", replacement));
            sys.ClearObjects("room");
            Assert.IsTrue(original != null, "The old page still has a live handle.");
            page.Dispose();
            Assert.IsTrue(original == null);
            Assert.IsTrue(replacement != null);
            sys.ClearObjects("lobby");
        }

        [Test]
        public void ClearResources_DropsOldWaitersWithoutDroppingNewWaiters()
        {
            int oldCalls = 0;
            int newCalls = 0;
            using var oldPage = sys.AcquireObject(ResourceSystem.Tag.UI, "atlas", _ => oldCalls++);
            sys.ClearResources();
            using var newPage = sys.AcquireObject(ResourceSystem.Tag.UI, "atlas", _ => newCalls++);

            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, new ResourceObject("shared", "atlas", NewTexture()));

            Assert.AreEqual(0, oldCalls);
            Assert.AreEqual(1, newCalls);
        }

        [UnityTest]
        public IEnumerator NamedLoadsAndReloadUseRecoveredRealAssetBundle()
        {
            const string bundle = "resource-lifetime";
            string fixture = "GGResourceTest_" + Guid.NewGuid().ToString("N");
            string fixtureAssets = "Assets/" + fixture;
            string output = System.IO.Path.GetFullPath("Library/" + fixture);
            Directory.CreateDirectory(output);
            bool restoreSimulation = SimulationSetting.IsSimulationMode;
            if (restoreSimulation) SimulationSetting.IsSimulationMode = false;
            bool previousOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var previousOptions = EditorSettings.enterPlayModeOptions;
            try
            {
                Assert.IsNotEmpty(AssetDatabase.CreateFolder("Assets", fixture));
                string[] assetPaths = { fixtureAssets + "/first.txt", fixtureAssets + "/second.txt",
                    fixtureAssets + "/third.txt" };
                foreach (string path in assetPaths)
                {
                    File.WriteAllText(path, path);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                }
                var build = new AssetBundleBuild { assetBundleName = bundle, assetNames = assetPaths };
                var built = BuildPipeline.BuildAssetBundles(output, new[] { build },
                    BuildAssetBundleOptions.UncompressedAssetBundle, EditorUserBuildSettings.activeBuildTarget);
                Assert.IsNotNull(built);
                var info = new BundleInfo(bundle, "", built.GetAssetBundleHash(bundle), 0,
                    new FileInfo(System.IO.Path.Combine(output, bundle)).Length, bundle, assetPaths);
                var store = new BundleVersionStore(System.IO.Path.Combine(output, "version-store"));
                string bundlePath = System.IO.Path.Combine(output, bundle);
                var previous = InstallFixtureBundle(store, info, bundlePath, "v1");
                var current = InstallFixtureBundle(store, info, bundlePath, "v2");
                File.Delete(System.IO.Path.Combine(current.DirectoryPath, bundle));
                Assert.That(store.ReadActiveVersion().DirectoryPath, Is.EqualTo(previous.DirectoryPath));
                // Loxodon drives the real AssetBundle requests with runtime coroutines.
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload;
                yield return new EnterPlayMode(false);
                sys.Init("test", store);
                try
                {
                    yield return LoadBatch(bundle, "first", "second");
                    ResourceObject first = sys.GetObject(ResourceSystem.Tag.UI, "first");
                    Assert.That(first?.assetObject, Is.Not.Null);
                    Assert.That(sys.GetObject(ResourceSystem.Tag.UI, "second")?.assetObject, Is.Not.Null);
                    Assert.That(sys.GetAssets<TextAsset>(ResourceSystem.Tag.UI, bundle), Has.Length.EqualTo(2));

                    yield return LoadBatch(bundle, (string)null);
                    Assert.That(sys.GetAssets<TextAsset>(ResourceSystem.Tag.UI, bundle), Has.Length.EqualTo(3));

                    sys.ClearResources();
                    Assert.That(sys.GetAssets<TextAsset>(ResourceSystem.Tag.UI, bundle), Is.Null);
                    yield return LoadBatch(bundle, "first", "second");
                    Assert.That(sys.GetAssets<TextAsset>(ResourceSystem.Tag.UI, bundle), Has.Length.EqualTo(2));
                    Assert.That(sys.GetObject(ResourceSystem.Tag.UI, "first"), Is.Not.SameAs(first));
                    Assert.That(sys.GetObject(ResourceSystem.Tag.UI, "first")?.assetObject, Is.Not.Null);

                    // Switch group while two real AssetBundle requests are pending.
                    sys.Group = "lobby";
                    sys.AddResourceItem(new ResourceItem("first", ResourceSystem.Tag.UI, bundle, 0));
                    bool lobbyDone = false;
                    sys.StartLoading(null, _ => lobbyDone = true);
                    sys.Group = "room";
                    sys.AddResourceItem(new ResourceItem("first", ResourceSystem.Tag.UI, bundle, 0));
                    sys.AddResourceItem(new ResourceItem("third", ResourceSystem.Tag.UI, bundle, 0));
                    bool roomDone = false;
                    sys.StartLoading(null, _ => roomDone = true);
                    float deadline = Time.realtimeSinceStartup + 10f;
                    while ((!lobbyDone || !roomDone) && Time.realtimeSinceStartup < deadline) yield return null;
                    Assert.That(lobbyDone && roomDone, Is.True);
                    Assert.That(sys.LoadNumber, Is.EqualTo(2));
                    var roomFirst = sys.GetObject(ResourceSystem.Tag.UI, "first");
                    Assert.That(roomFirst?.assetObject, Is.Not.Null);
                    sys.Group = "lobby";
                    Assert.That(sys.LoadNumber, Is.EqualTo(1));
                    Assert.That(sys.GetObject(ResourceSystem.Tag.UI, "first"), Is.Not.SameAs(roomFirst));
                    Assert.That(sys.GetObject(ResourceSystem.Tag.UI, "third"), Is.Null);
                    sys.ClearResources();
                    sys.Group = "room";
                    Assert.That(sys.GetObject(ResourceSystem.Tag.UI, "first"), Is.SameAs(roomFirst));
                    Assert.That(roomFirst.assetObject != null, Is.True);
                }
                finally
                {
                    sys.ClearObjects("lobby");
                    sys.ClearObjects("room");
                    sys.ClearObjects(ResourceSystem.DefaultGroup);
                    Context.GetApplicationContext().GetContainer().Unregister<IResources>();
                }
                yield return new ExitPlayMode();
            }
            finally
            {
                EditorSettings.enterPlayModeOptions = previousOptions;
                EditorSettings.enterPlayModeOptionsEnabled = previousOptionsEnabled;
                if (restoreSimulation) SimulationSetting.IsSimulationMode = true;
                AssetDatabase.DeleteAsset(fixtureAssets);
                Directory.Delete(output, true);
            }
        }

        private static BundleVersionStore.Snapshot InstallFixtureBundle(BundleVersionStore store, BundleInfo info,
            string sourceBundle, string version)
        {
            string staging = store.CreateStagingDirectory();
            string bundle = System.IO.Path.Combine(staging, info.Filename);
            string manifest = System.IO.Path.Combine(staging, BundleSetting.ManifestFilename);
            File.Copy(sourceBundle, bundle);
            File.WriteAllText(manifest, new BundleManifest(new List<BundleInfo> { info }, version).ToJson());
            return store.Activate(staging, new Dictionary<string, string>
            {
                [info.Filename] = BundleVersionStoreTests.FileSha256(bundle),
                [BundleSetting.ManifestFilename] = BundleVersionStoreTests.FileSha256(manifest)
            });
        }

        private IEnumerator LoadBatch(string bundle, params string[] names)
        {
            sys.Reset();
            foreach (string name in names)
            {
                sys.AddResourceItem(new ResourceItem(name, ResourceSystem.Tag.UI, bundle, 0));
            }
            bool completed = false;
            sys.StartLoading(null, _ => completed = true);
            double deadline = EditorApplication.timeSinceStartup + 15;
            while (!completed && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsTrue(completed, "The resource loading batch must complete.");
        }

        [Test]
        public void GetAssets_UnknownBundle_ReturnsNull()
        {
            Assert.IsNull(sys.GetAssets<Texture2D>(ResourceSystem.Tag.Model, "no-such-bundle"));
        }

        [Test]
        public void GetAssets_FiltersByAssetType()
        {
            sys.SetObject(sys.Group, ResourceSystem.Tag.Model, new ResourceObject("mixed", "tex1", NewTexture()));
            sys.SetObject(sys.Group, ResourceSystem.Tag.Model, new ResourceObject("mixed", "go1", NewGameObject()));
            sys.SetObject(sys.Group, ResourceSystem.Tag.Model, new ResourceObject("mixed", "tex2", NewTexture()));
            sys.SetObject(sys.Group, ResourceSystem.Tag.Model, new ResourceObject("other", "tex3", NewTexture()));

            // 锁定 P0 修复：按 `is T` 精确过滤，而非强制转换。
            ResourceObject[] textures = sys.GetAssets<Texture2D>(ResourceSystem.Tag.Model, "mixed");
            Assert.IsNotNull(textures);
            Assert.AreEqual(2, textures.Length, "应只返回 Texture2D 类型的资源");
            foreach (ResourceObject r in textures)
            {
                Assert.IsInstanceOf<Texture2D>(r.assetObject);
            }

            ResourceObject[] gameObjects = sys.GetAssets<GameObject>(ResourceSystem.Tag.Model, "mixed");
            Assert.IsNotNull(gameObjects);
            Assert.AreEqual(1, gameObjects.Length, "应只返回 GameObject 类型的资源");
            Assert.IsInstanceOf<GameObject>(gameObjects[0].assetObject);
        }

        [Test]
        public void DestroyObject_Unretained_RemovesAndDestroys()
        {
            Texture2D tex = NewTexture();
            ResourceObject ro = new ResourceObject("b", "hero", tex);
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, ro);

            sys.DestroyObject(ResourceSystem.Tag.UI, "hero");

            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "hero"), "未 Retain 时单次释放即应移除");
            Assert.IsTrue(ro.assetObject == null, "共享 asset 应被销毁");
        }

        [Test]
        public void DestroyObject_Retained_NotDestroyedUntilAllReleased()
        {
            Texture2D tex = NewTexture();
            ResourceObject ro = new ResourceObject("b", "hero", tex);
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, ro);

            sys.Retain(ResourceSystem.Tag.UI, "hero");
            sys.Retain(ResourceSystem.Tag.UI, "hero");
            Assert.AreEqual(2, ro.refCount);

            sys.DestroyObject(ResourceSystem.Tag.UI, "hero");
            Assert.IsNotNull(sys.GetObject(ResourceSystem.Tag.UI, "hero"), "仍有引用时不应移除");
            Assert.IsFalse(ro.assetObject == null, "仍有引用时 asset 不应被销毁");
            Assert.AreEqual(1, ro.refCount);

            sys.DestroyObject(ResourceSystem.Tag.UI, "hero");
            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "hero"), "引用归零后应移除");
            Assert.IsTrue(ro.assetObject == null, "引用归零后 asset 应被销毁");
        }

        [Test]
        public void Retain_Unknown_NoThrow()
        {
            Assert.DoesNotThrow(() => sys.Retain(ResourceSystem.Tag.UI, "missing"));
        }

        [Test]
        public void ClearObjects_DestroysGroupAssetsAndEmptiesTable()
        {
            Texture2D tex1 = NewTexture();
            Texture2D tex2 = NewTexture();
            ResourceObject ro1 = new ResourceObject("b", "a", tex1);
            ResourceObject ro2 = new ResourceObject("b", "c", tex2);
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, ro1);
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, ro2);

            sys.ClearObjects(sys.Group);

            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "a"));
            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "c"));
            Assert.IsTrue(ro1.assetObject == null, "组内 asset 应被销毁");
            Assert.IsTrue(ro2.assetObject == null, "组内 asset 应被销毁");
        }

        [Test]
        public void ClearObjects_MultiKeySnapshot_NoIterationException()
        {
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, new ResourceObject("b", "ui1", NewTexture()));
            sys.SetObject(sys.Group, ResourceSystem.Tag.Model, new ResourceObject("b", "m1", NewTexture()));
            sys.SetObject(sys.Group, ResourceSystem.Tag.VFX, new ResourceObject("b", "v1", NewTexture()));

            // 多个 group-tag 键存在时，ClearObjects 不应抛 InvalidOperationException（快照修复）。
            Assert.DoesNotThrow(() => sys.ClearObjects(sys.Group));
            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "ui1"));
            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.Model, "m1"));
        }

        [Test]
        public void ClearResources_ClearsCurrentGroup()
        {
            Texture2D tex = NewTexture();
            ResourceObject ro = new ResourceObject("b", "res", tex);
            sys.SetObject(sys.Group, ResourceSystem.Tag.UI, ro);

            sys.ClearResources();

            Assert.IsNull(sys.GetObject(ResourceSystem.Tag.UI, "res"));
            Assert.IsTrue(ro.assetObject == null);
        }
    }
}
