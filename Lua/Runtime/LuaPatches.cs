using System;
using System.Collections.Generic;

namespace GGFramework.GGLua
{
    // The host owns its VM. Bind a fresh registry to each VM or installed release.
    public interface ILuaRuntime
    {
        void Load(string relativePath);
        bool HasFunction(string qualifiedName);
        object[] Call(string qualifiedName, object[] arguments);
    }

    public sealed class LuaPatches
    {
        private readonly ILuaRuntime runtime;
        private readonly Dictionary<string, string> scripts = new Dictionary<string, string>();
        private readonly HashSet<string> loaded = new HashSet<string>();

        public LuaPatches(ILuaRuntime runtime) =>
            this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));

        public void AddHotfixLuaFile(string className, string path)
        {
            if (string.IsNullOrWhiteSpace(className) || string.IsNullOrWhiteSpace(path) ||
                path.IndexOfAny(new[] { '\\', ':', '\0' }) >= 0 ||
                Array.Exists(path.Split('/'), s => s.Length == 0 || s.EndsWith(".", StringComparison.Ordinal) || s.Trim() != s))
                throw new ArgumentException("Expected class name and relative Lua file");
            if (scripts.TryGetValue(className, out var old) && old != path)
                throw new InvalidOperationException("Conflicting patch for " + className);
            scripts[className] = path;
        }

        public bool HasPatch(string className, string method)
        {
            if (!scripts.TryGetValue(className, out var path)) return false;
            if (!loaded.Contains(path))
            {
                runtime.Load(path);
                loaded.Add(path);
            }
            return runtime.HasFunction(className + "_HF." + method);
        }

        public object CallPatch(string className, string method, params object[] args)
        {
            if (!HasPatch(className, method)) return null;
            var results = runtime.Call(className + "_HF." + method, args);
            return results != null && results.Length != 0 ? results[0] : null;
        }
    }

    // Load all required functions before switching owners. An invalid script never replaces a live VM.
    public sealed class LuaPatchSession<T> : IDisposable where T : class, ILuaRuntime, IDisposable
    {
        private T current;
        public LuaPatches Active { get; private set; }

        public void Activate(Func<T> create, Action<LuaPatches> registerAndCheck)
        {
            T next = create() ?? throw new InvalidOperationException("Missing Lua VM");
            if (ReferenceEquals(current, next)) throw new InvalidOperationException("Expected a fresh VM");
            LuaPatches patches;
            try
            {
                patches = new LuaPatches(next);
                registerAndCheck(patches);
            }
            catch { next.Dispose(); throw; }
            var previous = current;
            current = next;
            Active = patches;
            previous?.Dispose();
        }

        public void Dispose()
        {
            var previous = current;
            current = null;
            Active = null;
            previous?.Dispose();
        }
    }
}
