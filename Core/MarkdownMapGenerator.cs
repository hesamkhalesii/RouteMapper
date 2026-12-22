using System.Text;
using RouteMapper.Models;

namespace RouteMapper.Core;

public static class MarkdownMapGenerator
{
    public static string Generate(MapSnapshot scan)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Project Structure Map").AppendLine();
        sb.AppendLine($"- **Root:** `{scan.RootPath}`");
        sb.AppendLine($"- **Folders:** {scan.Stats.Folders}");
        sb.AppendLine($"- **Files:** {scan.Stats.Files}");
        if (scan.Stats.Skipped > 0) sb.AppendLine($"- **Skipped / links:** {scan.Stats.Skipped}");
        sb.AppendLine($"- **Ignored Directories:** {string.Join(", ", PathRules.IgnoredDirectories.OrderBy(s => s))}");
        sb.AppendLine($"- **Generated At:** {scan.GeneratedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine().AppendLine("## Directory Tree").AppendLine().AppendLine("```text");
        var children = scan.Entries.Where(e => e.RelativePath.Length > 0)
            .GroupBy(e => PathRules.Parent(e.RelativePath), PathRules.Comparer)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, PathRules.Comparer).ToArray(), PathRules.Comparer);
        var root = scan.Entries.First(e => e.RelativePath.Length == 0);
        sb.AppendLine(root.Name + (root.Name.EndsWith(Path.DirectorySeparatorChar) ? "" : "/"));
        var stack = new Stack<(MapEntry Entry, string Indent, bool Last)>();
        void PushChildren(string rel, string indent)
        {
            if (!children.TryGetValue(rel, out var list)) return;
            for (int i = list.Length - 1; i >= 0; i--) stack.Push((list[i], indent, i == list.Length - 1));
        }
        PushChildren("", "");
        while (stack.Count > 0)
        {
            var (entry, indent, last) = stack.Pop();
            sb.AppendLine(indent + (last ? "└── " : "├── ") + entry.Name +
                (entry.IsDirectory ? "/" : "") + (entry.Status == "link" ? " [link: not followed]" : ""));
            if (entry.IsDirectory) PushChildren(entry.RelativePath, indent + (last ? "    " : "│   "));
        }
        return sb.AppendLine("```").ToString();
    }
}
