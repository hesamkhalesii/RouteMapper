using System.Text;
using RouteMapper.Models;

namespace RouteMapper.Core;

public static class MarkdownMapGenerator
{
    private static readonly string[] IgnoredDirs =
    {
        ".git", ".idea", ".next", ".nuxt", ".output", ".vs", ".vscode",
        "bin", "build", "coverage", "dist", "node_modules", "obj", "packages", "TestResults"
    };

    public static string Generate(ScanResult scan)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Project Structure Map");
        sb.AppendLine();
        sb.AppendLine($"- **Root:** `{scan.RootPath}`");
        sb.AppendLine($"- **Folders:** {scan.FolderCount}");
        sb.AppendLine($"- **Files:** {scan.FileCount}");
        if (scan.SkippedCount > 0)
            sb.AppendLine($"- **Skipped (Access Denied):** {scan.SkippedCount}");
        sb.AppendLine($"- **Ignored Directories:** {string.Join(", ", IgnoredDirs)}");
        sb.AppendLine($"- **Generated At:** {scan.GeneratedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("## Directory Tree");
        sb.AppendLine();
        sb.AppendLine("```text");

        string rootName = Path.GetFileName(scan.RootPath);
        if (string.IsNullOrEmpty(rootName)) rootName = scan.RootPath;
        sb.AppendLine($"{rootName}/");

        for (int i = 0; i < scan.Root.Children.Count; i++)
            Append(sb, scan.Root.Children[i], "", i == scan.Root.Children.Count - 1);

        sb.AppendLine("```");
        return sb.ToString();
    }

    private static void Append(StringBuilder sb, FileNode node, string indent, bool isLast)
    {
        string marker = isLast ? "└── " : "├── ";
        string suffix = node.IsDirectory ? "/" : "";
        sb.AppendLine($"{indent}{marker}{node.Name}{suffix}");

        if (!node.IsDirectory || node.Children.Count == 0) return;

        string childIndent = indent + (isLast ? "    " : "│   ");
        for (int i = 0; i < node.Children.Count; i++)
            Append(sb, node.Children[i], childIndent, i == node.Children.Count - 1);
    }
}