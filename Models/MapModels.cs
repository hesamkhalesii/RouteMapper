namespace RouteMapper.Models;

public sealed record MapEntry(string RelativePath, string Name, bool IsDirectory,
    string Extension, string? Content, string Status, long Size);
public sealed record MapStats(int Folders, int Files, int Skipped);
public sealed record MapSnapshot(string RootPath, string ProjectId, string Epoch, long Revision,
    DateTimeOffset GeneratedAt, MapEntry[] Entries, MapStats Stats);
public sealed record MapDelta(long FromRevision, long Revision, MapEntry[] Entries, string[] Removed);
public sealed record MapUpdate(bool Active, bool Watching, string? Epoch, long Revision, bool Full,
    MapEntry[] Entries, string[] Removed, MapStats? Stats, DateTimeOffset? GeneratedAt, long? FromRevision = null);
public sealed record MapPushMessage(string Type, string ProjectId, MapUpdate? Update = null);
public sealed record ScanOutcome(string RootPath, string HtmlPath, string MarkdownPath,
    MapSnapshot Snapshot, bool Changed, bool FullScan, int VisitedEntries);
