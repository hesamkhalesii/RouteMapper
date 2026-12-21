using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Forms;

namespace RouteMapper
{
    // مدل هر پوشه یا فایل در درخت پروژه
    public class FileNode
    {
        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string Extension { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public List<FileNode> Children { get; set; } = new List<FileNode>();
    }

    // کلاس هسته اسکن و تولید خروجی‌ها
    public static class RouteMapperCore
    {
        private static readonly HashSet<string> IgnoredDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "obj", ".git", ".vs", "node_modules", "packages", "TestResults",
            ".nuxt", ".output", ".vscode", "dist", "build", ".idea", ".next", "coverage"
        };

        private static readonly HashSet<string> IgnoredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "RouteMap.md", "RouteMap.txt", "RouteMap.html"
        };

        private const long MaxContentBytes = 200 * 1024;
        private static readonly Dictionary<string, string> FileContents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// اسکن پوشه و تولید RouteMap.md و RouteMap.html
        /// </summary>
        public static bool ScanAndGenerate(string rootPath, out string htmlPath, out string mdPath, out string errorMessage)
        {
            htmlPath = string.Empty;
            mdPath = string.Empty;
            errorMessage = string.Empty;

            try
            {
                rootPath = Path.GetFullPath(rootPath.Trim().Trim('"')).TrimEnd('\\', '/');
                if (!Directory.Exists(rootPath))
                {
                    errorMessage = "مسیر وارد شده وجود ندارد.";
                    return false;
                }

                int folderCount = 0;
                int fileCount = 0;
                int skippedCount = 0;
                FileContents.Clear();

                FileNode rootNode = BuildTree(rootPath, rootPath, ref folderCount, ref fileCount, ref skippedCount);

                mdPath = Path.Combine(rootPath, "RouteMap.md");
                htmlPath = Path.Combine(rootPath, "RouteMap.html");

                string markdownContent = GenerateMarkdownMap(rootNode, rootPath, folderCount, fileCount, skippedCount);
                File.WriteAllText(mdPath, markdownContent, new UTF8Encoding(false));

                string htmlContent = GenerateHtmlMap(rootNode, rootPath, folderCount, fileCount, markdownContent);
                File.WriteAllText(htmlPath, htmlContent, new UTF8Encoding(false));

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        private static FileNode BuildTree(string currentPath, string rootPath, ref int folderCount, ref int fileCount, ref int skippedCount)
        {
            folderCount++;
            string dirName = Path.GetFileName(currentPath);
            if (string.IsNullOrEmpty(dirName)) dirName = currentPath;

            string relPath = Path.GetRelativePath(rootPath, currentPath);
            if (relPath == ".") relPath = "";

            var node = new FileNode
            {
                Name = dirName,
                FullPath = currentPath,
                RelativePath = relPath,
                IsDirectory = true
            };

            string[] subDirs;
            string[] files;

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
                skippedCount++;
                return node;
            }

            foreach (string subDir in subDirs)
                node.Children.Add(BuildTree(subDir, rootPath, ref folderCount, ref fileCount, ref skippedCount));

            foreach (string file in files)
            {
                fileCount++;
                string ext = GetEffectiveExtension(file);
                string fileRel = Path.GetRelativePath(rootPath, file);

                var fileNode = new FileNode
                {
                    Name = Path.GetFileName(file),
                    FullPath = file,
                    RelativePath = fileRel,
                    Extension = ext,
                    IsDirectory = false
                };

                TryLoadTextContent(file);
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

        private static void TryLoadTextContent(string filePath)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (info.Length > MaxContentBytes) return;

                byte[] bytes = File.ReadAllBytes(filePath);
                if (bytes.Take(Math.Min(bytes.Length, 4096)).Contains((byte)0)) return;

                FileContents[filePath] = Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                // فایل‌های غیرقابل خواندن نادیده گرفته می‌شوند
            }
        }

        private static string GenerateMarkdownMap(FileNode root, string rootPath, int folderCount, int fileCount, int skippedCount)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Project Structure Map");
            sb.AppendLine();
            sb.AppendLine($"- **Root:** `{rootPath}`");
            sb.AppendLine($"- **Folders:** {folderCount}");
            sb.AppendLine($"- **Files:** {fileCount}");
            if (skippedCount > 0)
                sb.AppendLine($"- **Skipped (Access Denied):** {skippedCount}");
            sb.AppendLine($"- **Ignored Directories:** {string.Join(", ", IgnoredDirectories.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}");
            sb.AppendLine($"- **Generated At:** {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine();
            sb.AppendLine("## Directory Tree");
            sb.AppendLine();
            sb.AppendLine("```text");

            string rootName = string.IsNullOrEmpty(Path.GetFileName(rootPath)) ? rootPath : Path.GetFileName(rootPath);
            sb.AppendLine($"{rootName}/");

            for (int i = 0; i < root.Children.Count; i++)
            {
                bool isLast = i == root.Children.Count - 1;
                AppendMarkdownNode(sb, root.Children[i], "", isLast);
            }

            sb.AppendLine("```");
            return sb.ToString();
        }

        private static void AppendMarkdownNode(StringBuilder sb, FileNode node, string indent, bool isLast)
        {
            string marker = isLast ? "└── " : "├── ";
            string suffix = node.IsDirectory ? "/" : "";
            sb.AppendLine($"{indent}{marker}{node.Name}{suffix}");

            if (!node.IsDirectory || node.Children.Count == 0) return;

            string childIndent = indent + (isLast ? "    " : "│   ");
            for (int i = 0; i < node.Children.Count; i++)
            {
                bool lastChild = i == node.Children.Count - 1;
                AppendMarkdownNode(sb, node.Children[i], childIndent, lastChild);
            }
        }

        private static string GenerateHtmlMap(FileNode root, string rootPath, int folderCount, int fileCount, string markdownContent)
        {
            var extCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            CollectExtensions(root, extCounts);

            var jsonOptions = new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            string fileContentsJson = JsonSerializer.Serialize(FileContents, jsonOptions).Replace("</", "<\\/");
            string markdownJson = JsonSerializer.Serialize(markdownContent, jsonOptions).Replace("</", "<\\/");

            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html lang='fa' dir='rtl'>");
            sb.AppendLine("<head>");
            sb.AppendLine("  <meta charset='UTF-8'>");
            sb.AppendLine("  <meta name='viewport' content='width=device-width, initial-scale=1.0'>");
            sb.AppendLine($"  <title>RouteMapper - {System.Net.WebUtility.HtmlEncode(root.Name)}</title>");
            sb.AppendLine("  <style>");
            sb.AppendLine("""
                :root {
                    --bg: #181818;
                    --panel: #202124;
                    --border: #3a3d41;
                    --text: #d4d4d4;
                    --muted: #8b949e;
                    --accent: #3794ff;
                    --folder: #e5c07b;
                    --hover: #2c2f33;
                }
                * { box-sizing: border-box; }
                body {
                    margin: 0; padding: 0; background: var(--bg); color: var(--text);
                    font-family: 'Segoe UI', Tahoma, sans-serif; font-size: 14px;
                    height: 100vh; display: flex; flex-direction: column; overflow: hidden;
                }
                .topbar {
                    background: var(--panel); border-bottom: 1px solid var(--border);
                    padding: 14px 20px; display: flex; flex-direction: column; gap: 12px;
                    flex-shrink: 0; box-shadow: 0 4px 12px rgba(0,0,0,0.25);
                }
                .topbar-row { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
                .title { font-size: 18px; font-weight: 700; color: #fff; display: flex; align-items: center; gap: 8px; margin-left: auto; }
                .root-path {
                    direction: ltr; text-align: left; font-family: Consolas, monospace;
                    background: #141619; border: 1px solid var(--border); padding: 6px 12px;
                    border-radius: 6px; color: var(--accent); font-size: 13px; max-width: 55%;
                    overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
                }
                .stats-badge {
                    background: #2b2f36; border: 1px solid #444a54; padding: 5px 14px;
                    border-radius: 999px; font-size: 13px; color: #e5e7eb;
                }
                .search-input {
                    flex: 1; min-width: 240px; padding: 9px 14px; border-radius: 8px;
                    border: 1px solid var(--border); background: #141619; color: #fff;
                    font-size: 14px; outline: none;
                }
                .search-input:focus { border-color: var(--accent); }
                .toolbar-btn {
                    background: #2d3138; color: #e5e7eb; border: 1px solid #4b5563;
                    border-radius: 7px; padding: 8px 16px; font-size: 13.5px; font-weight: 500;
                    cursor: pointer; display: inline-flex; align-items: center; gap: 6px;
                    font-family: inherit; transition: all 0.15s;
                }
                .toolbar-btn:hover { background: #3b424d; border-color: #6b7280; color: #fff; }
                .ext-filter-bar { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; flex: 1; }
                .ext-label { color: var(--muted); font-size: 13.5px; font-weight: 600; margin-left: 4px; }
                .ext-chip {
                    display: inline-flex; align-items: center; gap: 6px; background: #262a30;
                    border: 1px solid #454c56; color: #cbd5e1; border-radius: 999px;
                    padding: 5px 12px; font-size: 12.5px; font-weight: 500; cursor: pointer;
                    user-select: none; font-family: Consolas, monospace;
                }
                .ext-chip.active {
                    background: #143656; border-color: var(--dot-color, var(--accent));
                    color: #fff; box-shadow: 0 0 0 1px var(--dot-color, var(--accent)) inset;
                }
                .chip-dot { width: 9px; height: 9px; border-radius: 50%; background: var(--dot-color, #94a3b8); }
                .main-area { flex: 1; overflow: auto; padding: 16px 20px 60px 20px; direction: ltr; }
                .tree-root { font-family: Consolas, 'Segoe UI', monospace; font-size: 14.5px; width: 100%; }
                details { margin: 0; padding: 0; }
                details > summary {
                    list-style: none; display: flex; align-items: center; gap: 8px;
                    padding: 6px 10px; border-radius: 6px; cursor: pointer;
                    user-select: none; white-space: nowrap; width: 100%;
                }
                details > summary::-webkit-details-marker { display: none; }
                details > summary:hover, .file-row:hover { background: var(--hover); }
                .tree-children { margin-left: 20px; padding-left: 12px; border-left: 1px solid #34383e; }
                .chevron { width: 18px; height: 18px; display: inline-flex; align-items: center; justify-content: center; color: #9ca3af; transition: transform 0.15s; flex-shrink: 0; }
                details[open] > summary .chevron { transform: rotate(90deg); }
                .icon { width: 20px; height: 20px; display: inline-flex; align-items: center; justify-content: center; flex-shrink: 0; }
                .folder-icon { color: var(--folder); }
                .folder-name { color: var(--folder); font-weight: 600; font-size: 14.5px; flex-shrink: 0; }
                .file-row { display: flex; align-items: center; gap: 8px; padding: 6px 10px; border-radius: 6px; white-space: nowrap; width: 100%; }
                .file-name { font-weight: 500; font-size: 14px; flex-shrink: 0; }
                .path-hint {
                    color: #6b7280; font-size: 12.5px; margin-left: 10px; direction: ltr; text-align: left;
                    font-family: Consolas, monospace; flex: 1 1 auto; min-width: 0;
                    overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
                }
                .actions { margin-left: auto; padding-left: 16px; display: inline-flex; align-items: center; gap: 8px; flex-shrink: 0; }
                .action-btn {
                    background: #2d323a; color: #e2e8f0; border: 1px solid #4b5563;
                    border-radius: 6px; padding: 4px 12px; font-size: 12.5px; font-weight: 500;
                    cursor: pointer; font-family: inherit; white-space: nowrap;
                }
                .action-btn:hover { background: #094771; border-color: #3794ff; color: #fff; }
                .hidden { display: none !important; }
                .no-results { display: none; text-align: center; color: var(--muted); padding: 40px 20px; font-size: 15px; }
                .no-results.show { display: block; }
                .modal-backdrop { position: fixed; inset: 0; background: rgba(0,0,0,0.7); display: none; align-items: center; justify-content: center; z-index: 1000; padding: 24px; }
                .modal-backdrop.open { display: flex; }
                .modal {
                    background: #1e2024; border: 1px solid #4b5563; border-radius: 10px;
                    width: min(1020px, 95vw); height: min(82vh, 760px); display: flex;
                    flex-direction: column; box-shadow: 0 24px 60px rgba(0,0,0,0.7); overflow: hidden;
                }
                .modal-header { background: #272b30; padding: 14px 18px; border-bottom: 1px solid var(--border); display: flex; align-items: center; justify-content: space-between; gap: 12px; }
                .modal-title { color: #fff; font-weight: 600; font-size: 15px; direction: ltr; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
                .modal-body { flex: 1; overflow: auto; background: #141619; padding: 16px; }
                .code-view { margin: 0; font-family: Consolas, monospace; font-size: 13.5px; line-height: 1.6; color: #e2e8f0; direction: ltr; text-align: left; white-space: pre; }
                .toast {
                    position: fixed; bottom: 24px; left: 24px; background: #094771;
                    border: 1px solid #3794ff; color: #fff; padding: 10px 18px;
                    border-radius: 8px; font-size: 14px; font-weight: 500; opacity: 0;
                    pointer-events: none; transition: opacity 0.2s; z-index: 2000;
                }
                .toast.show { opacity: 1; }
            """);
            sb.AppendLine("  </style>");
            sb.AppendLine("</head>");
            sb.AppendLine("<body>");

            sb.AppendLine("<div class='topbar'>");
            sb.AppendLine("  <div class='topbar-row'>");
            sb.AppendLine("    <div class='title'><span>🗺️ RouteMapper - Project Structure</span></div>");
            sb.AppendLine($"    <div class='root-path' title='{System.Net.WebUtility.HtmlEncode(rootPath)}'>{System.Net.WebUtility.HtmlEncode(rootPath)}</div>");
            sb.AppendLine($"    <div class='stats-badge'>Folders: <b>{folderCount}</b></div>");
            sb.AppendLine($"    <div class='stats-badge'>Files: <b>{fileCount}</b></div>");
            sb.AppendLine("  </div>");
            sb.AppendLine("  <div class='topbar-row'>");
            sb.AppendLine("    <input type='text' id='searchInput' class='search-input' placeholder='جستجو در نام یا مسیر فایل‌ها و پوشه‌ها...' oninput='applyFilters()' />");
            sb.AppendLine("    <button class='toolbar-btn' onclick='expandAll()'>⊞ Expand All</button>");
            sb.AppendLine("    <button class='toolbar-btn' onclick='collapseAll()'>⊟ Collapse All</button>");
            sb.AppendLine("    <button class='toolbar-btn' onclick='copyMarkdown()'>📋 Copy Markdown (MD)</button>");
            sb.AppendLine("  </div>");
            sb.AppendLine("  <div class='topbar-row'>");
            sb.AppendLine("    <span class='ext-label'>فیلتر فرمت:</span>");
            sb.AppendLine("    <button class='toolbar-btn' onclick='setAllExtensions(true)'>All</button>");
            sb.AppendLine("    <button class='toolbar-btn' onclick='setAllExtensions(false)'>None</button>");
            sb.AppendLine("    <div class='ext-filter-bar' id='extFilterBar'>");

            foreach (var kv in extCounts.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                string ext = kv.Key;
                int count = kv.Value;
                string encodedExt = System.Net.WebUtility.HtmlEncode(ext);
                string dotColor = GetExtensionColor(ext);
                sb.AppendLine($"      <span class='ext-chip active' data-ext='{encodedExt}' style='--dot-color:{dotColor}' onclick='toggleExtension(this)'><span class='chip-dot'></span>{encodedExt} ({count})</span>");
            }

            sb.AppendLine("    </div>");
            sb.AppendLine("  </div>");
            sb.AppendLine("</div>");

            sb.AppendLine("<div class='main-area'>");
            sb.AppendLine("<div class='tree-root' id='treeRoot'>");
            AppendHtmlNode(sb, root, 0);
            sb.AppendLine("</div>");
            sb.AppendLine("<div class='no-results' id='noResults'>هیچ فایل یا پوشه‌ای با فیلتر فعلی پیدا نشد.</div>");
            sb.AppendLine("</div>");

            sb.AppendLine("<div class='modal-backdrop' id='previewModal'>");
            sb.AppendLine("  <div class='modal'>");
            sb.AppendLine("    <div class='modal-header'>");
            sb.AppendLine("      <div class='modal-title' id='modalTitle'></div>");
            sb.AppendLine("      <div style='display:flex; gap:10px;'>");
            sb.AppendLine("        <button class='toolbar-btn' id='modalCopyBtn' onclick='copyCurrentPreviewContent()'>Copy Content</button>");
            sb.AppendLine("        <button class='toolbar-btn' onclick='closePreview()'>✕ Close</button>");
            sb.AppendLine("      </div>");
            sb.AppendLine("    </div>");
            sb.AppendLine("    <div class='modal-body'><pre class='code-view' id='modalCode'></pre></div>");
            sb.AppendLine("  </div>");
            sb.AppendLine("</div>");

            sb.AppendLine("<div class='toast' id='toast'></div>");

            sb.AppendLine("<script>");
            sb.AppendLine($"const FILE_CONTENTS = {fileContentsJson};");
            sb.AppendLine($"const MARKDOWN_CONTENT = {markdownJson};");
            sb.AppendLine("""
                let currentPreviewPath = null;
                function showToast(msg) {
                    const t = document.getElementById('toast');
                    t.textContent = msg;
                    t.classList.add('show');
                    clearTimeout(window.__toastTimer);
                    window.__toastTimer = setTimeout(() => t.classList.remove('show'), 2000);
                }
                function copyText(text, successMsg) {
                    if (navigator.clipboard && navigator.clipboard.writeText) {
                        navigator.clipboard.writeText(text).then(() => showToast(successMsg));
                    } else {
                        const ta = document.createElement('textarea');
                        ta.value = text; document.body.appendChild(ta); ta.select();
                        document.execCommand('copy'); document.body.removeChild(ta);
                        showToast(successMsg);
                    }
                }
                function copyMarkdown() {
                    copyText(MARKDOWN_CONTENT, 'کل محتوای RouteMap.md کپی شد (آماده برای AI).');
                }
                function copyPath(btn, path) { event.stopPropagation(); copyText(path, 'مسیر کپی شد: ' + path); }
                function copyFileContent(btn, fullPath, fileName) {
                    event.stopPropagation();
                    if (!(fullPath in FILE_CONTENTS)) { showToast('فایل باینری است یا بیش از 200KB.'); return; }
                    copyText(FILE_CONTENTS[fullPath], 'محتوای فایل کپی شد: ' + fileName);
                }
                function openPreview(btn, fullPath, fileName) {
                    event.stopPropagation();
                    currentPreviewPath = fullPath;
                    document.getElementById('modalTitle').textContent = fileName + '  —  ' + fullPath;
                    const codeEl = document.getElementById('modalCode');
                    if (fullPath in FILE_CONTENTS) {
                        codeEl.textContent = FILE_CONTENTS[fullPath];
                        document.getElementById('modalCopyBtn').style.display = 'inline-flex';
                    } else {
                        codeEl.textContent = '[این فایل باینری است یا حجم آن بیش از 200KB است]';
                        document.getElementById('modalCopyBtn').style.display = 'none';
                    }
                    document.getElementById('previewModal').classList.add('open');
                }
                function closePreview() { document.getElementById('previewModal').classList.remove('open'); currentPreviewPath = null; }
                function copyCurrentPreviewContent() {
                    if (currentPreviewPath && currentPreviewPath in FILE_CONTENTS)
                        copyText(FILE_CONTENTS[currentPreviewPath], 'محتوای فایل کپی شد.');
                }
                document.getElementById('previewModal').addEventListener('click', function(e) { if (e.target === this) closePreview(); });
                document.addEventListener('keydown', function(e) { if (e.key === 'Escape') closePreview(); });
                function expandAll() { document.querySelectorAll('details').forEach(d => { if (!d.classList.contains('hidden')) d.open = true; }); }
                function collapseAll() { document.querySelectorAll('details').forEach(d => d.open = false); }
                function toggleExtension(chip) { chip.classList.toggle('active'); applyFilters(); }
                function setAllExtensions(active) { document.querySelectorAll('.ext-chip').forEach(c => c.classList.toggle('active', active)); applyFilters(); }
                function applyFilters() {
                    const query = document.getElementById('searchInput').value.trim().toLowerCase();
                    const allChips = document.querySelectorAll('.ext-chip');
                    const activeExts = new Set();
                    document.querySelectorAll('.ext-chip.active').forEach(c => activeExts.add(c.dataset.ext));
                    const isAllExtActive = activeExts.size === allChips.length;
                    const isFiltering = query.length > 0 || !isAllExtActive;
                    const allDetails = Array.from(document.querySelectorAll('details')).reverse();
                    const fileRows = document.querySelectorAll('.file-row');

                    fileRows.forEach(row => {
                        const ext = row.dataset.ext || '';
                        const searchText = (row.dataset.search || '').toLowerCase();
                        const extOk = activeExts.has(ext);
                        const queryOk = !query || searchText.includes(query);
                        const show = isFiltering ? (extOk && queryOk) : true;
                        row.classList.toggle('hidden', !show);
                        row.dataset.match = show ? '1' : '0';
                    });

                    allDetails.forEach(det => {
                        if (!isFiltering) { det.classList.remove('hidden'); return; }
                        const summary = det.querySelector(':scope > summary');
                        const searchText = (summary?.dataset.search || '').toLowerCase();
                        const directQueryMatch = query.length > 0 && searchText.includes(query);
                        const childrenContainer = det.querySelector(':scope > .tree-children');
                        let hasVisibleChild = false;
                        if (childrenContainer) {
                            childrenContainer.querySelectorAll(':scope > .file-row').forEach(r => { if (r.dataset.match === '1') hasVisibleChild = true; });
                            childrenContainer.querySelectorAll(':scope > details').forEach(cd => { if (!cd.classList.contains('hidden')) hasVisibleChild = true; });
                        }
                        const finalShow = query.length > 0 ? (directQueryMatch || hasVisibleChild) : hasVisibleChild;
                        det.classList.toggle('hidden', !finalShow);
                        if (hasVisibleChild) det.open = true;
                    });

                    const visibleFiles = document.querySelectorAll('.file-row:not(.hidden)').length;
                    const noResultsEl = document.getElementById('noResults');
                    noResultsEl.classList.toggle('show', isFiltering && visibleFiles === 0);
                }
            """);
            sb.AppendLine("</script>");
            sb.AppendLine("</body>");
            sb.AppendLine("</html>");
            return sb.ToString();
        }

        private static void CollectExtensions(FileNode node, Dictionary<string, int> counts)
        {
            if (!node.IsDirectory)
            {
                string ext = string.IsNullOrEmpty(node.Extension) ? "(no-ext)" : node.Extension;
                counts[ext] = counts.TryGetValue(ext, out int c) ? c + 1 : 1;
                return;
            }
            foreach (var child in node.Children) CollectExtensions(child, counts);
        }

        private static void AppendHtmlNode(StringBuilder sb, FileNode node, int depth)
        {
            if (node.IsDirectory)
            {
                string encodedName = System.Net.WebUtility.HtmlEncode(node.Name);
                string encodedPath = System.Net.WebUtility.HtmlEncode(node.FullPath);
                bool isOpen = depth == 0;
                string safeJsPath = node.FullPath.Replace("\\", "\\\\").Replace("'", "\\'");

                sb.AppendLine($"  <details {(isOpen ? "open" : "")}>");
                sb.AppendLine($"    <summary data-search='{encodedName} {encodedPath}'>");
                sb.AppendLine("      <span class='chevron'><svg viewBox='0 0 16 16' width='14' height='14' fill='currentColor'><path d='M6 3l5 5-5 5V3z'/></svg></span>");
                sb.AppendLine("      <span class='icon folder-icon'><svg viewBox='0 0 24 24' width='19' height='19' fill='currentColor'><path d='M10 4H4a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-8l-2-2z'/></svg></span>");
                sb.AppendLine($"      <span class='folder-name'>{encodedName}</span>");
                sb.AppendLine($"      <span class='path-hint' title='{encodedPath}'>{encodedPath}</span>");
                sb.AppendLine("      <span class='actions'>");
                sb.AppendLine($"        <button class='action-btn' onclick=\"copyPath(this, '{safeJsPath}')\">Copy Path</button>");
                sb.AppendLine("      </span>");
                sb.AppendLine("    </summary>");
                sb.AppendLine("    <div class='tree-children'>");
                foreach (var child in node.Children) AppendHtmlNode(sb, child, depth + 1);
                sb.AppendLine("    </div>");
                sb.AppendLine("  </details>");
            }
            else
            {
                string encodedName = System.Net.WebUtility.HtmlEncode(node.Name);
                string encodedPath = System.Net.WebUtility.HtmlEncode(node.FullPath);
                string encodedExt = System.Net.WebUtility.HtmlEncode(node.Extension);
                string safeJsPath = node.FullPath.Replace("\\", "\\\\").Replace("'", "\\'");
                string safeJsName = node.Name.Replace("\\", "\\\\").Replace("'", "\\'");
                string fileColor = GetExtensionColor(node.Extension);

                sb.AppendLine($"    <div class='file-row' data-ext='{encodedExt}' data-search='{encodedName} {encodedPath}' data-match='1'>");
                sb.AppendLine("      <span class='chevron'></span>");
                sb.AppendLine($"      <span class='icon file-icon' style='--file-color:{fileColor}; color:{fileColor};'><svg viewBox='0 0 24 24' width='18' height='18' fill='currentColor'><path d='M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8l-6-6zm0 2.5L17.5 8H14V4.5zM8 13h8v2H8v-2zm0 4h8v2H8v-2zm0-8h4v2H8V9z'/></svg></span>");
                sb.AppendLine($"      <span class='file-name' style='color:{fileColor};'>{encodedName}</span>");
                sb.AppendLine($"      <span class='path-hint' title='{encodedPath}'>{encodedPath}</span>");
                sb.AppendLine("      <span class='actions'>");
                sb.AppendLine($"        <button class='action-btn' onclick=\"copyPath(this, '{safeJsPath}')\">Copy Path</button>");
                sb.AppendLine($"        <button class='action-btn' onclick=\"copyFileContent(this, '{safeJsPath}', '{safeJsName}')\">Copy Content</button>");
                sb.AppendLine($"        <button class='action-btn' onclick=\"openPreview(this, '{safeJsPath}', '{safeJsName}')\">Preview</button>");
                sb.AppendLine("      </span>");
                sb.AppendLine("    </div>");
            }
        }

        private static string GetExtensionColor(string ext)
        {
            return ext.ToLowerInvariant() switch
            {
                ".ts" or ".tsx" => "#58a6ff",
                ".vue" or ".nuxt" => "#42b883",
                ".js" or ".jsx" or ".mjs" or ".cjs" => "#facc15",
                ".json" or ".lock" => "#f59e0b",
                ".md" or ".txt" or ".mdx" => "#38bdf8",
                ".css" or ".scss" or ".sass" or ".less" => "#c084fc",
                ".html" or ".htm" => "#f97316",
                ".cs" or ".csproj" or ".sln" => "#a855f7",
                ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".ico" => "#f472b6",
                ".woff" or ".woff2" or ".ttf" or ".otf" or ".eot" => "#fb923c",
                ".env" or ".local" or ".prod" or "gitignore" => "#2dd4bf",
                ".yaml" or ".yml" or ".toml" or ".config" or ".ini" => "#2dd4bf",
                ".sh" or ".bash" or ".ps1" or ".bat" or ".cmd" => "#84cc16",
                _ => "#cbd5e1"
            };
        }
    }

    // پنجره کوچک شبیه Win+R برای وارد کردن مسیر
    public class PathPromptForm : Form
    {
        private readonly TextBox _txtPath;
        private readonly Label _lblError;

        public PathPromptForm()
        {
            Text = "RouteMapper Prompt";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(30, 32, 36);
            Size = new Size(600, 150);
            KeyPreview = true;

            var lblTitle = new Label
            {
                Text = "RouteMapper — مسیر فولدر پروژه را وارد کنید و Enter بزنید",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
                Location = new Point(18, 14),
                AutoSize = true
            };

            _txtPath = new TextBox
            {
                Location = new Point(18, 46),
                Width = 564,
                Font = new Font("Consolas", 11.5f),
                BackColor = Color.FromArgb(20, 22, 25),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };

            _lblError = new Label
            {
                Location = new Point(18, 82),
                Width = 564,
                Height = 22,
                ForeColor = Color.FromArgb(248, 81, 73),
                Font = new Font("Segoe UI", 9.5f),
                Text = ""
            };

            var lblHint = new Label
            {
                Text = "کلید میانبر: Win + Ctrl + R  |  Esc = بستن",
                ForeColor = Color.FromArgb(139, 148, 158),
                Font = new Font("Segoe UI", 9f),
                Location = new Point(18, 116),
                AutoSize = true
            };

            Controls.AddRange(new Control[] { lblTitle, _txtPath, _lblError, lblHint });

            Shown += (s, e) =>
            {
                NativeMethods.SetForegroundWindow(Handle);

                // اگر در کلیپ‌بورد مسیر معتبری بود، خودکار قرار بده
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string clip = Clipboard.GetText().Trim().Trim('"');
                        if (Directory.Exists(clip))
                            _txtPath.Text = clip;
                    }
                }
                catch { }

                _txtPath.Focus();
                _txtPath.SelectAll();
            };

            _txtPath.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    ProcessPath();
                }
                else if (e.KeyCode == Keys.Escape)
                {
                    Close();
                }
            };
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }
            if (keyData == Keys.Enter)
            {
                ProcessPath();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void ProcessPath()
        {
            string path = _txtPath.Text.Trim().Trim('"');
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                _lblError.Text = "مسیر معتبر نیست. یک فولدر موجود وارد کنید.";
                return;
            }

            Cursor = Cursors.WaitCursor;
            _txtPath.Enabled = false;

            if (RouteMapperCore.ScanAndGenerate(path, out string htmlPath, out _, out string error))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = htmlPath,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    _lblError.Text = "خطا در باز کردن مرورگر: " + ex.Message;
                    _txtPath.Enabled = true;
                    Cursor = Cursors.Default;
                    return;
                }

                Close();
            }
            else
            {
                _lblError.Text = "خطا: " + error;
                _txtPath.Enabled = true;
                Cursor = Cursors.Default;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(75, 85, 99), 1);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    // فرم مخفی برای دریافت پیام‌های Hotkey ویندوز
    public class HotkeyListenerForm : Form
    {
        public const int HOTKEY_ID = 0x9001;
        public event Action? HotkeyPressed;
        public string ActiveShortcutName { get; private set; } = string.Empty;

        public HotkeyListenerForm()
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-2000, -2000);
            Size = new Size(1, 1);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);

            // اول تلاش برای Win + Ctrl + R
            bool ok = NativeMethods.RegisterHotKey(Handle, HOTKEY_ID, NativeMethods.MOD_CONTROL | NativeMethods.MOD_WIN, (uint)Keys.R);
            if (ok)
            {
                ActiveShortcutName = "Win + Ctrl + R";
            }
            else
            {
                // اگر اشغال بود، fallback به Ctrl + Alt + R
                ok = NativeMethods.RegisterHotKey(Handle, HOTKEY_ID, NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, (uint)Keys.R);
                if (ok) ActiveShortcutName = "Ctrl + Alt + R";
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            NativeMethods.UnregisterHotKey(Handle, HOTKEY_ID);
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
            {
                HotkeyPressed?.Invoke();
            }
            base.WndProc(ref m);
        }
    }

    // کانتکست اصلی Tray
    public class TrayApplicationContext : ApplicationContext
    {
        private readonly NotifyIcon _trayIcon;
        private readonly HotkeyListenerForm _hotkeyForm;
        private PathPromptForm? _activePrompt;

        public TrayApplicationContext()
        {
            _hotkeyForm = new HotkeyListenerForm();
            _hotkeyForm.HotkeyPressed += ShowPrompt;

            var menu = new ContextMenuStrip();
            menu.Items.Add("ورود مسیر (میانبر جهانی)", null, (s, e) => ShowPrompt());
            menu.Items.Add("خروج", null, (s, e) => ExitApp());

            _trayIcon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "RouteMapper (آماده)",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) => ShowPrompt();

            string shortcutInfo = string.IsNullOrEmpty(_hotkeyForm.ActiveShortcutName)
                ? "میانبر ثبت نشد؛ از دابل‌کلیک روی آیکون استفاده کنید."
                : $"کلید میانبر: {_hotkeyForm.ActiveShortcutName}";

            _trayIcon.ShowBalloonTip(3000, "RouteMapper فعال شد", $"برای وارد کردن مسیر پروژه: {shortcutInfo}", ToolTipIcon.Info);
        }

        private void ShowPrompt()
        {
            if (_activePrompt != null && !_activePrompt.IsDisposed)
            {
                _activePrompt.Activate();
                return;
            }

            _activePrompt = new PathPromptForm();
            _activePrompt.FormClosed += (s, e) => _activePrompt = null;
            _activePrompt.Show();
        }

        private void ExitApp()
        {
            _trayIcon.Visible = false;
            _hotkeyForm.Close();
            _hotkeyForm.Dispose();
            ExitThread();
        }
    }

    internal static class NativeMethods
    {
        public const int WM_HOTKEY = 0x0312;
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_WIN = 0x0008;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            ApplicationConfiguration.Initialize();

            // اگر مسیر به عنوان آرگومان داده شد، مستقیم اسکن و HTML را باز کن
            if (args.Length > 0 && Directory.Exists(args[0]))
            {
                if (RouteMapperCore.ScanAndGenerate(args[0], out string htmlPath, out _, out _))
                {
                    Process.Start(new ProcessStartInfo { FileName = htmlPath, UseShellExecute = true });
                }
                return;
            }

            // اجرای برنامه در حالت پس‌زمینه (System Tray) با قابلیت Hotkey
            Application.Run(new TrayApplicationContext());
        }
    }
}