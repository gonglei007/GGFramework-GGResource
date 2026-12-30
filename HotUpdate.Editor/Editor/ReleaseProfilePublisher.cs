using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace GGFramework.GGHotUpdate.Editor
{
    public static partial class ReleasePublisher
    {
        // Batch and window share the same preflight and commit path.
        public static void BuildProfile()
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, "-ggProfile");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("Missing -ggProfile <file>");
            var profile = ReleaseProfile.Load(args[index + 1]);
            Debug.Log("Published " + PublishProfile(profile, Preview(profile)));
        }

        public static string PublishProfile(ReleaseProfile profile, ReleasePreview approved)
        {
            if (approved == null || JsonUtility.ToJson(profile) != approved.Profile ||
                ProjectDirectory(profile.output) != approved.Output)
                throw new InvalidOperationException("Configuration changed. Preview again.");
            string output = approved.Output, sets = Path.Combine(output, "release-sets");
            RejectLink(sets);
            Directory.CreateDirectory(sets);
            using var writer = new FileStream(Path.Combine(sets, ".publish"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            var plan = Preview(profile);
            if (plan.Baseline != approved.Baseline ||
                !plan.Groups.Select(g => g.Manifest).SequenceEqual(approved.Groups.Select(g => g.Manifest)))
                throw new InvalidOperationException("Selection or input files changed. Preview again.");

            // Finish every build before exposing any immutable snapshot. Only the set pointer
            // advances. Standalone group pointers belong to independent publication streams.
            string stage = Path.Combine(output, ".stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var versions = new Dictionary<string, string>();
                for (int i = 0; i < plan.Groups.Length; i++)
                {
                    var row = plan.Groups[i];
                    versions.Add(row.Name, row.To);
                    if (row.Reuse) continue;
                    var rule = profile.groups[i];
                    var build = new ReleaseBuild { group = row.Name, version = row.To, clients = rule.clients, zip = rule.zip };
                    string root = Path.Combine(stage, row.Name);
                    WriteSnapshot(build, row.Source, root, row.From, row.Previous.ToDictionary(f => f.path, f => f.hash),
                        row.Files.Select(f => Path.Combine(row.Source, f.path)), staged: true);
                    if (File.ReadAllText(Path.Combine(root, row.To, "files.txt")) != row.Manifest)
                        throw new IOException("Input changed during build: " + row.Name);
                    ReadGroup(root, row.To);
                }
                foreach (var row in plan.Groups.Where(g => !g.Reuse))
                {
                    string root = Path.Combine(output, row.Name);
                    Directory.CreateDirectory(root);
                    MoveSnapshot(Path.Combine(stage, row.Name, row.To), Path.Combine(root, row.To));
                }
                return PublishSetLocked(output, profile.version, versions, profile);
            }
            finally { Directory.Delete(stage, true); }
        }
    }
}
