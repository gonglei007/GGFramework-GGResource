using System;
using System.IO;
using System.Linq;

namespace GGFramework.GGHotUpdate
{
    public enum ActivationMode { Immediate, NextLaunch, RestartRequired }

    // Adapter settings are pinned by the host. The signed descriptor can never choose
    // a CLR type, assembly path or a weaker activation policy on its own.
    public abstract class RuntimeBinding
    {
        internal static readonly string Launch = Guid.NewGuid().ToString("N");
        public virtual bool RequiresRestart => false;
        public string Runtime { get; }
        public string Host { get; }
        public ActivationMode Mode { get; }
        protected RuntimeBinding(string runtime, string host, ActivationMode mode)
        {
            Validate(runtime, host, mode.ToString());
            Runtime = runtime;
            Host = host;
            Mode = mode;
        }

        public static void Validate(string runtime, string host, string activation)
        {
            if (string.IsNullOrEmpty(runtime) && string.IsNullOrEmpty(host) && string.IsNullOrEmpty(activation)) return;
            if (string.IsNullOrEmpty(runtime) || string.IsNullOrEmpty(host))
                throw new InvalidDataException("Both runtime and host are required");
            ReleaseSet.Identifier(runtime);
            ReleaseSet.Identifier(host);
            if (!Enum.GetNames(typeof(ActivationMode)).Contains(activation) ||
                (runtime == "HybridCLR" && activation == "Immediate"))
                throw new InvalidDataException("Unsupported activation policy");
        }

        // Components cannot contain ':'. Keep the journal, selector and cached grants in one trust domain.
        public string Scope => Runtime + ":" + Host + ":" + Mode;

        internal bool Matches(ReleaseSet set) => set.runtime == Runtime && set.host == Host &&
            set.activation == Mode.ToString();

        // Inspect bytes only. This may run while a different version is serving traffic.
        public abstract void Preflight(ReleaseView files);
    }

    public abstract class CodeAdapter<T> : RuntimeBinding where T : class, IDisposable
    {
        protected CodeAdapter(string runtime, string host, ActivationMode mode) : base(runtime, host, mode) { }
        // Ownership passes to the host's isolated candidate. Only called from prepare.
        public abstract T Open(ReleaseView files);
    }

    public sealed class ResourcesOnly : RuntimeBinding
    {
        public ResourcesOnly(string host, ActivationMode mode = ActivationMode.Immediate)
            : base("None", host, mode) { }
        public override void Preflight(ReleaseView files) { }
    }
}
