using System;
using System.Collections.Generic;
using System.IO.Compression;

namespace Lwsmf.Core;

public sealed class ModMountSummary
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string Kind { get; init; } = "dir";
    public bool Enabled { get; init; }
    public int Order { get; init; }
    public bool IgnoreScripts { get; init; }
    public bool Mounted { get; init; }
    public int FileCount { get; init; }
    public int WinningFiles { get; init; }
    public int OverriddenCount { get; init; }
    public bool HasScripts { get; init; }
    public bool EffectiveScripts { get; init; }
    public bool IsLikelyLanguagePack { get; init; }
    public List<string> NestedPatchDirs { get; init; } = new();
    public string Error { get; init; } = "";
}

public sealed class ModDiagnostics
{
    public string ModId { get; init; } = "";
    public bool Mounted { get; init; }
    public int TotalFiles { get; init; }
    public int WinningFiles { get; init; }
    public int OverriddenCount { get; init; }
    public List<string> OverriddenBy { get; init; } = new();
    public List<string> SampleConflicts { get; init; } = new();
}

public sealed class ModFontMatch
{
    public string ModId { get; init; } = "";
    public string ModName { get; init; } = "";
    public string LogicalPath { get; init; } = "";
    public string FileName { get; init; } = "";
    public byte[] Bytes { get; init; } = Array.Empty<byte>();
}

public sealed class ModZipInspectionResult
{
    public bool Ok { get; init; }
    public bool IsModZip { get; init; }
    public bool HasSaveSignature { get; init; }
    public bool HasModSignature { get; init; }
    public bool HasScriptChanges { get; init; }
    public bool IsLikelyLanguagePack { get; init; }
    public int EntryCount { get; init; }
    public List<string> FontNames { get; init; } = new();
    public List<string> NestedPatchDirs { get; init; } = new();
    public string Error { get; init; } = "";
}

public sealed partial class ModVfs : IDisposable
{
    private sealed class MountedSource : IDisposable
    {
        public string ModId { get; init; } = "";
        public string ModName { get; init; } = "";
        public int Rank { get; init; }
        public bool IsZip { get; init; }
        public bool IgnoreScripts { get; init; }
        public string RootPath { get; init; } = "";
        public ZipArchive? Archive { get; init; }
        public List<WolfArchiveReader> WolfArchives { get; } = new();
        public List<string> TempFiles { get; } = new();
        public object ReadLock { get; } = new();
        public bool HasScripts { get; set; }
        public bool EffectiveScripts { get; set; }
        public bool IsLikelyLanguagePack { get; set; }
        public List<string> NestedPatchDirs { get; } = new();
        public int FileCount { get; set; }
        public int UniqueLogicalKeyCount { get; set; }
        public int WinningFiles { get; set; }
        public int OverriddenCount { get; set; }
        public Dictionary<string, (int Rank, string Name)> OverriddenByMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> SampleConflicts { get; } = new();

        public void Dispose()
        {
            lock (ReadLock)
            {
                foreach (WolfArchiveReader wolf in WolfArchives)
                    wolf.Dispose();
                WolfArchives.Clear();
                Archive?.Dispose();
                foreach (string tempPath in TempFiles)
                    TryDeleteTempFile(tempPath);
                TempFiles.Clear();
            }
        }
    }

    private sealed class FileRecord
    {
        public MountedSource Source { get; init; } = null!;
        public string LogicalPath { get; init; } = "";
        public string RawLocator { get; init; } = "";
        public string CacheScope { get; init; } = "";
        public ZipArchiveEntry? ZipEntry { get; init; }
        public WolfArchiveReader? WolfArchive { get; init; }
        public WolfArchiveEntry? WolfEntry { get; init; }
        public string Extension { get; init; } = "";
        public long SizeBytes { get; init; }
        public long LastWriteUtcTicks { get; init; }
    }

    private readonly record struct ScriptHashCacheKey(
        string SourceRoot,
        bool IsZip,
        string CacheScope,
        string Locator,
        long SizeBytes,
        long LastWriteUtcTicks);
}
