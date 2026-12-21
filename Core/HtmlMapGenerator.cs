using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using RouteMapper.Models;

namespace RouteMapper.Core;

public static class HtmlMapGenerator
{
    public static string Generate(ScanResult scan, string markdownContent, int livePort = 0)
    {
        var extCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        CollectExtensions(scan.Root, extCounts);

        var jsonOpts = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string fileContentsJson = JsonSerializer.Serialize(scan.FileContents, jsonOpts).Replace("</", "<\\/");
        string markdownJson = JsonSerializer.Serialize(markdownContent, jsonOpts).Replace("</", "<\\/");
        int livePortSafe = livePort > 0 ? livePort : 0;

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang='fa' dir='rtl'>");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset='UTF-8'>");
        sb.AppendLine("<meta name='viewport' content='width=device-width, initial-scale=1.0'>");
        sb.AppendLine($"<title>RouteMapper - {System.Net.WebUtility.HtmlEncode(scan.Root.Name)}</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("""
            :root{--bg:#181818;--panel:#202124;--border:#3a3d41;--text:#d4d4d4;--muted:#8b949e;--accent:#3794ff;--folder:#e5c07b;--hover:#2c2f33}
            *{box-sizing:border-box}
            body{margin:0;background:var(--bg);color:var(--text);font-family:'Segoe UI',Tahoma,sans-serif;font-size:14px;height:100vh;display:flex;flex-direction:column;overflow:hidden}
            .topbar{background:var(--panel);border-bottom:1px solid var(--border);padding:14px 20px;display:flex;flex-direction:column;gap:12px;flex-shrink:0}
            .topbar-row{display:flex;align-items:center;gap:12px;flex-wrap:wrap}
            .title{font-size:18px;font-weight:700;color:#fff;margin-left:auto}
            .root-path{direction:ltr;font-family:Consolas,monospace;background:#141619;border:1px solid var(--border);padding:6px 12px;border-radius:6px;color:var(--accent);font-size:13px;max-width:55%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
            .stats-badge{background:#2b2f36;border:1px solid #444a54;padding:5px 14px;border-radius:999px;font-size:13px}
            .search-input{flex:1;min-width:220px;padding:9px 14px;border-radius:8px;border:1px solid var(--border);background:#141619;color:#fff;font-size:14px;outline:none}
            .toolbar-btn{background:#2d3138;color:#e5e7eb;border:1px solid #4b5563;border-radius:7px;padding:8px 16px;font-size:13.5px;font-weight:500;cursor:pointer;font-family:inherit}
            .toolbar-btn:hover{background:#3b424d;color:#fff}
            .ext-filter-bar{display:flex;align-items:center;gap:8px;flex-wrap:wrap;flex:1}
            .ext-chip{display:inline-flex;align-items:center;gap:6px;background:#262a30;border:1px solid #454c56;color:#cbd5e1;border-radius:999px;padding:5px 12px;font-size:12.5px;cursor:pointer;font-family:Consolas,monospace}
            .ext-chip.active{background:#143656;border-color:var(--dot-color,#3794ff);color:#fff;box-shadow:0 0 0 1px var(--dot-color,#3794ff) inset}
            .chip-dot{width:9px;height:9px;border-radius:50%;background:var(--dot-color,#94a3b8)}
            .main-area{flex:1;overflow:auto;padding:16px 20px 60px;direction:ltr}
            .tree-root{font-family:Consolas,'Segoe UI',monospace;font-size:14.5px;width:100%}
            details{margin:0;padding:0}
            details>summary{list-style:none;display:flex;align-items:center;gap:8px;padding:6px 10px;border-radius:6px;cursor:pointer;white-space:nowrap;width:100%}
            details>summary::-webkit-details-marker{display:none}
            details>summary:hover,.file-row:hover{background:var(--hover)}
            .tree-children{margin-left:20px;padding-left:12px;border-left:1px solid #34383e}
            .chevron{width:18px;height:18px;display:inline-flex;align-items:center;justify-content:center;color:#9ca3af;transition:transform .15s;flex-shrink:0}
            details[open]>summary .chevron{transform:rotate(90deg)}
            .icon{width:20px;height:20px;display:inline-flex;align-items:center;justify-content:center;flex-shrink:0}
            .folder-name{color:var(--folder);font-weight:600;flex-shrink:0}
            .file-row{display:flex;align-items:center;gap:8px;padding:6px 10px;border-radius:6px;white-space:nowrap;width:100%}
            .file-name{font-weight:500;flex-shrink:0}
            .path-hint{color:#6b7280;font-size:12.5px;margin-left:10px;direction:ltr;font-family:Consolas,monospace;flex:1 1 auto;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
            .actions{margin-left:auto;padding-left:16px;display:inline-flex;align-items:center;gap:8px;flex-shrink:0}
            .action-btn{background:#2d323a;color:#e2e8f0;border:1px solid #4b5563;border-radius:6px;padding:4px 12px;font-size:12.5px;cursor:pointer;font-family:inherit;white-space:nowrap}
            .action-btn:hover{background:#094771;border-color:#3794ff;color:#fff}
            .hidden{display:none!important}
            .no-results{display:none;text-align:center;color:var(--muted);padding:40px;font-size:15px}
            .no-results.show{display:block}
            .modal-backdrop{position:fixed;inset:0;background:rgba(0,0,0,.7);display:none;align-items:center;justify-content:center;z-index:1000;padding:24px}
            .modal-backdrop.open{display:flex}
            .modal{background:#1e2024;border:1px solid #4b5563;border-radius:10px;width:min(1020px,95vw);height:min(82vh,760px);display:flex;flex-direction:column;overflow:hidden}
            .modal-header{background:#272b30;padding:14px 18px;border-bottom:1px solid var(--border);display:flex;justify-content:space-between;gap:12px}
            .modal-title{color:#fff;font-weight:600;direction:ltr;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
            .modal-body{flex:1;overflow:auto;background:#141619;padding:16px}
            .code-view{margin:0;font-family:Consolas,monospace;font-size:13.5px;color:#e2e8f0;direction:ltr;white-space:pre}
            .toast{position:fixed;bottom:24px;left:24px;background:#094771;border:1px solid #3794ff;color:#fff;padding:10px 18px;border-radius:8px;font-size:14px;opacity:0;pointer-events:none;transition:opacity .2s;z-index:2000}
            .toast.show{opacity:1}
        """);
        sb.AppendLine("</style></head><body>");

        // نوار بالا
        sb.AppendLine("<div class='topbar'>");
        sb.AppendLine("<div class='topbar-row'>");
        sb.AppendLine("<div class='title'>🗺️ RouteMapper - Project Structure</div>");
        sb.AppendLine($"<div class='root-path' title='{System.Net.WebUtility.HtmlEncode(scan.RootPath)}'>{System.Net.WebUtility.HtmlEncode(scan.RootPath)}</div>");
        sb.AppendLine($"<div class='stats-badge'>Folders: <b>{scan.FolderCount}</b></div>");
        sb.AppendLine($"<div class='stats-badge'>Files: <b>{scan.FileCount}</b></div>");
        sb.AppendLine("<span id='liveBadge' class='stats-badge' style='background:#3b1d1d;border-color:#f87171;color:#fee2e2'>🔴 Live Offline</span>");
        sb.AppendLine("</div>");

        sb.AppendLine("<div class='topbar-row'>");
        sb.AppendLine("<input id='searchInput' class='search-input' placeholder='جستجو...' oninput='applyFilters()'>");
        sb.AppendLine("<button class='toolbar-btn' onclick='expandAll()'>⊞ Expand All</button>");
        sb.AppendLine("<button class='toolbar-btn' onclick='collapseAll()'>⊟ Collapse All</button>");
        sb.AppendLine("<button class='toolbar-btn' onclick='copyMarkdown()'>📋 Copy Markdown (MD)</button>");
        sb.AppendLine("<label class='toolbar-btn' title='پشتیبان در صورت خاموش بودن سرور Live'><input type='checkbox' id='autoReloadChk' onchange='toggleAutoReload(this)'> Auto Reload (5s Fallback)</label>");
        sb.AppendLine("</div>");

        sb.AppendLine("<div class='topbar-row'><span class='ext-label'>فیلتر فرمت:</span>");
        sb.AppendLine("<button class='toolbar-btn' onclick='setAllExtensions(true)'>All</button>");
        sb.AppendLine("<button class='toolbar-btn' onclick='setAllExtensions(false)'>None</button>");
        sb.AppendLine("<div class='ext-filter-bar'>");

        foreach (var kv in extCounts.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            string ext = System.Net.WebUtility.HtmlEncode(kv.Key);
            sb.AppendLine($"<span class='ext-chip active' data-ext='{ext}' style='--dot-color:{GetColor(kv.Key)}' onclick='toggleExtension(this)'><span class='chip-dot'></span>{ext} ({kv.Value})</span>");
        }

        sb.AppendLine("</div></div></div>");

        // درخت
        sb.AppendLine("<div class='main-area'><div class='tree-root'>");
        AppendNode(sb, scan.Root, 0);
        sb.AppendLine("</div><div class='no-results' id='noResults'>نتیجه‌ای پیدا نشد.</div></div>");

        // Modal پیش‌نمایش
        sb.AppendLine("<div class='modal-backdrop' id='previewModal'><div class='modal'>");
        sb.AppendLine("<div class='modal-header'><div class='modal-title' id='modalTitle'></div>");
        sb.AppendLine("<div style='display:flex;gap:10px'><button class='toolbar-btn' onclick='copyCurrentPreviewContent()'>Copy Content</button><button class='toolbar-btn' onclick='closePreview()'>✕ Close</button></div></div>");
        sb.AppendLine("<div class='modal-body'><pre class='code-view' id='modalCode'></pre></div></div></div>");
        sb.AppendLine("<div class='toast' id='toast'></div>");

        // اسکریپت
        sb.AppendLine("<script>");
        sb.AppendLine($"const FILE_CONTENTS = {fileContentsJson};");
        sb.AppendLine($"const MARKDOWN_CONTENT = {markdownJson};");
        sb.AppendLine($"const LIVE_PORT = {livePortSafe};");
        sb.AppendLine("""
            let currentPreviewPath = null, autoReloadTimer = null, liveSource = null;

            function showToast(m){const t=document.getElementById('toast');t.textContent=m;t.classList.add('show');clearTimeout(window.__tt);window.__tt=setTimeout(()=>t.classList.remove('show'),2000);}
            function copyText(t,m){if(navigator.clipboard&&navigator.clipboard.writeText){navigator.clipboard.writeText(t).then(()=>showToast(m));}else{const a=document.createElement('textarea');a.value=t;document.body.appendChild(a);a.select();document.execCommand('copy');a.remove();showToast(m);}}
            function copyMarkdown(){copyText(MARKDOWN_CONTENT,'محتوای RouteMap.md کپی شد.');}
            function copyPath(b,p){event.stopPropagation();copyText(p,'مسیر کپی شد');}
            function copyFileContent(b,p,n){event.stopPropagation();if(!(p in FILE_CONTENTS)){showToast('باینری یا بزرگ‌تر از 200KB');return;}copyText(FILE_CONTENTS[p],'محتوا کپی شد: '+n);}
            function openPreview(b,p,n){event.stopPropagation();currentPreviewPath=p;document.getElementById('modalTitle').textContent=n+' — '+p;const c=document.getElementById('modalCode');c.textContent=(p in FILE_CONTENTS)?FILE_CONTENTS[p]:'[باینری یا بیش از 200KB]';document.getElementById('previewModal').classList.add('open');}
            function closePreview(){document.getElementById('previewModal').classList.remove('open');currentPreviewPath=null;}
            function copyCurrentPreviewContent(){if(currentPreviewPath&&currentPreviewPath in FILE_CONTENTS)copyText(FILE_CONTENTS[currentPreviewPath],'کپی شد');}
            document.getElementById('previewModal').addEventListener('click',e=>{if(e.target===e.currentTarget)closePreview();});
            document.addEventListener('keydown',e=>{if(e.key==='Escape')closePreview();});

            function expandAll(){document.querySelectorAll('details').forEach(d=>{if(!d.classList.contains('hidden'))d.open=true;});saveState();}
            function collapseAll(){document.querySelectorAll('details').forEach(d=>d.open=false);saveState();}
            function toggleExtension(c){c.classList.toggle('active');applyFilters();saveState();}
            function setAllExtensions(a){document.querySelectorAll('.ext-chip').forEach(c=>c.classList.toggle('active',a));applyFilters();saveState();}

            function applyFilters(){
                const q=document.getElementById('searchInput').value.trim().toLowerCase();
                const chips=document.querySelectorAll('.ext-chip');
                const active=new Set();document.querySelectorAll('.ext-chip.active').forEach(c=>active.add(c.dataset.ext));
                const filtering=q.length>0||active.size!==chips.length;
                document.querySelectorAll('.file-row').forEach(r=>{
                    const ok=active.has(r.dataset.ext||'')&&(!q||(r.dataset.search||'').toLowerCase().includes(q));
                    r.classList.toggle('hidden',filtering&&!ok);r.dataset.match=ok?'1':'0';
                });
                Array.from(document.querySelectorAll('details')).reverse().forEach(d=>{
                    if(!filtering){d.classList.remove('hidden');return;}
                    const s=d.querySelector(':scope>summary');const direct=q&&(s?.dataset.search||'').toLowerCase().includes(q);
                    const cc=d.querySelector(':scope>.tree-children');let has=false;
                    if(cc){cc.querySelectorAll(':scope>.file-row').forEach(r=>{if(r.dataset.match==='1')has=true;});cc.querySelectorAll(':scope>details').forEach(cd=>{if(!cd.classList.contains('hidden'))has=true;});}
                    d.classList.toggle('hidden',!(direct||has));if(has)d.open=true;
                });
                document.getElementById('noResults').classList.toggle('show',filtering&&document.querySelectorAll('.file-row:not(.hidden)').length===0);
            }

            function stateKey(){return 'rm_state_'+location.pathname;}
            function saveState(){try{const open=Array.from(document.querySelectorAll('details[data-path]')).filter(d=>d.open).map(d=>d.dataset.path);const exts=Array.from(document.querySelectorAll('.ext-chip.active')).map(c=>c.dataset.ext);localStorage.setItem(stateKey(),JSON.stringify({open,exts,q:document.getElementById('searchInput').value,ar:document.getElementById('autoReloadChk').checked}));}catch{}}
            function restoreState(){try{const raw=localStorage.getItem(stateKey());if(!raw)return;const st=JSON.parse(raw);if(Array.isArray(st.exts)){const set=new Set(st.exts);document.querySelectorAll('.ext-chip').forEach(c=>c.classList.toggle('active',set.has(c.dataset.ext)));}if(st.q)document.getElementById('searchInput').value=st.q;if(Array.isArray(st.open)){const os=new Set(st.open);document.querySelectorAll('details[data-path]').forEach(d=>d.open=os.has(d.dataset.path));}if(st.ar){document.getElementById('autoReloadChk').checked=true;startAutoReload();}if(st.q||st.exts)applyFilters();}catch{}}

            function startAutoReload(){if(autoReloadTimer)clearInterval(autoReloadTimer);autoReloadTimer=setInterval(()=>{saveState();location.reload();},5000);}
            function stopAutoReload(){if(autoReloadTimer)clearInterval(autoReloadTimer);autoReloadTimer=null;}
            function toggleAutoReload(c){c.checked?startAutoReload():stopAutoReload();saveState();}

            // ====== اتصال لحظه‌ای به سرور Live با SSE ======
            function updateLiveBadge(connected){
                const b=document.getElementById('liveBadge');
                if(!b)return;
                if(connected){
                    b.textContent='🟢 Live Connected (Push)';
                    b.style.background='#143d2b';
                    b.style.borderColor='#2dd4bf';
                    b.style.color='#d1fae5';
                }else{
                    b.textContent='🔴 Live Offline';
                    b.style.background='#3b1d1d';
                    b.style.borderColor='#f87171';
                    b.style.color='#fee2e2';
                }
            }

            function connectLivePush(){
                if(!LIVE_PORT){updateLiveBadge(false);return;}
                try{
                    liveSource=new EventSource('http://127.0.0.1:'+LIVE_PORT+'/events');
                    liveSource.onopen=()=>updateLiveBadge(true);
                    liveSource.onerror=()=>updateLiveBadge(false);
                    liveSource.onmessage=(e)=>{
                        try{
                            const msg=JSON.parse(e.data);
                            if(msg.type==='connected'){
                                updateLiveBadge(true);
                            }else if(msg.type==='reload'){
                                updateLiveBadge(true);
                                saveState();
                                location.reload();
                            }
                        }catch{}
                    };
                }catch{
                    updateLiveBadge(false);
                }
            }

            document.querySelectorAll('details[data-path]').forEach(d=>d.addEventListener('toggle',saveState));
            document.getElementById('searchInput').addEventListener('input',saveState);
            window.addEventListener('beforeunload',saveState);

            restoreState();
            connectLivePush();
        """);
        sb.AppendLine("</script></body></html>");
        return sb.ToString();
    }

    private static void CollectExtensions(FileNode n, Dictionary<string, int> c)
    {
        if (!n.IsDirectory)
        {
            string e = string.IsNullOrEmpty(n.Extension) ? "(no-ext)" : n.Extension;
            c[e] = c.TryGetValue(e, out var v) ? v + 1 : 1;
            return;
        }
        foreach (var ch in n.Children) CollectExtensions(ch, c);
    }

    private static void AppendNode(StringBuilder sb, FileNode node, int depth)
    {
        if (node.IsDirectory)
        {
            string name = System.Net.WebUtility.HtmlEncode(node.Name);
            string path = System.Net.WebUtility.HtmlEncode(node.FullPath);
            string js = node.FullPath.Replace("\\", "\\\\").Replace("'", "\\'");
            sb.AppendLine($"<details data-path='{path}' {(depth == 0 ? "open" : "")}><summary data-search='{name} {path}'>");
            sb.AppendLine("<span class='chevron'><svg viewBox='0 0 16 16' width='14' height='14' fill='currentColor'><path d='M6 3l5 5-5 5V3z'/></svg></span>");
            sb.AppendLine("<span class='icon'>📁</span>");
            sb.AppendLine($"<span class='folder-name'>{name}</span><span class='path-hint' title='{path}'>{path}</span>");
            sb.AppendLine($"<span class='actions'><button class='action-btn' onclick=\"copyPath(this,'{js}')\">Copy Path</button></span></summary>");
            sb.AppendLine("<div class='tree-children'>");
            foreach (var ch in node.Children) AppendNode(sb, ch, depth + 1);
            sb.AppendLine("</div></details>");
        }
        else
        {
            string name = System.Net.WebUtility.HtmlEncode(node.Name);
            string path = System.Net.WebUtility.HtmlEncode(node.FullPath);
            string ext = System.Net.WebUtility.HtmlEncode(node.Extension);
            string color = GetColor(node.Extension);
            string jsPath = node.FullPath.Replace("\\", "\\\\").Replace("'", "\\'");
            string jsName = node.Name.Replace("\\", "\\\\").Replace("'", "\\'");
            sb.AppendLine($"<div class='file-row' data-ext='{ext}' data-search='{name} {path}' data-match='1'>");
            sb.AppendLine("<span class='chevron'></span>");
            sb.AppendLine($"<span class='icon' style='color:{color}'>📄</span>");
            sb.AppendLine($"<span class='file-name' style='color:{color}'>{name}</span>");
            sb.AppendLine($"<span class='path-hint' title='{path}'>{path}</span>");
            sb.AppendLine("<span class='actions'>");
            sb.AppendLine($"<button class='action-btn' onclick=\"copyPath(this,'{jsPath}')\">Copy Path</button>");
            sb.AppendLine($"<button class='action-btn' onclick=\"copyFileContent(this,'{jsPath}','{jsName}')\">Copy Content</button>");
            sb.AppendLine($"<button class='action-btn' onclick=\"openPreview(this,'{jsPath}','{jsName}')\">Preview</button>");
            sb.AppendLine("</span></div>");
        }
    }

    private static string GetColor(string ext) => ext.ToLowerInvariant() switch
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
        ".env" or ".local" or ".prod" or "gitignore" or ".yaml" or ".yml" or ".toml" or ".config" or ".ini" => "#2dd4bf",
        ".sh" or ".bash" or ".ps1" or ".bat" or ".cmd" => "#84cc16",
        _ => "#cbd5e1"
    };
}