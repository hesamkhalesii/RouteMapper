using System.Security.Cryptography;
using System.Text;

namespace RouteMapper.Core;

public static class PathRules
{
    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    public static readonly HashSet<string> IgnoredDirectories = new(Comparer)
    {
        "bin", "obj", ".git", ".vs", "node_modules", "packages", "TestResults",
        ".nuxt", ".output", ".vscode", "dist", "build", ".idea", ".next", "coverage", "InstallerOutput", "artifacts", "AI-Export"
    };
    public static string NormalizeRoot(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"')));
    public static string Relative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".") return "";
        return relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
    }
    public static string Full(string root, string relative) => relative.Length == 0
        ? root : Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    public static string Parent(string relative)
    {
        int slash = relative.LastIndexOf('/');
        return slash < 0 ? "" : relative[..slash];
    }
    public static bool IsWithin(string relative) =>
        relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    public static bool IsIgnored(string relative)
    {
        if (relative.Length == 0) return false;
        foreach (var part in relative.Split('/'))
        {
            if (IgnoredDirectories.Contains(part) ||
                part.Equals("RouteMap.html", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("RouteMap.md", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("RouteMap.txt", StringComparison.OrdinalIgnoreCase) ||
                (part.StartsWith(".routemapper-", StringComparison.OrdinalIgnoreCase) &&
                 (part.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || part.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))))
                return true;
        }
        return false;
    }
    public static bool TryRelative(string root, string path, out string relative)
    {
        relative = Relative(root, path);
        return IsWithin(relative) && !IsIgnored(relative);
    }
    public static string ProjectId(string root) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeRoot(root).ToUpperInvariant()))).ToLowerInvariant();
}
