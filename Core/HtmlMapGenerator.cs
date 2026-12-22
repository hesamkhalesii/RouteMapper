using System.Reflection;
using System.Text.Json;
using System.Net;
using RouteMapper.Models;

namespace RouteMapper.Core;

public static class HtmlMapGenerator
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<string> Css = new(() => ReadAsset("RouteMapper.View.css"));
    private static readonly Lazy<string> Js = new(() => ReadAsset("RouteMapper.View.js"));

    private static string ReadAsset(string name)
    {
        using var stream = typeof(HtmlMapGenerator).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("Missing embedded viewer asset: " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string Generate(MapSnapshot snapshot, int livePort, bool watching)
    {
        // Default JSON encoder escapes HTML-sensitive characters in source content.
        string payload = JsonSerializer.Serialize(new { snapshot, livePort, watching }, JsonOptions);
        string title = WebUtility.HtmlEncode(snapshot.Entries.First(e => e.RelativePath.Length == 0).Name);
        return $$"""
        <!DOCTYPE html>
        <html lang="fa" dir="rtl">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>RouteMapper - {{title}}</title><style>{{Css.Value}}</style></head>
        <body>
        <header class="topbar">
          <div class="topbar-row"><strong class="title">🗺 RouteMapper - Project Structure</strong>
            <span class="root-path" id="rootPath"></span><span class="stats-badge" id="stats"></span>
            <span class="stats-badge live-off" id="liveBadge" role="status">Live Offline</span>
          </div>
          <div class="topbar-row">
            <input id="searchInput" type="search" class="search-input" placeholder="جستجوی نام فایل، پوشه یا پسوند" aria-label="جستجو">
            <button id="expandBtn">⊞ Expand All</button><button id="collapseBtn">⊟ Collapse All</button>
            <button id="copyMdBtn">📋 Copy Markdown (MD)</button>
            <button id="exportAiBtn" type="button" class="export-btn">Export All Files (AI)</button>
            <button id="reconnectBtn" type="button" disabled title="برقراری مجدد اتصال مستقیم به RouteMapper">↻ Reconnect Live</button>
          </div>
          <div class="topbar-row"><span>فیلتر فرمت:</span><button id="allBtn">All</button><button id="noneBtn">None</button><div id="chips" class="ext-filter-bar"></div></div>
        </header>
        <main class="main-area" id="mainArea"><div id="tree" class="tree-root"></div><div id="noResults" hidden>نتیجه‌ای پیدا نشد.</div></main>
        <div class="modal-backdrop" id="exportAiModal" hidden role="dialog" aria-modal="true" aria-labelledby="exportAiTitle">
          <div class="modal export-modal">
            <div class="modal-header"><strong id="exportAiTitle">Export All Files (AI)</strong>
              <button id="exportAiClose" type="button">✕</button></div>
            <div class="export-body">
              <p>خروجی مستقل از جستجو و فیلتر فعلی. برای عیب‌یابی کامل، Full Source Audit را انتخاب کنید؛ نقشه معنایی فقط گزیده‌های کد را نگه می‌دارد.</p>
              <label for="exportAiMode">نوع خروجی</label>
              <select id="exportAiMode"><option value="audit" selected>Full Source Audit — همه سورس اختصاصی (پیشنهادی)</option><option value="semantic">DeepSeek Free — نقشه منطق و ساختار (گزیده)</option><option value="map">نقشه فقط ساختار پروژه</option><option value="source">سورس کاملِ اختصاصی (بدون محدودیت مجموع حجم)</option></select>
              <div id="exportAiBudgetFields">
                <label for="exportAiCompanion">پروژه دوم (اختیاری، خروجی مشترک خودکار)</label>
                <button id="exportAiLoadProjects" type="button">فهرست پروژه‌های اسکن‌شده</button>
                <select id="exportAiCompanion"><option value="">فقط پروژه فعلی</option></select>
                <small id="exportAiCompanionHint">برای خروجی مشترک، ابتدا هر دو پروژه را در RouteMapper اسکن کنید؛ سپس پروژه دیگر را انتخاب کنید.</small>
                <label for="exportAiProjects">تعداد پروژه‌هایی که در یک گفتگوی AI ارسال می‌کنید</label>
                <input id="exportAiProjects" type="number" min="1" max="20" step="1" value="1" inputmode="numeric">
                <label for="exportAiBudget">بودجه مجموع پیوست‌ها (تخمینی)</label>
                <select id="exportAiBudget"><option value="60000">۶۰ KB — محتاطانه</option><option value="75000">۷۵ KB</option><option value="90000" selected>۹۰ KB — پیشنهادی آزما</option><option value="100000">۱۰۰ KB — آزمایشی</option><option value="150000">۱۵۰ KB — سفارشی (احتمال عبور از سقف وب)</option></select>
                <small id="exportAiBudgetHint">بودجه تجربی ۹۰ KB. هر پروژه را جداگانه با همین تنظیمات Export کنید و هر دو MD را در یک گفتگوی جدید ارسال کنید. سقف وب DeepSeek ثابت یا تضمین‌شده نیست.</small>
              </div>
              <small id="exportAiSourceHint" hidden>سورس اختصاصی فشرده می‌شود، اما ممکن است از محدودیت DeepSeek عبور کند. فاصلهٔ معنادار HTML و منطق کد حفظ می‌شوند.</small>
              <label for="exportAiCount">حداکثر تعداد فایل‌های Markdown</label>
              <input id="exportAiCount" type="number" min="1" max="1000" step="1" value="1" inputmode="numeric">
              <small>برنامه تعداد لازم را خودکار انتخاب می‌کند و از سقف عبور نمی‌کند. تعداد فایل‌ها ظرفیت کل مدل را افزایش نمی‌دهد.</small>
              <label class="export-map-option"><input id="exportAiIncludeMap" type="checkbox"> همراه با RouteMapper (نقشه فشرده)</label>
              <label class="export-map-option"><input id="exportAiExcludeBinaryMap" type="checkbox"> حذف مسیر تصاویر و باینری‌ها از نقشه</label>
              <label class="export-map-option"><input id="exportAiExcludeTests" type="checkbox"> حذف فایل‌ها و پوشه‌های تست از محتوای خروجی (اختیاری)</label>
              <label class="export-map-option"><input id="exportAiExcludeGenerated" type="checkbox" checked> حذف متادیتای تولیدشدهٔ اضافی</label>
              <label for="exportAiDirs">پوشه‌های مستثنای اضافی (با کاما)</label>
              <input id="exportAiDirs" type="text" placeholder="vendor, logs" maxlength="1000">
              <label for="exportAiExts">پسوندهای مستثنای اضافی (با کاما)</label>
              <input id="exportAiExts" type="text" placeholder=".log, .csv" maxlength="1000">
              <small>پوشه‌های build/dependency، فایل‌های باینری، Lockfile، Source Map و توزیع‌های شناخته‌شدهٔ عمومی (مانند Bootstrap) مستثنا هستند. فقط نام/نسخهٔ پکیج‌ها در نقشه می‌آید. نقشه منطق، بدنه‌های کوتاه و گزیده‌های دقیق شرط/محاسبه/دیتابیس را تا سقف بودجه نگه می‌دارد؛ سورس کامل نیست.</small>
              <progress id="exportAiProgress" hidden></progress>
              <div id="exportAiStatus" class="export-status" role="status" aria-live="polite"></div>
              <details id="exportAiDetails" hidden><summary>جزئیات فشرده‌سازی و فایل‌های حفظ‌شده</summary><pre id="exportAiReport" class="export-report"></pre></details>
              <div id="exportAiResult" class="export-path" hidden></div>
              <div class="export-actions"><button id="exportAiStart" type="button" class="export-btn">Export All Files</button>
                <button id="exportAiCancel" type="button" hidden>لغو Export</button>
                <button id="exportAiCopyPath" type="button" hidden>Copy Folder Path</button></div>
            </div>
          </div>
        </div>
        <div class="modal-backdrop" id="previewModal" hidden role="dialog" aria-modal="true" aria-labelledby="modalTitle">
          <div class="modal"><div class="modal-header"><span id="modalTitle" class="modal-title"></span>
            <div class="modal-actions"><button id="copyPreviewBtn">Copy Content</button><button id="closePreviewBtn">✕ Close</button></div></div>
            <div id="previewStatus" hidden></div><div class="modal-body" id="modalBody"><pre id="modalCode" class="code-view"></pre></div>
          </div>
        </div><div class="toast" id="toast" role="status"></div>
        <script id="route-data" type="application/json">{{payload}}</script>
        <script>{{Js.Value}}</script>
        </body></html>
        """;
    }
}
