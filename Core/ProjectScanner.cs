using System.Text;
using System.Buffers;
using RouteMapper.Models;

namespace RouteMapper.Core;

public sealed class ProjectIndex
{
    public string RootPath { get; }
    public Dictionary<string, MapEntry> Entries { get; }
    public int VisitedEntries { get; internal set; }
    public long CachedChars { get; private set; }
    internal const int MaxCachedChars = 16 * 1024 * 1024;

    internal void Put(MapEntry entry)
    {
        if (Entries.TryGetValue(entry.RelativePath, out var old)) CachedChars -= old.Content?.Length ?? 0;
        if (entry.Content is not null && CachedChars + entry.Content.Length > MaxCachedChars)
            entry = entry with { Content = null, Status = "budget" };
        Entries[entry.RelativePath] = entry;
        CachedChars += entry.Content?.Length ?? 0;
    }

    internal void Remove(string path)
    {
        if (Entries.Remove(path, out var old)) CachedChars -= old.Content?.Length ?? 0;
    }

    internal ProjectIndex(string root, Dictionary<string, MapEntry>? entries = null)
    {
        RootPath = root;
        Entries = entries ?? new Dictionary<string, MapEntry>(PathRules.Comparer);
        CachedChars = Entries.Values.Sum(e => (long)(e.Content?.Length ?? 0));
    }

    public MapSnapshot Snapshot(string epoch, long revision)
    {
        var entries = Entries.Values.OrderBy(e => e.RelativePath, PathRules.Comparer).ToArray();
        return new(RootPath, PathRules.ProjectId(RootPath), epoch, revision, DateTimeOffset.Now,
            entries, new MapStats(entries.Count(e => e.IsDirectory), entries.Count(e => !e.IsDirectory),
                entries.Count(e => e.Status is "unreadable" or "link")));
    }
}

public static class ProjectScanner
{
    public const int MaxContentBytes = 200 * 1024;

    public static ProjectIndex Scan(string root, CancellationToken ct = default)
    {
        root = PathRules.NormalizeRoot(root);
        ct.ThrowIfCancellationRequested();
        var attributes = File.GetAttributes(root);
        if (!attributes.HasFlag(FileAttributes.Directory)) throw new IOException("Selected path is not a directory.");
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Select the original folder, not a junction or symbolic link.");
        var index = new ProjectIndex(root);
        ScanSubtree(index, "", ct);
        if (!index.Entries.TryGetValue("", out var rootEntry) || rootEntry.Status != "directory")
            throw new IOException("Unable to read the project root.");
        return index;
    }

    // Only the supplied paths/subtrees are visited on disk. Existing entries are reused.
    public static ProjectIndex ApplyChanges(ProjectIndex previous, IEnumerable<string> relativePaths, CancellationToken ct = default)
    {
        var index = new ProjectIndex(previous.RootPath, new Dictionary<string, MapEntry>(previous.Entries, PathRules.Comparer));
        var selected = new HashSet<string>(PathRules.Comparer);
        foreach (var rel in relativePaths.Where(PathRules.IsWithin).Where(p => !PathRules.IsIgnored(p))
                     .Distinct(PathRules.Comparer).OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p.Length))
        {
            ct.ThrowIfCancellationRequested();
            if (rel.Length == 0) return Scan(previous.RootPath, ct);
            if (HasSelectedAncestor(rel, selected)) continue;
            // A missing ancestor may have been created before its watcher notification arrived.
            // Refresh the first missing ancestor; never traverse a link in between.
            string target = FirstChangedAncestor(index, rel, ct);
            if (HasSelectedAncestor(target, selected)) continue;
            selected.Add(target);
            RefreshPath(index, target, ct);
        }
        return index;
    }

    private static bool HasSelectedAncestor(string path, HashSet<string> selected)
    {
        for (string p = path; p.Length > 0; p = PathRules.Parent(p))
            if (selected.Contains(p)) return true;
        return selected.Contains("");
    }

    private static string FirstChangedAncestor(ProjectIndex index, string rel, CancellationToken ct)
    {
        string p = "";
        var parts = rel.Split('/');
        for (int i = 0; i < parts.Length - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            p = p.Length == 0 ? parts[i] : p + "/" + parts[i];
            try
            {
                var a = File.GetAttributes(PathRules.Full(index.RootPath, p));
                if (!a.HasFlag(FileAttributes.Directory) || a.HasFlag(FileAttributes.ReparsePoint) ||
                    !index.Entries.TryGetValue(p, out var old) || !old.IsDirectory || old.Status != "directory") return p;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return p; }
        }
        return rel;
    }

    private static void RemoveSubtree(ProjectIndex index, string rel)
    {
        if (index.Entries.TryGetValue(rel, out var old) && old.IsDirectory)
        {
            foreach (var key in index.Entries.Keys.Where(k => PathRules.Comparer.Equals(k, rel) ||
                         k.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase)).ToArray())
                index.Remove(key);
        }
        else index.Remove(rel);
    }

    private static void RefreshPath(ProjectIndex index, string rel, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { _ = File.GetAttributes(PathRules.Full(index.RootPath, rel)); }
        catch (FileNotFoundException) { RemoveSubtree(index, rel); return; }
        catch (DirectoryNotFoundException) { RemoveSubtree(index, rel); return; }
        // A temporary inaccessible path retains its old index until another event or manual rescan.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { AppLog.Error("Incremental path unavailable: " + rel, ex); throw; }

        index.Entries.TryGetValue(rel, out var before);
        RemoveSubtree(index, rel);
        ScanSubtree(index, rel, ct);
        if (before is { Status: "text" } && index.Entries.TryGetValue(rel, out var after) && after.Status == "unreadable")
            throw new IOException("Previously readable file is temporarily unavailable: " + rel);
    }

    private static void ScanSubtree(ProjectIndex index, string relative, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(relative);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string rel = stack.Pop();
            if (PathRules.IsIgnored(rel)) continue;
            string full = PathRules.Full(index.RootPath, rel);
            string name = Path.GetFileName(full);
            if (string.IsNullOrEmpty(name)) name = full;
            index.VisitedEntries++;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(full); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Error("Cannot access: " + full, ex);
                index.Put(new(rel, name, false, Extension(name), null, "unreadable", 0));
                continue;
            }
            bool dir = attributes.HasFlag(FileAttributes.Directory);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                index.Put(new(rel, name, dir, dir ? "" : Extension(name), null, "link", 0));
                continue;
            }
            if (!dir)
            {
                index.Put(ReadFile(full, rel, name, ct));
                continue;
            }
            index.Put(new(rel, name, true, "", null, "directory", 0));
            try
            {
                // Enumeration is bounded by cancellation and never follows a reparse point.
                var children = new List<string>();
                foreach (var child in Directory.EnumerateFileSystemEntries(full))
                {
                    ct.ThrowIfCancellationRequested();
                    if (PathRules.TryRelative(index.RootPath, child, out string r)) children.Add(r);
                }
                children.Sort(PathRules.Comparer);
                for (int i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Error("Cannot enumerate: " + full, ex);
                index.Put(new(rel, name, true, "", null, "unreadable", 0));
            }
        }
    }

    private static MapEntry ReadFile(string full, string relative, string name, CancellationToken ct)
    {
        string ext = Extension(name);
        long size = 0;
        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            size = stream.Length;
            if (size > MaxContentBytes) return new(relative, name, false, ext, null, "large", size);
            var buffer = ArrayPool<byte>.Shared.Rent(MaxContentBytes + 1);
            try
            {
            int total = 0;
            while (total < MaxContentBytes + 1)
            {
                ct.ThrowIfCancellationRequested();
                int n = stream.Read(buffer, total, Math.Min(8192, MaxContentBytes + 1 - total));
                if (n == 0) break;
                total += n;
            }
            if (total > MaxContentBytes) return new(relative, name, false, ext, null, "large", Math.Max(size, total));
            string content;
            try
            {
                if (total >= 2 && buffer[0] == 0xff && buffer[1] == 0xfe)
                    content = Encoding.Unicode.GetString(buffer, 2, total - 2);
                else if (total >= 2 && buffer[0] == 0xfe && buffer[1] == 0xff)
                    content = Encoding.BigEndianUnicode.GetString(buffer, 2, total - 2);
                else
                {
                    if (Array.IndexOf(buffer, (byte)0, 0, Math.Min(total, 4096)) >= 0)
                        return new(relative, name, false, ext, null, "binary", total);
                    int offset = total >= 3 && buffer[0] == 0xef && buffer[1] == 0xbb && buffer[2] == 0xbf ? 3 : 0;
                    content = new UTF8Encoding(false, true).GetString(buffer, offset, total - offset);
                }
            }
            catch (DecoderFallbackException) { return new(relative, name, false, ext, null, "binary", total); }
            return new(relative, name, false, ext, content, "text", total);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Cannot read: " + full, ex);
            return new(relative, name, false, ext, null, "unreadable", size);
        }
    }

    private static string Extension(string name)
    {
        if (name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)) return "gitignore";
        if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase)) return name.TrimStart('.').ToLowerInvariant();
        string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return ext.Length == 0 ? "(no-ext)" : ext;
    }

    public static MapDelta Diff(ProjectIndex previous, ProjectIndex next, long revision)
    {
        var upserts = next.Entries.Values.Where(e =>
            !previous.Entries.TryGetValue(e.RelativePath, out var old) || old != e).ToArray();
        var removed = previous.Entries.Keys.Where(k => !next.Entries.ContainsKey(k)).ToArray();
        return new(revision - 1, revision, upserts, removed);
    }
}
