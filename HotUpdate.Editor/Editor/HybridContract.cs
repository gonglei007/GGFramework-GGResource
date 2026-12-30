using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace GGFramework.GGHotUpdate.Editor
{
    // Only the Editor reads these build inputs. A grant contains the resulting host ID.
    [Serializable]
    public sealed class HybridContract
    {
        public string target, hybridVersion, strippedDirectory, bridgeFile, genericFile;
        public string[] assemblies, metadata, parameters = Array.Empty<string>();
        public string entryType, entryMethod, returnType;

        private static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException("HybridCLR: " + message);
        }

        private static void Names(string[] list)
        {
            Require(list != null && list.Length > 0 &&
                list.Distinct(StringComparer.OrdinalIgnoreCase).Count() == list.Length, "missing or duplicate assembly");
            foreach (var name in list) ReleaseSet.Identifier(name);
        }

        private static string Digest(string path)
        {
            Require(File.Exists(path) && new FileInfo(path).Length > 0, "missing or empty input " + path);
            using var stream = File.OpenRead(path);
            using var hash = SHA256.Create();
            return Convert.ToBase64String(hash.ComputeHash(stream));
        }

        public string Fingerprint()
        {
            var build = EditorUserBuildSettings.activeBuildTarget;
            var platform = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(build));
            Require(target == build.ToString() && PlayerSettings.GetScriptingBackend(platform) == ScriptingImplementation.IL2CPP,
                "wrong target or backend");
            Names(assemblies);
            Names(metadata);
            Require(new[] { hybridVersion, strippedDirectory, entryType, entryMethod, returnType }.All(
                v => !string.IsNullOrWhiteSpace(v)) && parameters != null, "incomplete Player contract");
            var inputs = new List<string> { "v1", target, Application.unityVersion, hybridVersion,
                build == BuildTarget.Android ? PlayerSettings.Android.targetArchitectures.ToString() : PlayerSettings.GetArchitecture(platform).ToString(),
                PlayerSettings.GetManagedStrippingLevel(platform).ToString(), Digest(bridgeFile), Digest(genericFile),
                string.Join(",", assemblies), string.Join(",", metadata), entryType, entryMethod, returnType };
            inputs.AddRange(parameters);
            foreach (var name in metadata)
                Require(File.Exists(Path.Combine(strippedDirectory, name + ".dll")), "missing AOT metadata " + name);
            foreach (var file in Directory.GetFiles(strippedDirectory, "*.dll").OrderBy(f => f, StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                Require(!assemblies.Contains(name, StringComparer.OrdinalIgnoreCase), "hot DLL included in Player: " + name);
                using var image = AssemblyDefinition.ReadAssembly(file);
                Require(image.Name.Name == name, "AOT identity " + name);
                inputs.Add(name);
                inputs.Add(Digest(file));
            }
            using var hash = SHA256.Create();
            var bytes = Encoding.UTF8.GetBytes(string.Concat(inputs.Select(x => x.Length + ":" + x)));
            return "hybrid-" + BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        internal void Check(string root, string[] files)
        {
            Require(files.Length == assemblies.Length &&
                assemblies.All(n => files.Contains(n + ".dll.bytes")), "code group differs from Player whitelist");
            var available = new Dictionary<string, Version>(StringComparer.Ordinal);
            var frameworkTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in Directory.GetFiles(strippedDirectory, "*.dll"))
            {
                using var aot = AssemblyDefinition.ReadAssembly(path);
                available.Add(aot.Name.Name, aot.Name.Version);
                if (aot.Name.Name == "mscorlib" || aot.Name.Name == "System" ||
                    aot.Name.Name.StartsWith("System.", StringComparison.Ordinal))
                    foreach (var type in aot.MainModule.GetTypes()) frameworkTypes.Add(type.FullName);
            }
            foreach (var name in assemblies)
            {
                using var image = AssemblyDefinition.ReadAssembly(Path.Combine(root, name + ".dll.bytes"));
                Require(image.Name.Name == name, "DLL identity " + name);
                var module = image.MainModule;
                Require((module.Attributes & ModuleAttributes.ILOnly) != 0 &&
                    module.Architecture == TargetArchitecture.I386 &&
                    (module.Attributes & ModuleAttributes.Required32Bit) == 0, "expected portable IL " + name);
                foreach (var reference in module.AssemblyReferences)
                {
                    // Unity can strip the netstandard facade after forwarding its types into the BCL.
                    // Never waive a missing game assembly or silently accept an absent forwarded type.
                    if (!available.ContainsKey("netstandard") &&
                        reference.FullName == "netstandard, Version=2.1.0.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51")
                    {
                        var forwarded = module.GetTypeReferences().Where(t => t.Scope == reference).ToArray();
                        Require(forwarded.Length > 0 && forwarded.All(t => frameworkTypes.Contains(t.FullName)),
                            "unresolved netstandard types in " + name);
                        continue;
                    }
                    Require(available.TryGetValue(reference.Name, out var version) && version == reference.Version,
                        "missing, out-of-order or mismatched dependency " + reference.FullName);
                }
                available.Add(name, image.Name.Version);
                if (name != assemblies.Last()) continue;
                var type = module.GetType(entryType);
                Require(type != null && type.IsPublic && !type.HasGenericParameters, "entry type " + entryType);
                var matches = type.Methods.Where(m => m.Name == entryMethod && m.IsPublic).ToArray();
                Require(matches.Length == 1 && matches[0].IsStatic && matches[0].HasBody && !matches[0].HasGenericParameters &&
                    matches[0].ReturnType.FullName == returnType &&
                    matches[0].Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters),
                    "entry signature " + entryMethod);
            }
        }
    }
}
