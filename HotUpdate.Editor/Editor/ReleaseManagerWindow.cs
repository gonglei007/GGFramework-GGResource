using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace GGFramework.GGHotUpdate.Editor
{
    public sealed class ReleaseManagerWindow : EditorWindow
    {
        [SerializeField] private ReleaseProfile profile = new ReleaseProfile();
        [SerializeField] private string file;
        private Vector2 scroll;
        private ReleasePreview preview;
        private string error, published;
        private string origin = "", uploadStatus;
        private System.Diagnostics.Process upload;

        [MenuItem("GGFramework/Hot Update/Release Manager")]
        public static void Open() => GetWindow<ReleaseManagerWindow>("热更新发布");

        public static void OpenProfile(string path)
        {
            var window = GetWindow<ReleaseManagerWindow>("热更新发布");
            window.Run(() => window.LoadFile(path));
        }

        public void LoadFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            profile = ReleaseProfile.Load(path);
            file = path;
            preview = null;
            published = null;
        }

        private void StartUpload()
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
                uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length > 0)
                throw new ArgumentException("请使用 HTTPS 源站或本机 HTTP 测试地址，不要包含认证信息、参数或片段。");
            string script = EditorUtility.OpenFilePanel("选择可信 GGResource 仓库的 Tools/HotUpdate/publish.py", "", "py");
            if (string.IsNullOrEmpty(script)) return;
            if (Path.GetFileName(script) != "publish.py") throw new ArgumentException("Expected publish.py");
            if (!EditorUtility.DisplayDialog("切换普通发布入口", $"{profile.version} → {uri.AbsoluteUri}\n由以下脚本上传、回读并切换 current.json\n{script}\n签名环境请改用受保护发布流程。", "上传并切换", "取消")) return;
            string Quote(string s) => s.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0
                ? throw new InvalidDataException("Invalid argument") : "\"" + s + "\"";
            var arguments = new[] { script, Path.GetFullPath(profile.output), "release-sets", profile.version, uri.AbsoluteUri, "--apply" };
            var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Application.platform == RuntimePlatform.WindowsEditor ? "python.exe" : "python3",
                Arguments = string.Join(" ", arguments.Select(Quote)), UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            });
            upload = process;
            process.ErrorDataReceived += (_, line) => { if (line.Data != null) Debug.LogWarning(line.Data); };
            process.OutputDataReceived += (_, line) => { if (line.Data != null) Debug.Log(line.Data); };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            uploadStatus = $"正在上传 {profile.version} → {uri.AbsoluteUri}";
        }

        private void Update()
        {
            if (upload == null || !upload.HasExited) return;
            uploadStatus = upload.ExitCode == 0 ? "源站已切换，详见 Console" : "源站发布失败，请查看 Console";
            upload.Dispose();
            upload = null;
            Repaint();
        }

        private void Run(Action action)
        {
            error = null;
            try { action(); }
            catch (Exception e) when (!(e is ExitGUIException)) { error = e.Message; preview = null; }
        }

        private static string[] ListField(string label, string[] list)
        {
            string text = string.Join(", ", list ?? Array.Empty<string>());
            string edited = EditorGUILayout.DelayedTextField(label, text);
            return text == edited ? list : edited.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        }

        private void OnGUI()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                if (GUILayout.Button("打开 JSON", EditorStyles.toolbarButton))
                    Run(() => LoadFile(EditorUtility.OpenFilePanel("打开发布配置", "", "json")));
                if (GUILayout.Button("另存 JSON", EditorStyles.toolbarButton))
                    Run(() =>
                    {
                        string path = EditorUtility.SaveFilePanel("保存发布配置", "", "release-profile", "json");
                        if (!string.IsNullOrEmpty(path)) { profile.Save(path); file = path; }
                    });
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("生成下一版", EditorStyles.toolbarButton))
                    Run(() =>
                    {
                        profile.version = ReleasePublisher.NextVersion(profile);
                        foreach (var rule in profile.groups.Where(r => !r.reuse)) rule.version = profile.version;
                        preview = null;
                        published = null;
                        GUI.FocusControl(null);
                    });
            }
            if (error != null) EditorGUILayout.HelpBox(error, MessageType.Error);
            if (uploadStatus != null) EditorGUILayout.HelpBox(uploadStatus, MessageType.Info);
            if (upload != null) return;
            if (published != null)
            {
                EditorGUILayout.HelpBox("已发布到本地目录\n" + published, MessageType.Info);
                if (GUILayout.Button("查看版本集")) EditorUtility.RevealInFinder(published);
                origin = EditorGUILayout.TextField("普通源站（可选）", origin);
                if (GUILayout.Button("选择发布脚本并上传…")) Run(StartUpload);
                if (upload != null) return;
            }
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.LabelField(string.IsNullOrEmpty(file) ? "新建配置" : file, EditorStyles.miniLabel);
            EditorGUI.BeginChangeCheck();
            var modes = new[] { "", "None", "ToLua", "HybridCLR" };
            var choice = System.Array.IndexOf(modes, profile.runtime ?? "");
            var index = EditorGUILayout.Popup("代码运行时", choice < 0 ? 4 : choice,
                new[] { "兼容旧配置", "纯资源", "ToLua", "HybridCLR", "自定义" });
            if (index == 4) profile.runtime = EditorGUILayout.TextField("适配器 ID", choice < 0 ? profile.runtime : "Custom");
            else profile.runtime = modes[index];
            if (index == 0) profile.host = profile.activation = "";
            else
            {
                profile.host = EditorGUILayout.TextField("主包兼容 ID", profile.host);
                if (!System.Enum.TryParse(profile.activation, out ActivationMode mode) ||
                    (index == 3 && mode == ActivationMode.Immediate))
                    mode = index == 3 ? ActivationMode.NextLaunch : ActivationMode.Immediate;
                profile.activation = EditorGUILayout.EnumPopup("整套激活策略", mode).ToString();
                if (index == 3)
                {
                    EditorGUILayout.HelpBox("主包使用 IL2CPP。按目标平台编译后将 DLL 作为 code/*.dll.bytes 发布。", MessageType.Info);
                    using (new EditorGUI.DisabledScope(!System.AppDomain.CurrentDomain.GetAssemblies()
                        .Any(asm => asm.GetName().Name == "HybridCLR.Editor")))
                    {
                        if (GUILayout.Button("生成 HybridCLR 桥接与 AOT 文件"))
                            EditorApplication.ExecuteMenuItem("HybridCLR/Generate/All");
                    }
                }
            }
            profile.output = EditorGUILayout.TextField("输出目录（工程相对）", profile.output);
            profile.version = EditorGUILayout.TextField("版本集", profile.version);
            EditorGUILayout.HelpBox("路径使用 /。多项用英文逗号分隔，**/ 匹配任意层目录。排除规则优先，自动忽略 .meta。", MessageType.None);
            int remove = -1;
            for (int i = 0; i < profile.groups.Length; i++)
            {
                var group = profile.groups[i];
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        group.group = EditorGUILayout.TextField("资源组", group.group);
                        if (GUILayout.Button("移除", GUILayout.Width(52))) remove = i;
                    }
                    group.version = EditorGUILayout.TextField("组版本", group.version);
                    group.reuse = EditorGUILayout.Toggle("复用已发布快照", group.reuse);
                    if (group.reuse) continue;
                    group.source = EditorGUILayout.TextField("源目录（工程相对）", group.source);
                    group.include = ListField("包含", group.include);
                    group.exclude = ListField("排除", group.exclude);
                    group.clients = ListField("兼容客户端", group.clients);
                    group.zip = EditorGUILayout.Toggle("另打全量 ZIP", group.zip);
                }
            }
            if (remove >= 0) profile.groups = profile.groups.Where((_, i) => i != remove).ToArray();
            bool add = GUILayout.Button("+ 添加资源组");
            if (add) profile.groups = profile.groups.Concat(new[] { new ReleaseGroupRule() }).ToArray();
            if (EditorGUI.EndChangeCheck() || remove >= 0 || add) { preview = null; published = null; error = null; }
            if (preview != null)
            {
                EditorGUILayout.LabelField("预计散文件下载（按内容去重）", EditorUtility.FormatBytes(preview.DownloadBytes));
                foreach (string name in preview.RemovedGroups)
                    EditorGUILayout.HelpBox("整组移除  " + name, MessageType.Warning);
                foreach (var row in preview.Groups)
                {
                    EditorGUILayout.LabelField($"{row.Name}   {row.From ?? "新组"} → {row.To}    {(row.Reuse ? "复用" : "构建")}", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField($"新增 {row.Added.Length}   修改 {row.Changed.Length}   删除 {row.Removed.Length}");
                    foreach (var name in row.Added) EditorGUILayout.LabelField("+   " + name);
                    foreach (var name in row.Changed) EditorGUILayout.LabelField("~   " + name);
                    foreach (var name in row.Removed) EditorGUILayout.LabelField("−   " + name);
                }
            }
            EditorGUILayout.EndScrollView();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("预览差异", GUILayout.Height(30)))
                    Run(() => { published = null; preview = ReleasePublisher.Preview(profile); });
                using (new EditorGUI.DisabledScope(preview == null))
                    if (GUILayout.Button("发布到本地目录", GUILayout.Height(30)) &&
                        EditorUtility.DisplayDialog("确认发布版本集", $"{profile.output} / {profile.version}\n切换本地 release-sets/current.json，不上传源站。", "发布", "取消"))
                        Run(() => { published = ReleasePublisher.PublishProfile(profile, preview); preview = null; });
            }
        }
    }
}
