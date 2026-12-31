using System;
using System.Collections.Generic;
using System.Linq;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("GGFramework.GGHotUpdate.Editor.Tests")]

namespace GGFramework.GGHotUpdate
{
    public enum PlanDecision { Decline, Proceed, CleanRetiredAndProceed }
    public enum FileChange { Added, Changed, Unchanged, Removed }
    public enum FileSource { Installed, Cache, Download, Archive, None }

    public sealed class PlannedFile
    {
        public string Group { get; }
        public string Path { get; }
        public FileChange Change { get; }
        public FileSource Source { get; }
        public long PreviousBytes { get; }
        public long TargetBytes { get; }

        internal PlannedFile(string group, ContentFile old, ContentFile next, FileSource source)
        {
            Group = group;
            Path = (next ?? old).path;
            PreviousBytes = old?.length ?? 0;
            TargetBytes = next?.length ?? 0;
            Change = old == null ? FileChange.Added : next == null ? FileChange.Removed :
                string.Equals(old.hash, next.hash, StringComparison.OrdinalIgnoreCase) &&
                (TargetBytes < 0 || PreviousBytes == TargetBytes) ? FileChange.Unchanged : FileChange.Changed;
            Source = source;
        }
    }

    public sealed class RetiredInstallation
    {
        public string Id { get; }
        public long Bytes { get; }

        internal RetiredInstallation(string id, long bytes) { Id = id; Bytes = bytes; }
    }

    // Snapshot of verified manifests, before the first payload request.
    // Bytes describe additional storage. Existing installs already occupy space on disk.
    public sealed class ReleasePlan
    {
        public IReadOnlyList<PlannedFile> Files { get; }
        public IReadOnlyList<RetiredInstallation> Retired { get; }
        public long ReclaimableBytes { get; }
        public int MissingObjects { get; }
        public long DownloadBytes { get; }
        public long InstallBytes { get; }
        public long StagingBytes { get; }
        public long ReserveBytes { get; }
        public long AvailableBytes { get; }
        public long RequiredBytes { get; }
        public long ShortfallBytes => Math.Max(0, RequiredBytes - AvailableBytes);

        internal ReleasePlan(List<PlannedFile> files, List<RetiredInstallation> retired,
            int missing, long download, long install, long staging, long reserve, long available)
        {
            Files = files.AsReadOnly();
            Retired = retired.AsReadOnly();
            ReclaimableBytes = retired.Sum(x => x.Bytes);
            MissingObjects = missing;
            DownloadBytes = download;
            InstallBytes = install;
            StagingBytes = staging;
            ReserveBytes = reserve;
            AvailableBytes = available;
            RequiredBytes = checked(install + staging + reserve);
        }
    }
}
