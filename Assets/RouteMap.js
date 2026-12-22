(function () {
  'use strict';
  const keyOf = p => String(p || '').toLowerCase();
  const parentOf = p => { const i = p.lastIndexOf('/'); return i < 0 ? '' : p.slice(0, i); };
  const sameEntry = (a,b) => !!a && !!b && a.relativePath === b.relativePath && a.name === b.name &&
    a.isDirectory === b.isDirectory && a.extension === b.extension && a.status === b.status && a.size === b.size && a.content === b.content;
  const sameRow = (a,b) => !!a && !!b && a.relativePath === b.relativePath && a.name === b.name &&
    a.isDirectory === b.isDirectory && a.extension === b.extension && a.status === b.status;

  class TreeModel {
    constructor(snapshot) {
      this.rootPath = snapshot.rootPath;
      this.projectId = snapshot.projectId;
      this.epoch = snapshot.epoch;
      this.revision = snapshot.revision;
      this.stats = snapshot.stats;
      this.entries = new Map();
      this.children = new Map();
      this.extensions = new Map();
      for (const e of snapshot.entries) this.put(e);
    }
    get(key) { return this.entries.get(keyOf(key)); }
    addExt(e, delta) {
      if (e.isDirectory) return;
      const n = (this.extensions.get(e.extension) || 0) + delta;
      if (n > 0) this.extensions.set(e.extension, n); else this.extensions.delete(e.extension);
    }
    put(e) {
      const k = keyOf(e.relativePath), old = this.entries.get(k);
      if (old) this.addExt(old, -1);
      this.entries.set(k, e);
      this.addExt(e, 1);
      if (k) {
        const parent = keyOf(parentOf(e.relativePath));
        if (!this.children.has(parent)) this.children.set(parent, new Set());
        this.children.get(parent).add(k);
      }
    }
    remove(k) {
      k = keyOf(k);
      const old = this.entries.get(k);
      if (!old) return;
      this.addExt(old, -1);
      this.entries.delete(k);
      if (k) {
        const parent = keyOf(parentOf(old.relativePath)), siblings = this.children.get(parent);
        if (siblings) { siblings.delete(k); if (!siblings.size) this.children.delete(parent); }
      }
      // Child mutations are supplied explicitly by the server, including removed subtrees.
    }
    list(parent) {
      const keys = this.children.get(keyOf(parent)) || [];
      return [...keys].map(k => this.entries.get(k)).filter(Boolean)
        .sort((a,b) => Number(b.isDirectory)-Number(a.isDirectory) || a.name.localeCompare(b.name,undefined,{sensitivity:'base',numeric:true}));
    }
    apply(update) {
      const changed = new Set(), parents = new Set();
      if (!update.active) return {changed,parents};
      let removals = update.removed || [], upserts = update.entries || [];
      if (update.full) {
        const incoming = new Map(upserts.map(e => [keyOf(e.relativePath), e]));
        removals = [...this.entries.keys()].filter(k => !incoming.has(k));
        upserts = upserts.filter(e => !sameEntry(this.get(e.relativePath),e));
      }
      for (const path of removals) {
        const k = keyOf(path), old = this.get(k);
        if (!old) continue;
        parents.add(keyOf(parentOf(old.relativePath)));
        changed.add(k);
        this.remove(k);
      }
      for (const e of upserts) {
        const k = keyOf(e.relativePath), old = this.get(k);
        if (sameEntry(old,e)) continue;
        if (!sameRow(old,e)) parents.add(keyOf(parentOf(e.relativePath)));
        changed.add(k);
        this.put(e);
      }
      this.epoch = update.epoch;
      this.revision = update.revision;
      this.stats = update.stats || this.stats;
      return {changed,parents};
    }
  }

  class ExtFilter {
    constructor(raw) {
      this.mode = raw && raw.mode === 'none' ? 'none' : 'all';
      this.exceptions = new Set(raw && Array.isArray(raw.exceptions) ? raw.exceptions : []);
    }
    has(ext) { return this.mode === 'all' ? !this.exceptions.has(ext) : this.exceptions.has(ext); }
    toggle(ext) { if (this.exceptions.has(ext)) this.exceptions.delete(ext); else this.exceptions.add(ext); }
    setAll(enabled) { this.mode = enabled ? 'all' : 'none'; this.exceptions.clear(); }
    saved() { return {mode:this.mode,exceptions:[...this.exceptions]}; }
  }

  function queryMatcher(query, model) {
    const raw = query.trim().toLowerCase(), q = raw.replace(/^\./,'');
    if (!raw) return {format:false, match:()=>true};
    const exact = model.extensions.has(q);
    const format = exact || raw.startsWith('.');
    // Exact extension search matches cs but never csproj. Prefix is allowed only if no exact extension exists.
    if (format) return {format:true, match:e=>!e.isDirectory && (exact ? e.extension===q : e.extension.startsWith(q))};
    return {format:false, match:e=>(e.name+' '+e.relativePath+' '+e.extension).toLowerCase().includes(raw)};
  }

  function computeVisible(model, filter, query) {
    const raw = query.trim();
    const filtered = !!raw || [...model.extensions.keys()].some(e=>!filter.has(e));
    if (!filtered) return null;
    const matcher = queryMatcher(query,model), result = new Set(['']);
    function include(k) {
      for (;;) {
        if (result.has(k)) break;
        result.add(k);
        if (!k) break;
        k = keyOf(parentOf(k));
      }
    }
    for (const [k,e] of model.entries) {
      if (e.isDirectory) {
        if (raw && !matcher.format && matcher.match(e)) include(k);
      } else if (filter.has(e.extension) && matcher.match(e)) include(k);
    }
    return result;
  }

  // One EventSource for the lifetime of a live page. No fetch/polling is used for sync.
  // Browser-native indefinite reconnect is explicitly disabled on error by closing the source.
  class SyncClient {
    constructor({base, model, eventSource, onUpdate, onStatus, setTimer, clearTimer,
      retryDelays=[1000,2000,4000,8000,16000], handshakeTimeout=45000,
      heartbeatTimeout=45000, stableAfter=30000, now=()=>Date.now()}) {
      Object.assign(this,{base,model,eventSource,onUpdate,onStatus,setTimer,clearTimer,
        retryDelays,handshakeTimeout,heartbeatTimeout,stableAfter,now});
      this.source=null; this.retryTimer=null; this.watchdog=null; this.connectedSince=null;
      this.closed=true; this.connected=false; this.active=false; this.watching=false;
      this.phase='idle'; this.attempts=0; this.generation=0; this.requireFull=false;
      this.reason='';
    }
    status() {
      this.onStatus({phase:this.phase,connected:this.connected,active:this.active,
        watching:this.watching,attempt:this.attempts,maxRetries:this.retryDelays.length,
        canReconnect:!!this.base && this.phase!=='connected' && this.phase!=='connecting',
        reason:this.reason});
    }
    cancelTimer(field) {
      if(this[field]!==null){this.clearTimer(this[field]);this[field]=null;}
    }
    closeSource() {
      // Invalidate queued events from the old EventSource before closing it.
      this.generation++;
      const source=this.source;this.source=null;
      if(source){source.onopen=null;source.onmessage=null;source.onerror=null;try{source.close();}catch(_){}}
      this.cancelTimer('watchdog');this.connectedSince=null;
      this.connected=false;
    }
    start() {
      if (!this.closed) return; // page lifecycle or repeated start cannot create extra sockets.
      if (!this.base) { this.phase='offline';this.reason='No live server configured';this.status();return; }
      this.closed=false;this.attempts=0;this.connect();
    }
    snapshotOnly() {
      this.close();
      this.phase='idle';this.reason='Offline snapshot; use Reconnect Live to connect.';this.status();
    }
    reconnect() {
      if(!this.base)return;
      this.cancelTimer('retryTimer');
      this.closeSource();this.closed=false;this.attempts=0;this.connect();
    }
    connect() {
      if(this.closed||!this.base||this.source)return;
      this.cancelTimer('retryTimer');
      const generation=++this.generation;
      const params=new URLSearchParams({v:"3",project:this.model.projectId,
        epoch:this.requireFull?'':this.model.epoch,
        since:String(this.requireFull?-1:this.model.revision)});
      this.phase='connecting';this.reason='';this.status();
      try {
        const source=this.eventSource(this.base+'/events?'+params.toString());
        this.source=source;
        const current=()=>!this.closed&&this.generation===generation&&this.source===source;
        source.onopen=()=>{ // HTTP 200 alone is not a successful sync handshake.
          if(current()){this.phase='connecting';this.status();}
        };
        source.onmessage=event=>{if(current())this.receive(event,generation);};
        source.onerror=()=>{if(current())this.fail('SSE connection interrupted');};
        this.armWatchdog(generation,this.handshakeTimeout);
      } catch(error) {
        this.fail('Unable to open SSE stream');
      }
    }
    armWatchdog(generation,delay) {
      this.cancelTimer('watchdog');
      this.watchdog=this.setTimer(()=>{
        this.watchdog=null;
        if(!this.closed&&generation===this.generation)this.fail('No SSE handshake/heartbeat received');
      },delay);
    }
    receive(event,generation) {
      try {
        const frame=JSON.parse(event.data);
        if(!frame||frame.projectId!==this.model.projectId)throw new Error('Unexpected project');
        if(frame.type==='heartbeat'){
          if(this.connected){this.armWatchdog(generation,this.heartbeatTimeout);this.markStableActivity();}
          return;
        }
        if(frame.type!=='update')throw new Error('Unknown SSE frame');
        const update=frame.update;
        if(!update||typeof update.active!=='boolean'||typeof update.watching!=='boolean'||
          typeof update.full!=='boolean'||!Array.isArray(update.entries)||!Array.isArray(update.removed))
          throw new Error('Invalid map update');
        if(update.active){
          if(typeof update.epoch!=='string'||!Number.isSafeInteger(update.revision)||update.revision<1)
            throw new Error('Invalid map revision');
          if(update.full){
            if(!update.entries.some(e=>e&&e.relativePath===''&&e.isDirectory))throw new Error('Missing root');
          }else{
            // The server explicitly states the base revision. Never apply a partial delta to the wrong tree.
            if(this.requireFull||update.epoch!==this.model.epoch||update.fromRevision!==this.model.revision||
              update.revision<this.model.revision||
              (update.revision===this.model.revision&&(update.entries.length||update.removed.length)))
              throw new Error('Delta does not match local revision');
          }
          if(update.entries.some(e=>!e||typeof e.relativePath!=='string'||typeof e.name!=='string'||
            typeof e.isDirectory!=='boolean'||typeof e.extension!=='string'||typeof e.status!=='string'||
            !(e.content===null||typeof e.content==='string'))||
            update.removed.some(path=>typeof path!=='string'))throw new Error('Malformed entry');

          if(update.full||update.revision!==this.model.revision){
            // If rendering broke during an earlier update, a full snapshot also repairs DOM state.
            this.onUpdate(update,{repair:this.requireFull});
            if(this.model.epoch!==update.epoch||this.model.revision!==update.revision)
              throw new Error('Viewer did not commit the revision');
          }
          this.requireFull=false;
        }
        this.active=update.active;this.watching=update.watching;
        const first=!this.connected;
        this.connected=true;this.phase='connected';this.reason='';
        this.armWatchdog(generation,this.heartbeatTimeout);
        if(first)this.connectedSince=this.now();
        else this.markStableActivity();
        this.status();
      }catch(error){
        this.requireFull=true;
        this.fail('Unable to apply SSE update: '+(error&&error.message?error.message:'invalid message'));
      }
    }
    markStableActivity() {
      // Reset the budget only on confirmed traffic after a stable interval, never
      // merely because an open but silent socket waited 30 seconds.
      if(this.connectedSince!==null&&this.now()-this.connectedSince>=this.stableAfter&&this.attempts!==0){
        this.attempts=0;this.status();
      }
    }
    fail(reason) {
      if(this.closed)return;
      this.closeSource();
      this.cancelTimer('retryTimer');
      this.reason=reason;
      if(this.attempts>=this.retryDelays.length){
        this.phase='offline';this.status();return;
      }
      const delay=this.retryDelays[this.attempts++];
      this.phase='retrying';this.status();
      this.retryTimer=this.setTimer(()=>{
        this.retryTimer=null;
        if(!this.closed)this.connect();
      },delay);
    }
    close() {
      this.closed=true;
      this.cancelTimer('retryTimer');
      this.closeSource();
      this.phase='idle';
    }
  }

  // The actual browser and Node smoke tests run the same model, filters and sync logic.
  if (typeof module !== 'undefined' && module.exports)
    module.exports = { TreeModel, ExtFilter, queryMatcher, computeVisible, SyncClient, keyOf, parentOf };
  if (typeof document === 'undefined') return;

  const initial = JSON.parse(document.getElementById('route-data').textContent);
  const model = new TreeModel(initial.snapshot);
  const $ = id => document.getElementById(id);
  const stateKey = 'routemapper.v2.'+model.projectId;
  let stored = {};
  try { stored=JSON.parse(localStorage.getItem(stateKey)||'{}')||{}; } catch (_) {}
  const filter = new ExtFilter(stored.filter);
  const openKeys = new Set(Array.isArray(stored.open) ? stored.open.map(keyOf) : ['']);
  $('searchInput').value = typeof stored.query === 'string' ? stored.query : '';
  const nodes = new Map();
  const filterCollapsed = new Set();
  let visible=null, previewKey=null, toastTimer=null, queryTimer=null, saveTimer=null, expansion=0;
  let extSignature=null, lastStatsText=null;
  const element=(tag,cls,text)=>{const e=document.createElement(tag);if(cls)e.className=cls;if(text!==undefined)e.textContent=text;return e;};
  const action=(title,callback)=>{const b=element('button','action-btn',title);b.type='button';b.addEventListener('click',e=>{e.preventDefault();e.stopPropagation();callback();});return b;};
  const isHttp=location.protocol==='http:' || location.protocol==='https:';
  const base=isHttp ? location.origin : initial.livePort > 0 ? 'http://127.0.0.1:'+initial.livePort : null;

  function fullPath(e) {
    if (!e.relativePath) return model.rootPath;
    const win=/^[a-z]:|^\\\\/i.test(model.rootPath);
    const sep=win?'\\':'/';
    return model.rootPath.replace(/[\\/]$/,'')+sep+e.relativePath.replace(/\//g,sep);
  }
  function saveState(immediately=false) {
    const save=()=>{try{localStorage.setItem(stateKey,JSON.stringify({open:[...openKeys],filter:filter.saved(),query:$('searchInput').value}));}catch(_){}};
    clearTimeout(saveTimer);
    if(immediately) save(); else saveTimer=setTimeout(save,180);
  }
  function toast(message) {
    $('toast').textContent=message;
    $('toast').classList.add('show');
    clearTimeout(toastTimer);
    toastTimer=setTimeout(()=>$('toast').classList.remove('show'),2500);
  }
  async function copyText(text,message) {
    try {
      if(navigator.clipboard && navigator.clipboard.writeText) {
        try { await navigator.clipboard.writeText(text); toast(message); return; } catch (_) {}
      }
      const box=element('textarea');box.value=text;box.style.position='fixed';box.style.opacity='0';document.body.appendChild(box);
      box.focus();box.select();
      let ok=false;
      try { ok=document.execCommand('copy'); } finally { box.remove(); }
      if(!ok) throw new Error('Clipboard rejected');
      toast(message);
    } catch (_) { toast('کپی انجام نشد؛ دسترسی Clipboard را بررسی کنید.'); }
  }
  function statusText(entry) {
    if (!entry) return 'فایل حذف شده یا در دسترس نیست.';
    return ({large:'فایل بزرگ‌تر از ۲۰۰ کیلوبایت است.',binary:'فایل باینری است.',link:'لینک یا Junction دنبال نمی‌شود.',unreadable:'خواندن فایل ممکن نبود.',budget:'سقف حافظه محتوای فایل‌ها پر شده است.'})[entry.status]||'';
  }
  function copyEntry(k) {
    const e=model.get(k);
    if(!e || e.content===null) { toast(statusText(e)||'محتوا در دسترس نیست.');return; }
    copyText(e.content,'محتوا کپی شد: '+e.name);
  }
  function showPreview(k) {
    previewKey=k;
    $('previewModal').hidden=false;
    refreshPreview(true);
    $('closePreviewBtn').focus();
  }
  function refreshPreview(resetScroll=false) {
    if(previewKey===null)return;
    const e=model.get(previewKey), body=$('modalBody');
    const top=resetScroll?0:body.scrollTop,left=resetScroll?0:body.scrollLeft;
    $('modalTitle').textContent=e?e.name+' — '+fullPath(e):'فایل حذف شده است';
    const message=statusText(e);
    $('previewStatus').hidden=!message;
    $('previewStatus').textContent=message;
    $('modalCode').textContent=e&&e.content!==null?e.content:'';
    $('copyPreviewBtn').disabled=!e||e.content===null;
    body.scrollTop=top;body.scrollLeft=left;
  }
  function closePreview(){ $('previewModal').hidden=true;previewKey=null; }

  async function copyMarkdown() {
    if(!base){toast('برای کپی خود فایل MD باید RouteMapper فعال باشد.');return;}
    const btn=$('copyMdBtn');btn.disabled=true;
    try {
      const response=await fetch(base+'/copy-md?project='+encodeURIComponent(model.projectId)+'&folder='+encodeURIComponent(model.rootPath),{method:'POST',cache:'no-store'});
      const data=await response.json();
      if(!response.ok||!data.ok)throw new Error('Clipboard failed');
      toast('فایل RouteMap.md در کلیپ‌بورد ویندوز کپی شد.');
    }catch(_){toast('کپی فایل MD انجام نشد. برنامه و دسترسی کلیپ‌بورد را بررسی کنید.');}
    finally{btn.disabled=false;}
  }

  // Export is an explicit user operation: one POST streamed to completion.
  // Never poll, start a timer, or reload the project to generate export output.
  let exportController=null,exportFolder='';
  let projectListLoading=false;
  function syncExportOptions(running=false){
    const mode=$('exportAiMode').value, map=['map','semantic'].includes(mode), audit=mode==='audit', budgeted=map||audit;
    $('exportAiBudgetFields').hidden=!budgeted;
    $('exportAiSourceHint').hidden=map;
    $('exportAiSourceHint').textContent=audit?'تمام بدنه‌ها و خطوط حفظ می‌شوند؛ فقط فاصله غیرضروری حذف می‌شود. نقشه ارتباطات خودکار است. اگر از بودجه عبور کند، هیچ کدی حذف نمی‌شود.':'سورس اختصاصی فشرده می‌شود، اما ممکن است از محدودیت طول DeepSeek عبور کند.';
    const combined=budgeted&&!!$('exportAiCompanion').value;
    if(combined)$('exportAiProjects').value='2';
    $('exportAiCompanion').disabled=running||!budgeted||projectListLoading;
    $('exportAiLoadProjects').disabled=running||!budgeted||projectListLoading;
    $('exportAiProjects').disabled=running||!budgeted||combined;
    $('exportAiBudget').disabled=running||!budgeted;
    $('exportAiIncludeMap').disabled=running||budgeted;
    $('exportAiExcludeBinaryMap').disabled=running||budgeted;
    $('exportAiCount').disabled=running||map;
    if(budgeted){
      const count=Number($('exportAiProjects').value),total=Number($('exportAiBudget').value);
      if(audit){$('exportAiBudgetHint').textContent='بودجه هشدار: '+(total/1000).toLocaleString()+' KB برای مجموع پروژه‌ها. هیچ بدنه‌ای برای رعایت بودجه حذف نمی‌شود.';return;}
      $('exportAiBudgetHint').textContent=combined?'بودجه مشترک '+(total/1000).toLocaleString()+' KB: هر دو پروژه در یک MD، با تخصیص خودکار بودجه بر اساس ساختار. سقف وب تجربی است.':Number.isInteger(count)&&count>=1&&count<=20?
        'سهم هر پروژه: '+(Math.floor(total/count)/1000).toLocaleString()+' KB | هر پروژه را با همین تنظیمات جداگانه Export کنید و MDها را در یک گفتگوی جدید ارسال کنید. این بودجه تجربی است، نه سقف رسمی یا تضمینی.':
        'تعداد پروژه‌ها باید بین ۱ تا ۲۰ باشد.';
    }
  }
  function exportControls(running){
    $('exportAiMode').disabled=running;
    $('exportAiStart').disabled=running;
    $('exportAiClose').disabled=running;
    $('exportAiCount').disabled=running;
    $('exportAiIncludeMap').disabled=running;
    $('exportAiExcludeTests').disabled=running;
    $('exportAiExcludeGenerated').disabled=running;
    $('exportAiExcludeBinaryMap').disabled=running;
    $('exportAiDirs').disabled=running;
    $('exportAiExts').disabled=running;
    $('exportAiCancel').hidden=!running;
    $('exportAiCancel').disabled=false;
    $('exportAiProgress').hidden=!running;
    syncExportOptions(running);
  }
  async function loadExportProjects(){
    if(projectListLoading||exportController||!isHttp)return;
    projectListLoading=true;syncExportOptions();
    try{
      const res=await fetch(base+'/export-projects?'+new URLSearchParams({project:model.projectId}),{cache:'no-store'});
      if(!res.ok)throw Error('HTTP '+res.status);
      const data=await res.json(), select=$('exportAiCompanion'),old=select.value;
      const empty=document.createElement('option');empty.value='';empty.textContent='فقط پروژه فعلی';
      select.replaceChildren(empty);
      for(const p of data.projects||[]){const o=document.createElement('option');o.value=p.id;o.textContent=p.root;select.append(o);}
      if((data.projects||[]).some(p=>p.id===old))select.value=old;
      $('exportAiCompanionHint').textContent=(data.projects||[]).length?'پروژه دوم را انتخاب کنید. هر دو پروژه با یک Export ذخیره می‌شوند.':'پروژه دیگری در این اجرای RouteMapper ثبت نشده است؛ ابتدا آن را اسکن کنید.';
    }catch(e){$('exportAiCompanionHint').textContent='فهرست پروژه‌ها دریافت نشد: '+e.message;}
    finally{projectListLoading=false;syncExportOptions(!!exportController);}
  }
  function showExport(){
    if(!isHttp){toast('برای Export صفحه وب RouteMapper را باز کنید.');return;}
    $('exportAiModal').hidden=false;
    syncExportOptions();
    $('exportAiStart').focus();
  }
  function closeExport(){
    if(!exportController)$('exportAiModal').hidden=true;
  }
  function exportFrame(frame){
    if(frame.type==='progress'){
      const p=frame.progress,bar=$('exportAiProgress');
      if(p.phase==='discovering'){
        bar.removeAttribute('value');
        $('exportAiStatus').textContent='شناسایی فایل‌ها: '+p.total.toLocaleString();
      }else if(p.phase==='packing'){
        bar.max=Math.max(Number($('exportAiCount').value),1);
        bar.value=p.parts;
        $('exportAiStatus').textContent='در حال تقسیم و ذخیره Markdown: '+p.parts+' فایل';
      }else{
        bar.max=Math.max(p.total,1);
        bar.value=p.processed;
        $('exportAiStatus').textContent=p.processed.toLocaleString()+' / '+p.total.toLocaleString()+
          ' | ذخیره: '+p.exported+' | مستثنا: '+p.skipped+' | MD: '+p.parts;
      }
    }else if(frame.type==='complete'){
      const r=frame.result;
      exportFolder=r.folder;
      $('exportAiResult').textContent=r.folder;
      $('exportAiResult').hidden=false;
      $('exportAiCopyPath').hidden=false;
      $('exportAiStatus').textContent='Export تکمیل شد: '+r.files+' فایل، '+r.parts+' Markdown، '+r.skipped+' مورد مستثنا.'+(r.unreadable?' هشدار: '+r.unreadable+' مورد خوانده نشد؛ Log را بررسی کنید.':'');
      if(r.mode==='map'||r.mode==='semantic'){
        const kb=n=>(Number(n||0)/1000).toFixed(2);
        $('exportAiStatus').textContent+=' | نقشه تحلیلی: '+kb(r.bytes)+' / '+kb(r.budgetBytes)+' KB '+(r.combinedProjects===2?'بودجه مشترک دو پروژه':'سهم این پروژه (کل گفتگو '+kb(r.sharedBudgetBytes)+' KB برای '+r.projectCount+' پروژه)')+'. '+r.mapDetailedFiles+' مسیر با اطلاعات تحلیلی؛ '+r.mapFactsIncluded+' از '+r.mapFactsAvailable+' واقعیت ساختاری انتخاب شد. '+r.dependencyFilesSkipped+' فایل عمومی/تولیدی حذف شد.';
        if(r.mode==='semantic')$('exportAiStatus').textContent+=' | '+r.mapLogicIncluded+' گزیده منطق از '+r.mapLogicCandidates+'؛ '+r.mapBodiesIncluded+' بدنه کامل؛ '+r.mapSchemaIncluded+' واقعیت دیتابیس از '+r.mapSchemaCandidates+'؛ '+r.mapLogicFiles+' مسیر با منطق.';
        if(r.mapParserFallbacks)$('exportAiStatus').textContent+=' | '+r.mapParserFallbacks+' فایل فقط مسیر یا اطلاعات ناقص دارند.';
        $('exportAiReport').textContent='خروجی نقشه است، نه سورس کامل. تخمین توکن: '+r.estimatedTokens+' (غیررسمی).\n'+(r.preservedFiles||[]).map(f=>f.path+' — '+f.reason).join('\n');
        if(r.mapProjects?.length)$('exportAiReport').textContent+='\n'+r.mapProjects.map(p=>p.project+': '+kb(p.bytes)+' / '+kb(p.budgetBytes)+' KB | '+p.files+' مسیر | '+p.detailedFiles+' مسیر با اطلاعات').join('\n');
        $('exportAiDetails').hidden=false;
        if(frame.folderOpened===false)$('exportAiStatus').textContent+=' | پوشه ذخیره شد؛ بازکردن خودکار ممکن نبود.';
        toast('نقشه پروژه ذخیره شد.');
        return true;
      }
      if(r.mode==='audit'){
        const kb=n=>(Number(n||0)/1000).toFixed(2);
        $('exportAiStatus').textContent+=' | Full Source Audit: '+kb(r.bytes)+' / '+kb(r.budgetBytes)+' KB | '+r.combinedProjects+' پروژه | '+r.dependencyFilesSkipped+' فایل عمومی/تولیدی مستثنا؛ '+(r.auditOverBudget?'هشدار: از بودجه طول عبور کرده؛ هیچ سورسی برای جا شدن حذف نشد.':'در بودجه تخمینی بایت قرار گرفت؛ تضمین مدل نیست.')+' | هر فایل سورس یکجا حفظ شده است.';
      }
      if(Number.isFinite(r.inputSourceBytes)&&r.inputSourceBytes>0){
        const saved=Math.max(0,100*(r.inputSourceBytes-r.outputSourceBytes)/r.inputSourceBytes);
        $('exportAiStatus').textContent+=' | کاهش حجم سورس: '+saved.toFixed(1)+'٪ | فشرده: '+r.compacted+
          ' | بدون تغییر: '+(r.unchanged+r.unsupported+r.parserFallback+r.largePreserved);
        if(r.parserFallback)$('exportAiStatus').textContent+=' | '+r.parserFallback+' فایل توسط Parser حفظ شد.';
      }
      if(Number.isFinite(r.requestedParts)){
        const fmt=n=>Number(n||0).toLocaleString();
        $('exportAiStatus').textContent+=' | سقف انتخابی: '+fmt(r.requestedParts)+
          ' | هدف خودکار: '+fmt(r.targetLines)+' خط، '+(r.targetBytes/1024).toFixed(1)+' KB'+
          ' | بزرگ‌ترین MD: '+fmt(r.largestPartLines)+' خط، '+(r.largestPartBytes/1024).toFixed(1)+' KB'+
          ' | تخمین توکن کل: '+fmt(r.estimatedTokens)+'؛ بزرگ‌ترین MD: '+fmt(r.largestPartEstimatedTokens)+
          ' (تقریبی؛ ظرفیت مدل مستقل از تعداد فایل است).';
        if(r.includedRouteMap)$('exportAiStatus').textContent+=' | نقشه مسیرها در اولین MD قرار گرفت.';
        if(r.parts<r.requestedParts)$('exportAiStatus').textContent+=' | تعداد کمتر به‌صورت خودکار انتخاب شد.';
      }
      if(Array.isArray(r.formats)){
        const lines=r.formats.map(f=>f.extension+' : '+f.files+' فایل | '+(f.inputBytes/1024).toFixed(1)+' → '+(f.outputBytes/1024).toFixed(1)+' KB | '+f.compacted+' فشرده');
        if(r.includedRouteMap)lines.push((r.mode==='audit'?'Architecture index: ':'RouteMap: ')+(r.routeMapInputBytes/1024).toFixed(1)+' → '+(r.routeMapOutputBytes/1024).toFixed(1)+' KB');
        if(r.preservedFiles?.length)lines.push('', 'نمونه فایل‌های حفظ‌شده / فشرده‌سازی محدود (حداکثر ۱۵۰):',...r.preservedFiles.map(f=>f.path+' — '+f.reason));
        $('exportAiReport').textContent=lines.join('\n');
        $('exportAiDetails').hidden=false;
        $('exportAiStatus').textContent+=' | برای دلیل حفظ فایل‌ها، جزئیات فشرده‌سازی را باز کنید.';
      }
      if(Number(r.estimatedTokens)>48000)$('exportAiStatus').textContent+=' | هشدار: خروجی ممکن است برای یک پیام AI بزرگ باشد. تعداد فایل کمتر به معنای توکن کمتر نیست.';
      if(frame.folderOpened===false&&r.parts>0)$('exportAiStatus').textContent+=' | پوشه ذخیره شد؛ بازکردن خودکار ممکن نبود.';
      toast('خروجی AI در پوشه پروژه ذخیره شد.');
      return true;
    }else if(frame.type==='error')throw new Error(frame.reason||'Export failed');
    else throw new Error('Invalid export response');
    return false;
  }
  async function startAiExport(){
    if(exportController||!isHttp)return;
    const mode=['map','semantic','audit'].includes($('exportAiMode').value)?$('exportAiMode').value:'source';
    const map=mode==='map'||mode==='semantic', budgeted=map||mode==='audit';
    const count=map?1:Number($('exportAiCount').value);
    const projectCount=Number($('exportAiProjects').value),sharedBudget=Number($('exportAiBudget').value);
    if(budgeted&&(!Number.isInteger(projectCount)||projectCount<1||projectCount>20||!Number.isInteger(sharedBudget)||sharedBudget<20000||sharedBudget>1000000)){
      $('exportAiStatus').textContent='بودجه یا تعداد پروژه نامعتبر است.';return;
    }
    if(!Number.isInteger(count)||count<1||count>1000){
      $('exportAiStatus').textContent='تعداد فایل‌ها باید عدد صحیح بین ۱ تا ۱۰۰۰ باشد.';
      $('exportAiCount').focus();return;
    }
    const controller=new AbortController();
    exportController=controller;exportFolder='';
    $('exportAiResult').hidden=true;
    $('exportAiDetails').hidden=true;
    $('exportAiCopyPath').hidden=true;
    $('exportAiStatus').textContent='در حال آماده‌سازی Export…';
    $('exportAiProgress').removeAttribute('value');
    exportControls(true);
    let stream;
    try{
      const params=new URLSearchParams({project:model.projectId,targetParts:String(count),mode,companionProject:budgeted?$('exportAiCompanion').value:'',projectCount:String(budgeted?projectCount:2),sharedBudgetBytes:String(budgeted?sharedBudget:90000),includeRouteMap:String($('exportAiIncludeMap').checked),excludeTests:String($('exportAiExcludeTests').checked),excludeGeneratedMetadata:String($('exportAiExcludeGenerated').checked),excludeBinaryMapPaths:String($('exportAiExcludeBinaryMap').checked),
        excludeDirectories:$('exportAiDirs').value,excludeExtensions:$('exportAiExts').value});
      const response=await fetch(base+'/export-ai?'+params.toString(),{method:'POST',cache:'no-store',signal:controller.signal});
      if(!response.ok){
        let reason='HTTP '+response.status;
        try{const data=await response.json();reason=data.reason||reason;}catch(_){}
        throw new Error(reason);
      }
      if(!response.body)throw new Error('Streaming response is unavailable');
      stream=response.body.getReader();
      const decoder=new TextDecoder();
      let pending='',complete=false;
      while(true){
        const {done,value}=await stream.read();
        pending+=decoder.decode(value,{stream:!done});
        let nl;
        while((nl=pending.indexOf('\n'))>=0){
          const line=pending.slice(0,nl).trim();pending=pending.slice(nl+1);
          if(line&&exportFrame(JSON.parse(line)))complete=true;
        }
        if(done)break;
      }
      if(pending.trim()&&exportFrame(JSON.parse(pending)))complete=true;
      if(!complete)throw new Error('Export stream ended before confirmation');
    }catch(error){
      if(controller.signal.aborted)$('exportAiStatus').textContent='درخواست لغو شد؛ عملیات سرور متوقف می‌شود.';
      else $('exportAiStatus').textContent='Export انجام نشد: '+(error.message||String(error));
    }finally{
      if(stream){try{await stream.cancel();}catch(_){}try{stream.releaseLock();}catch(_){}}
      if(exportController===controller){exportController=null;exportControls(false);}
    }
  }

  const colors={ts:'#58a6ff',tsx:'#58a6ff',vue:'#42b883',js:'#facc15',jsx:'#facc15',json:'#f59e0b',md:'#38bdf8',txt:'#38bdf8',css:'#c084fc',html:'#f97316',cs:'#a855f7',csproj:'#a855f7',sln:'#a855f7',slnx:'#a855f7',png:'#f472b6',jpg:'#f472b6',yaml:'#2dd4bf',gitignore:'#2dd4bf'};
  function color(ext){return ext.startsWith('env')?'#2dd4bf':colors[ext]||'#cbd5e1';}
  function renderChips() {
    const entries=[...model.extensions].sort((a,b)=>b[1]-a[1]||a[0].localeCompare(b[0]));
    const sig=JSON.stringify(entries);
    if(sig!==extSignature){
      extSignature=sig;
      const frag=document.createDocumentFragment();
      for(const [ext,n] of entries){
        const chip=element('button','ext-chip');chip.type='button';chip.dataset.ext=ext;chip.style.setProperty('--dot-color',color(ext));
        chip.append(element('span','chip-dot'),document.createTextNode(ext+' ('+n+')'));
        chip.addEventListener('click',()=>{filter.toggle(ext);filtersChanged();});
        frag.append(chip);
      }
      $('chips').replaceChildren(frag);
    }
    const query=$('searchInput').value.trim().toLowerCase();
    for(const chip of $('chips').children){
      chip.classList.toggle('active',filter.has(chip.dataset.ext));
      chip.classList.toggle('search-hit',!!query&&chip.dataset.ext.includes(query.replace(/^\./,'')));
      chip.setAttribute('aria-pressed',String(filter.has(chip.dataset.ext)));
    }
  }
  function updateStats() {
    const s=model.stats||{folders:0,files:0,skipped:0};
    const value='Folders: '+s.folders+'  |  Files: '+s.files+(s.skipped?'  |  Skipped: '+s.skipped:'');
    if(value!==lastStatsText){$('stats').textContent=value;lastStatsText=value;}
    $('rootPath').textContent=model.rootPath;$('rootPath').title=model.rootPath;
  }

  function unregister(node){
    if(node.dataset && 'key' in node.dataset) nodes.delete(node.dataset.key);
    for(const n of node.querySelectorAll('[data-key]')) nodes.delete(n.dataset.key);
    node.remove();
  }
  function updateNode(node,e) {
    if(sameRow(node._entry,e)) return;
    node._entry=e;
    node._name.textContent=e.name+(e.status==='link'?' ↗':'');
    node._path.textContent=fullPath(e);node._path.title=fullPath(e);
    if(!e.isDirectory)node._name.style.color=color(e.extension);
    node._path.dataset.status=e.status;
    if(node._copy)node._copy.disabled=e.content===null;
  }
  function makeNode(e) {
    const k=keyOf(e.relativePath);
    const node=element(e.isDirectory?'details':'div',e.isDirectory?'folder-node':'file-row');
    node.dataset.key=k;node._directory=e.isDirectory;
    const line=e.isDirectory?element('summary','folder-row'):node;
    line.append(element('span','chevron',e.isDirectory?'›':''));
    line.append(element('span','icon',e.isDirectory?'📁':'📄'));
    node._name=element('span',e.isDirectory?'folder-name':'file-name');
    node._path=element('span','path-hint');
    const actions=element('span','actions');
    actions.append(action('Copy Path',()=>{const item=model.get(k);if(item)copyText(fullPath(item),'مسیر کپی شد');}));
    if(!e.isDirectory){
      node._copy=action('Copy Content',()=>copyEntry(k));actions.append(node._copy,action('Preview',()=>showPreview(k)));
    }
    line.append(node._name,node._path,actions);
    if(e.isDirectory){
      const body=element('div','tree-children');
      node._children=body;node.append(line,body);
      line.addEventListener('click',event=>{
        event.preventDefault();
        expansion++;
        const opened=!node.open;
        if(visible){if(opened)filterCollapsed.delete(k);else filterCollapsed.add(k);}
        else if(opened)openKeys.add(k);else openKeys.delete(k);
        node.open=opened;
        if(opened)renderChildren(k,true);else clearChildren(node);
        saveState();
      });
    }
    nodes.set(k,node);
    updateNode(node,e);
    return node;
  }
  function clearChildren(node){
    for(const child of [...node._children.children])unregister(child);
  }
  function shouldOpen(k){return visible ? !filterCollapsed.has(k) : openKeys.has(k);}
  function ensureNode(e){
    const k=keyOf(e.relativePath);let node=nodes.get(k);
    if(node&&node._directory!==e.isDirectory){unregister(node);node=null;}
    if(!node)node=makeNode(e);else updateNode(node,e);
    return node;
  }
  function renderChildren(parent,deep=false) {
    const node=nodes.get(parent);
    if(!node||!node._directory||!node.open)return;
    const list=model.list(parent).filter(e=>!visible||visible.has(keyOf(e.relativePath)));
    const wanted=new Set(list.map(e=>keyOf(e.relativePath)));
    for(const child of [...node._children.children]) if(!wanted.has(child.dataset.key))unregister(child);
    let cursor=node._children.firstElementChild;
    for(const e of list){
      const k=keyOf(e.relativePath),existing=nodes.get(k);
      if(existing===cursor&&existing._directory!==e.isDirectory)cursor=existing.nextElementSibling;
      const child=ensureNode(e);
      if(child!==cursor)node._children.insertBefore(child,cursor);
      cursor=child.nextElementSibling;
      if(child._directory){
        const open=shouldOpen(k);
        const wasOpen=child.open;
        child.open=open;
        if(open&&(deep||!wasOpen))renderChildren(k,deep);
        if(!open&&wasOpen)clearChildren(child);
      }
    }
  }
  function renderTree() {
    const root=model.get('');
    if(!root)return;
    const node=ensureNode(root);
    if(node.parentNode!==$('tree'))$('tree').replaceChildren(node);
    node.open=shouldOpen('');
    if(node.open)renderChildren('',true);else clearChildren(node);
    $('noResults').hidden=!visible||visible.size>1;
  }
  function filtersChanged() {
    expansion++;filterCollapsed.clear();
    renderChips();
    visible=computeVisible(model,filter,$('searchInput').value);
    renderTree();
    saveState();
  }
  function receive(update,options={}) {
    // Update the existing model even for a full reconciliation; never navigate/reload.
    const delta=model.apply(update);
    if(options.repair){
      const scroll=$('mainArea').scrollTop,left=$('mainArea').scrollLeft;
      for(const k of [...openKeys])if(!model.get(k))openKeys.delete(k);
      nodes.clear();$('tree').replaceChildren();
      updateStats();renderChips();
      visible=computeVisible(model,filter,$('searchInput').value);
      renderTree();
      $('mainArea').scrollTop=scroll;$('mainArea').scrollLeft=left;
      if(previewKey!==null)refreshPreview();
      return;
    }
    if(!delta.changed.size){updateStats();return;}
    for(const k of delta.changed)if(!model.get(k))openKeys.delete(k);
    updateStats();
    if(delta.parents.size||update.full){
      const scroll=$('mainArea').scrollTop,left=$('mainArea').scrollLeft;
      const oldVisible=visible;
      renderChips();
      visible=computeVisible(model,filter,$('searchInput').value);
      if(oldVisible||visible||update.full)renderTree();
      else{
        const parents=[...delta.parents].sort((a,b)=>a.length-b.length);
        for(const p of parents)renderChildren(p,false);
      }
      $('mainArea').scrollTop=scroll;$('mainArea').scrollLeft=left;
    }
    if(previewKey!==null&&delta.changed.has(previewKey))refreshPreview();
  }
  function expandAll() {
    if(visible){filterCollapsed.clear();renderTree();return;}
    const ticket=++expansion,queue=[''];let i=0;
    function frame(){
      if(ticket!==expansion)return;
      const start=performance.now();
      do{
        const k=queue[i++];openKeys.add(k);
        const n=nodes.get(k);
        if(n){n.open=true;renderChildren(k,false);}
        for(const e of model.list(k))if(e.isDirectory&&e.status!=='link')queue.push(keyOf(e.relativePath));
      }while(i<queue.length&&performance.now()-start<10);
      if(i<queue.length)requestAnimationFrame(frame);else saveState();
    }
    requestAnimationFrame(frame);
  }
  function collapseAll(){
    expansion++;
    if(visible){filterCollapsed.clear();for(const k of visible){if(k&&model.get(k)?.isDirectory)filterCollapsed.add(k);}}
    else{openKeys.clear();openKeys.add('');}
    // Root stays visible for navigation; collapse all descendants.
    renderTree();saveState();
  }

  $('searchInput').addEventListener('input',()=>{clearTimeout(queryTimer);queryTimer=setTimeout(filtersChanged,120);});
  $('allBtn').addEventListener('click',()=>{filter.setAll(true);filtersChanged();});
  $('noneBtn').addEventListener('click',()=>{filter.setAll(false);filtersChanged();});
  $('expandBtn').addEventListener('click',expandAll);
  $('collapseBtn').addEventListener('click',collapseAll);
  $('copyMdBtn').addEventListener('click',copyMarkdown);
  $('exportAiLoadProjects').addEventListener('click',loadExportProjects);
  $('exportAiCompanion').addEventListener('change',()=>syncExportOptions());
  $('exportAiMode').addEventListener('change',()=>syncExportOptions());
  $('exportAiProjects').addEventListener('input',()=>syncExportOptions());
  $('exportAiBudget').addEventListener('change',()=>syncExportOptions());
  $('exportAiBtn').addEventListener('click',showExport);
  $('exportAiBtn').disabled=!isHttp;
  $('exportAiClose').addEventListener('click',closeExport);
  $('exportAiStart').addEventListener('click',startAiExport);
  $('exportAiCancel').addEventListener('click',()=>{
    if(exportController){$('exportAiCancel').disabled=true;exportController.abort();}
  });
  $('exportAiCopyPath').addEventListener('click',()=>{if(exportFolder)copyText(exportFolder,'مسیر خروجی کپی شد.');});
  $('exportAiModal').addEventListener('click',e=>{if(e.target===$('exportAiModal'))closeExport();});
  $('copyPreviewBtn').addEventListener('click',()=>{if(previewKey!==null)copyEntry(previewKey);});
  $('closePreviewBtn').addEventListener('click',closePreview);
  $('previewModal').addEventListener('click',e=>{if(e.target===$('previewModal'))closePreview();});
  document.addEventListener('keydown',e=>{if(e.key==='Escape'){if(!$('exportAiModal').hidden)closeExport();else closePreview();}});
  const sync=new SyncClient({
    base,model,
    eventSource:url=>new EventSource(url),
    onUpdate:receive,
    onStatus:status=>{
      const badge=$('liveBadge'),reconnect=$('reconnectBtn');
      badge.className='stats-badge '+(status.connected&&status.active?'live-on':'live-off');
      badge.textContent=status.connected
        ? (status.active?(status.watching?'🟢 Live — Push Only':'🟡 Live — Watch Off'):'⚪ Project not active')
        : status.phase==='connecting'?'🟡 Connecting Live…'
          : status.phase==='retrying'?('🟡 Reconnecting '+status.attempt+'/'+status.maxRetries)
          : status.phase==='idle'?'⚪ Offline Snapshot':'🔴 Live Offline';
      badge.title=status.reason||'Single SSE stream — no polling';
      reconnect.disabled=!status.canReconnect;
    },
    setTimer:(fn,ms)=>setTimeout(fn,ms),clearTimer:clearTimeout
  });
  $('reconnectBtn').addEventListener('click',()=>sync.reconnect());
  window.addEventListener('pagehide',()=>{if(exportController)exportController.abort();saveState(true);sync.close();});
  window.addEventListener('pageshow',e=>{
    if(e.persisted){if(isHttp)sync.start();else sync.snapshotOnly();}
  });
  updateStats();filtersChanged();
  // Standalone HTML stays offline by default. Opening a local file never starts a request loop.
  if(isHttp)sync.start();else sync.snapshotOnly();
})();
