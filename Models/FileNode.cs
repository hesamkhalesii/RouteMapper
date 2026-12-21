namespace RouteMapper.Models;

public class FileNode
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public List<FileNode> Children { get; set; } = new();
}

public class ScanResult
{
    public string RootPath { get; set; } = string.Empty;
    public FileNode Root { get; set; } = new();
    public int FolderCount { get; set; }
    public int FileCount { get; set; }
    public int SkippedCount { get; set; }
    public Dictionary<string, string> FileContents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime GeneratedAt { get; set; } = DateTime.Now;
}