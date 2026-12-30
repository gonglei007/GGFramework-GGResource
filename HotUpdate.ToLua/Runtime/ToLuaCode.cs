using System;
using System.IO;
using GGFramework.GGLua;

namespace GGFramework.GGHotUpdate
{
    // Binding-specific VM creation and budgets are supplied by the player.
    public sealed class ToLuaCode<T> : CodeAdapter<LuaPatchSession<T>> where T : class, ILuaRuntime, IDisposable
    {
        private readonly Func<string, T> create;
        private readonly Action<LuaPatches> probe;
        private readonly string group;
        public ToLuaCode(string host, Func<string, T> create, Action<LuaPatches> registerAndProbe,
            string group = "asset", ActivationMode mode = ActivationMode.Immediate) : base("ToLua", host, mode)
        {
            this.create = create ?? throw new ArgumentNullException(nameof(create));
            probe = registerAndProbe ?? throw new ArgumentNullException(nameof(registerAndProbe));
            this.group = ReleaseSet.Identifier(group);
        }
        public override void Preflight(ReleaseView files)
        {
            if (!Directory.Exists(files.DirectoryFor(group))) throw new InvalidDataException("Missing Lua group");
        }
        public override LuaPatchSession<T> Open(ReleaseView files)
        {
            Preflight(files);
            var session = new LuaPatchSession<T>();
            session.Activate(() => create(files.DirectoryFor(group)), probe);
            return session;
        }
    }
}
