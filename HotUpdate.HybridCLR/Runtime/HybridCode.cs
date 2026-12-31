using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HybridCLR;

namespace GGFramework.GGHotUpdate
{
    // The host owns the whitelist, dependency order and stripped AOT images. Never
    // take type names or reflection targets from the remote manifest.
    public sealed class HybridCode : CodeAdapter<HybridSession>
    {
        private static bool occupied;
        private readonly string[] names;
        private readonly Func<byte[][]> metadata;
        private readonly string entry;
        public override bool RequiresRestart => occupied;

        public HybridCode(string host, string[] assemblyNames, string entryType,
            Func<byte[][]> loadPlayerMetadata, ActivationMode mode = ActivationMode.NextLaunch)
            : base("HybridCLR", host, mode)
        {
            if (assemblyNames == null || assemblyNames.Length == 0 ||
                assemblyNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != assemblyNames.Length ||
                string.IsNullOrWhiteSpace(entryType)) throw new ArgumentException("Missing or duplicate DLL / entry");
            names = assemblyNames.Select(ReleaseSet.Identifier).ToArray();
            metadata = loadPlayerMetadata ?? throw new ArgumentNullException(nameof(loadPlayerMetadata));
            entry = entryType;
        }

        private static string FileFor(ReleaseView files, string name) =>
            Path.Combine(files.DirectoryFor("code"), name + ".dll.bytes");

        public override void Preflight(ReleaseView files)
        {
            foreach (string name in names)
            {
                using var file = File.OpenRead(FileFor(files, name));
                if (file.Length < 128 || file.ReadByte() != 'M' || file.ReadByte() != 'Z')
                    throw new InvalidDataException("Invalid PE image " + name);
            }
        }

        public override HybridSession Open(ReleaseView files)
        {
#if !ENABLE_IL2CPP || UNITY_EDITOR
            throw new PlatformNotSupportedException("Run a HybridCLR IL2CPP Player");
#else
            if (occupied) throw new InvalidOperationException("A fresh process is required");
            Preflight(files);
            var images = metadata() ?? throw new InvalidDataException("Missing Player metadata");
            occupied = true; // Even partial loads cannot be undone by Dispose.
            try
            {
                foreach (var image in images)
                {
                    if (image == null || image.Length == 0) throw new InvalidDataException("Empty AOT image");
                    var result = RuntimeApi.LoadMetadataForAOTAssembly(image, HomologousImageMode.SuperSet);
                    if (result != LoadImageErrorCode.OK) throw new InvalidDataException("AOT metadata: " + result);
                }
                Assembly last = null;
                foreach (string name in names)
                {
                    var bytes = File.ReadAllBytes(FileFor(files, name));
                    // IO thrown by the CLR while binding this in-memory image is a load
                    // failure. Keep real filesystem access outside the loader catch.
                    try { last = Assembly.Load(bytes); }
                    catch (IOException error) { throw new InvalidDataException("Cannot bind " + name, error); }
                    if (last.GetName().Name != name) throw new InvalidDataException("Incorrect assembly identity");
                }
                try { return new HybridSession(last.GetType(entry, true)); }
                catch (IOException error) { throw new InvalidDataException("Cannot resolve " + entry, error); }
            }
            catch (Exception ex) when (!(ex is IOException) && !(ex is UnauthorizedAccessException))
            {
                throw new InvalidDataException("HybridCLR load failed, restart required", ex);
            }
#endif
        }
    }

    public sealed class HybridSession : IDisposable
    {
        public Type Entry { get; private set; }
        internal HybridSession(Type entry) { Entry = entry; }
        public void Dispose() { Entry = null; }
    }
}
