// Process-level checks for the real selector and candidate store. Built in a temp directory
// by test_recovery.py. The Unity Demo separately exercises JsonUtility, Bundle and Lua.
using GGFramework.GGHotUpdate;

string root = args[0], phase = args[1];
if (phase.StartsWith("benchmark-"))
{
    await PollProbe.Manager(root, phase, int.Parse(args[2]));
    return;
}
if (phase.StartsWith("manager-"))
{
    if (phase.StartsWith("manager-readiness-"))
        await ReadinessProbe.Run(root, phase.Substring("manager-readiness-".Length));
    else
        await CandidateProbe.Run(root, phase);
    return;
}
var store = new ReleaseSetStore(root, "1.2.3", new[] { "table" });
using var lease = store.Acquire();
if (phase == "measure")
{
    PollProbe.Run(store, int.Parse(args[2]), long.Parse(args[3]), int.Parse(args[4]));
    return;
}

if (phase.StartsWith("protected-"))
{
    var policy = UnityEngine.JsonUtility.FromJson<ReleaseProtection>(File.ReadAllText(Path.Combine(root, "keys.json")));
    var safety = new ReleaseSafety(root, policy, (stage, version, reason) => Console.WriteLine(stage + " " + version));
    var grant = safety.Accept(File.ReadAllText(Path.Combine(root, "signed.json")), out bool eligible);
    if (!eligible || grant.version != "s1" || !safety.Blocked("old")) throw new Exception("Unexpected signed grant");
    if (phase == "protected-recover")
    {
        if (!safety.Blocked("s1")) throw new Exception("Failed startup was not quarantined");
        return;
    }
    safety.Begin(grant.version);
    if (phase == "protected-confirm")
    {
        safety.Finish(grant.version, true);
        if (!safety.Healthy(grant.version)) throw new Exception("Confirmation missing");
        return;
    }
    Environment.Exit(77);
}

if (phase == "recover")
{
    store.RecoverPending(null, default);
    foreach (bool backup in new[] { false, true })
    {
        var record = store.Read(backup);
        if (record == null) continue;
        store.Verify(record.active, default);
        if (record.previous != null) store.Verify(record.previous, default);
    }
    return;
}

var next = new ReleasePointer { id = args[2] };
store.Begin(next);
string group = Path.Combine(store.PathFor(next), "table");
Directory.CreateDirectory(group);
string path = Path.Combine(group, "data");
File.WriteAllText(path, "abc");
if (phase == "copy") Environment.Exit(77);

var info = new ReleaseInfo { group = "table", version = next.id,
    manifestSha256 = new string('a', 64), enableClientVersions = new[] { "1.*.*" } };
var file = new ContentFile { path = "data", length = 3, hash = ContentFile.Digest(path) };
store.Save(next, new ReleaseCatalog
{
    release = new ReleaseSet { version = next.id, groups = new[] { info } },
    contents = new[] { new Installation { version = next.id, files = new[] { file } } }
});
var pointers = new ReleaseSelection { active = next, previous = store.Read(false)?.active };
string temp = store.PrepareSelection(pointers);
if (phase == "prepared") Environment.Exit(77);
store.Select(temp);
if (phase == "committed") Environment.Exit(77);
if (store.Mirror(pointers) is Exception error) throw error;
// Leave the ownership and pending markers to simulate interruption before prune.
if (phase == "mirrored") Environment.Exit(77);

namespace UnityEngine
{
    internal static class JsonUtility
    {
        static readonly System.Text.Json.JsonSerializerOptions Options = new() { IncludeFields = true };
        public static T FromJson<T>(string text) => System.Text.Json.JsonSerializer.Deserialize<T>(text, Options);
        public static string ToJson(object value) => System.Text.Json.JsonSerializer.Serialize(value, Options);
    }
}
