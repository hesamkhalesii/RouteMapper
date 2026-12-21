using RouteMapper.Models;

namespace RouteMapper.Core;

public static class ProjectScanner
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", "node_modules", "packages", "TestResults",
        ".nuxt", ".output", ".vscode", "dist", "build", ".idea", ".next", "coverage"
    };

    private static readonly HashSet<string> IgnoredFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "RouteMap.md", "RouteMap.txt", "RouteMap.html"
    };

    private const long MaxContentBytes = 200 * 1024;

    public static ScanResult Scan(string rootPath)
    {
        rootPath = Path.GetFullPath(rootPath.Trim().Trim('"')).TrimEnd('\\', '/');

        var result = new ScanResult
        {
            RootPath = rootPath,
            GeneratedAt = DateTime.Now
        };

        int folderCount = 0, fileCount = 0, skipped = 0;
        result.Root = BuildTree(rootPath, rootPath, result.FileContents, ref folderCount, ref fileCount, ref skipped);
        result.FolderCount = folderCount;
        result.FileCount = fileCount;
        result.SkippedCount = skipped;
        return result;
    }

    private static FileNode BuildTree(string currentPath, string rootPath, Dictionary<string, string> contents,
        ref int folderCount, ref int fileCount, ref int skipped)
    {
        folderCount++;
        string dirName = Path.GetFileName(currentPath);
        if (string.IsNullOrEmpty(dirName)) dirName = currentPath;

        string rel = Path.GetRelativePath(rootPath, currentPath);
        if (rel == ".") rel = "";

        var node = new FileNode
        {
            Name = dirName,
            FullPath = currentPath,
            RelativePath = rel,
            IsDirectory = true
        };

        string[] subDirs, files;
        try
        {
            subDirs = Directory.GetDirectories(currentPath)
                .Where(d => !IgnoredDirectories.Contains(Path.GetFileName(d)))
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            files = Directory.GetFiles(currentPath)
                .Where(f => !IgnoredFiles.Contains(Path.GetFileName(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            skipped++;
            return node;
        }

        foreach (var sd in subDirs)
            node.Children.Add(BuildTree(sd, rootPath, contents, ref folderCount, ref fileCount, ref skipped));

        foreach (var f in files)
        {
            fileCount++;
            var fileNode = new FileNode
            {
                Name = Path.GetFileName(f),
                FullPath = f,
                RelativePath = Path.GetRelativePath(rootPath, f),
                Extension = GetEffectiveExtension(f),
                IsDirectory = false
            };
            TryLoadText(f, contents);
            node.Children.Add(fileNode);
        }

        return node;
    }

    private static string GetEffectiveExtension(string filePath)
    {
        string name = Path.GetFileName(filePath);
        if (name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)) return "gitignore";
        if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
            return name.Equals(".env", StringComparison.OrdinalIgnoreCase) ? ".env" : name;

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return string.IsNullOrEmpty(ext) ? "(no-ext)" : ext;
    }

    private static void TryLoadText(string path, Dictionary<string, string> contents)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxContentBytes) return;
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Take(Math.Min(bytes.Length, 4096)).Contains((byte)0)) return;
            contents[path] = System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch { }
    }
}