const assert = require('node:assert/strict');
const {TreeModel,ExtFilter,computeVisible,SyncClient} = require('../Assets/RouteMap.js');
const root = {relativePath:'',name:'Root',isDirectory:true,extension:'',content:null,status:'directory',size:0};
const dir = {relativePath:'src',name:'src',isDirectory:true,extension:'',content:null,status:'directory',size:0};
const file = (path,ext,content) => ({relativePath:path,name:path.split('/').pop(),isDirectory:false,extension:ext,content,status:'text',size:content.length});
const a=file('src/a.cs','cs','old'), b=file('src/b.csproj','csproj','b'), c=file('top.vue','vue','c');
const initial={rootPath:'C:\\repo',projectId:'one',epoch:'e',revision:1,stats:{folders:2,files:3,skipped:0},entries:[root,dir,a,b,c]};
let passed=0;
function check(name,fn){fn();passed++;console.log('PASS:',name);}
(async()=>{
const m=new TreeModel(initial), f=new ExtFilter();
check('exact format search',()=>{let visible=computeVisible(m,f,'.cs');assert(visible.has('src/a.cs'));assert(!visible.has('src/b.csproj'));});
check('format search respects selected extensions',()=>{f.toggle('cs');assert(!computeVisible(m,f,'.cs').has('src/a.cs'));});
check('None during format search',()=>{f.setAll(false);assert.equal(computeVisible(m,f,'.cs').size,1);});
check('name search',()=>{f.setAll(true);assert(computeVisible(m,f,'a.cs').has('src/a.cs'));});
const a2={...a,content:'changed',size:7};
check('content delta does not dirty parents',()=>{const r=m.apply({active:true,epoch:'e',revision:2,entries:[a2],removed:[]});assert(r.changed.has('src/a.cs'));assert.equal(r.parents.size,0);assert.equal(m.get('src/b.csproj').content,'b');});
const nd=file('new.abc','abc','hello');
check('new extension defaults on under All',()=>{m.apply({active:true,epoch:'e',revision:3,entries:[nd],removed:[]});assert(f.has('abc'));assert.equal(m.extensions.get('abc'),1);assert.equal(new ExtFilter(f.saved()).has('abc'),true);});
check('explicit None keeps new types off',()=>{let none=new ExtFilter();none.setAll(false);assert(!none.has('future'));});
check('rename/delete updates child lists',()=>{let renamed={...a2,relativePath:'src/r.ts',name:'r.ts',extension:'ts'};let d=m.apply({active:true,epoch:'e',revision:4,entries:[renamed],removed:['src/a.cs']});assert(d.parents.has('src'));assert(!m.get('src/a.cs'));assert(m.get('src/r.ts'));assert(!m.extensions.has('cs'));assert(m.list('src').some(e=>e.name==='r.ts'));});
check('reconciliation preserves unchanged model paths',()=>{let d=m.apply({active:true,epoch:'new',revision:1,full:true,entries:[root,dir,b,c],removed:[]});assert(d.changed.has('new.abc'));assert(d.changed.has('src/r.ts'));assert(!d.changed.has('src/b.csproj'));assert.equal(m.revision,1);});
check('case-only rename handled',()=>{m.apply({active:true,epoch:'new',revision:2,entries:[{...b,relativePath:'src/B.csproj',name:'B.csproj'}],removed:[]});assert.equal(m.get('src/b.csproj').name,'B.csproj');});
// Deterministic clock and EventSource: count ALL network connection attempts, not just fetch calls.
class FakeClock {
  constructor(){this.now=0;this.next=0;this.timers=new Map();}
  set(fn,ms){const id=++this.next;this.timers.set(id,{fn,due:this.now+ms});return id;}
  clear(id){this.timers.delete(id);}
  tick(ms){
    const target=this.now+ms;let steps=0;
    for(;;){
      const next=[...this.timers].sort((a,b)=>a[1].due-b[1].due)[0];
      if(!next||next[1].due>target)break;
      assert(++steps<10000,'timer storm');
      this.timers.delete(next[0]);this.now=next[1].due;next[1].fn();
    }
    this.now=target;
  }
}
function harness(model, extra={}){
  const clock=new FakeClock(), sources=[], statuses=[], applied=[];
  const sync=new SyncClient({
    base:'http://127.0.0.1:47821',model,
    eventSource:url=>{
      const parsed=new URL(url);assert.equal(parsed.pathname,'/events');assert.equal(parsed.searchParams.get('v'),'3');
      const source={url:parsed,closed:false,close(){this.closed=true;}};
      sources.push(source);return source;
    },
    onUpdate:(u,options)=>{applied.push({u,options});model.apply(u);},
    onStatus:s=>statuses.push(s),
    setTimer:(fn,ms)=>clock.set(fn,ms),clearTimer:id=>clock.clear(id),now:()=>clock.now,
    ...extra
  });
  const last=()=>sources.at(-1),status=()=>statuses.at(-1);
  function frame(frame,source=last()){source.onmessage({data:JSON.stringify(frame)});}
  function update(overrides={}){
    frame({type:'update',projectId:model.projectId,update:{active:true,watching:true,epoch:model.epoch,
      fromRevision:model.revision,revision:model.revision,full:false,entries:[],removed:[],...overrides}});
  }
  function handshake(){last().onopen();update();}
  function heartbeat(){frame({type:'heartbeat',projectId:model.projectId});}
  return {clock,sources,statuses,applied,sync,last,status,frame,update,handshake,heartbeat};
}
const h=harness(m);
h.sync.start();h.sync.start();
check('one EventSource despite repeated start',()=>{assert.equal(h.sources.length,1);assert.equal(h.last().url.searchParams.get('since'),'2');});
h.last().onopen();
check('HTTP open is not considered a completed handshake',()=>assert.equal(h.status().connected,false));
h.update();
check('initial state frame connects without requesting or touching tree',()=>{assert(h.status().connected);assert.equal(h.applied.length,0);assert.equal(h.sources.length,1);});
for(let i=0;i<240;i++){h.clock.tick(15000);h.heartbeat();}
check('one simulated hour including 240 heartbeat frames creates zero new HTTP connections',()=>{assert.equal(h.sources.length,1);assert.equal(h.applied.length,0);});
h.update({revision:3,entries:[file('new.json','json','{}')]});
check('direct SSE delta applies without another request',()=>{assert(m.get('new.json'));assert.equal(m.revision,3);assert.equal(h.sources.length,1);assert.equal(h.applied.length,1);});
h.update({watching:false});
check('watch status uses same revision without DOM update',()=>{assert.equal(h.status().watching,false);assert.equal(h.applied.length,1);});
h.update({active:false,watching:false,epoch:null,revision:0,fromRevision:null});
check('inactive project keeps previous tree',()=>{assert(m.get('new.json'));assert.equal(h.status().active,false);assert.equal(m.revision,3);});
h.update({full:true,epoch:'epoch2',revision:1,fromRevision:null,entries:[root,dir,b,c]});
check('reactivated project reconciles a new epoch on same connection',()=>{assert.equal(m.epoch,'epoch2');assert(!m.get('new.json'));assert.equal(h.sources.length,1);});
const stale=h.last().onmessage;
h.last().onerror();
check('disconnect closes native auto-reconnect and schedules one retry',()=>{assert(h.sources[0].closed);assert.equal(h.status().phase,'retrying');assert.equal(h.clock.timers.size,1);});
h.clock.tick(999);
check('no immediate reconnect loop',()=>assert.equal(h.sources.length,1));
h.clock.tick(1);
check('reconnect sends applied cursor',()=>{assert.equal(h.sources.length,2);assert.equal(h.last().url.searchParams.get('epoch'),'epoch2');assert.equal(h.last().url.searchParams.get('since'),'1');});
stale({data:JSON.stringify({type:'update',projectId:'one',update:{active:true,revision:999}})});
check('late message from closed source ignored',()=>assert.equal(m.revision,1));
h.handshake();
h.update({fromRevision:8,revision:9,entries:[file('bad.js','js','x')]});
check('revision gap rejects partial delta and requests full reconciliation on the next connection',()=>{assert(!m.get('bad.js'));assert(h.sync.requireFull);assert.equal(h.status().phase,'retrying');});
h.clock.tick(2000);
check('full resync uses explicit empty epoch/-1 cursor',()=>{assert.equal(h.last().url.searchParams.get('since'),'-1');assert.equal(h.last().url.searchParams.get('epoch'),'');});
h.last().onopen();
h.update({full:true,revision:3,fromRevision:null,entries:[root,dir,b,c,file('fixed.cs','cs','ok')]});
check('full resync repairs viewer and advances revision',()=>{assert.equal(m.revision,3);assert(m.get('fixed.cs'));assert(h.applied.at(-1).options.repair);assert(!h.sync.requireFull);});
h.sync.close();
check('pagehide closes source and cancels all timers',()=>{assert(h.last().closed);assert.equal(h.clock.timers.size,0);});

const failing=harness(new TreeModel(initial));failing.sync.start();
const delays=[1000,2000,4000,8000,16000];
for(const delay of delays){failing.last().onerror();failing.clock.tick(delay);}
failing.last().onerror();
check('exactly 5 retries, then offline even when clock advances an hour',()=>{assert.equal(failing.sources.length,6);assert.equal(failing.status().phase,'offline');assert.equal(failing.clock.timers.size,0);failing.clock.tick(3600000);assert.equal(failing.sources.length,6);});
check('manual reconnect resets retry budget and opens exactly one connection',()=>{failing.sync.reconnect();assert.equal(failing.sources.length,7);assert.equal(failing.status().attempt,0);});
failing.sync.close();

const flapping=harness(new TreeModel(initial));flapping.sync.start();
for(const delay of delays){flapping.handshake();flapping.last().onerror();flapping.clock.tick(delay);}
flapping.handshake();flapping.last().onerror();
check('rapid successful handshakes do not reset retry budget',()=>{assert.equal(flapping.sources.length,6);assert.equal(flapping.status().phase,'offline');});
flapping.sync.close();

const silent=harness(new TreeModel(initial));silent.sync.start();silent.handshake();silent.clock.tick(45000);
check('missing heartbeat closes stalled connection once and retries with backoff',()=>{assert(silent.last().closed);assert.equal(silent.status().phase,'retrying');assert.equal(silent.sources.length,1);});
silent.sync.close();
const stable=harness(new TreeModel(initial));stable.sync.start();stable.last().onerror();stable.clock.tick(1000);stable.handshake();
stable.clock.tick(15000);stable.heartbeat();stable.clock.tick(15000);stable.heartbeat();
check('confirmed stable traffic resets retry budget',()=>assert.equal(stable.sync.attempts,0));
stable.sync.close();
const standalone=harness(new TreeModel(initial));standalone.sync.snapshotOnly();standalone.clock.tick(3600000);
check('standalone HTML can stay completely offline',()=>{assert.equal(standalone.sources.length,0);assert.equal(standalone.clock.timers.size,0);});
standalone.sync.reconnect();
check('offline HTML can manually connect to live server',()=>assert.equal(standalone.sources.length,1));
standalone.sync.close();
const noBase=harness(new TreeModel(initial),{base:null});noBase.sync.start();noBase.sync.reconnect();
check('no server port configured creates no connection or timers',()=>{assert.equal(noBase.sources.length,0);assert.equal(noBase.clock.timers.size,0);});
const brokenModel=new TreeModel(initial);let firstRender=true,repairFlag=false;
const broken=harness(brokenModel,{onUpdate:(u,opts)=>{brokenModel.apply(u);if(firstRender){firstRender=false;throw new Error('injected DOM error');}repairFlag=opts.repair;}});
broken.sync.start();broken.handshake();broken.update({revision:2,entries:[file('new.js','js','x')]});
check('renderer error after model mutation causes safe full repair, not another fetch',()=>{assert.equal(brokenModel.revision,2);assert(broken.sync.requireFull);assert.equal(broken.status().phase,'retrying');});
broken.clock.tick(1000);assert.equal(broken.last().url.searchParams.get('since'),'-1');broken.last().onopen();
broken.update({full:true,revision:2,fromRevision:null,entries:[...initial.entries,file('new.js','js','x')]});
check('full snapshot repairs DOM even when revision is already applied',()=>{assert(repairFlag);assert(broken.status().connected);assert.equal(brokenModel.revision,2);});
broken.sync.close();
const code=require('node:fs').readFileSync(require.resolve('../Assets/RouteMap.js'),'utf8');
check('no page reload, setInterval polling or changes endpoint in viewer',()=>{assert(!code.includes('location.reload'));assert(!code.includes('setInterval('));assert(!code.includes('/changes'));assert(!code.includes('fallbackChk'));});
console.log(passed+' checks passed.');
})().catch(err=>{console.error(err);process.exit(1);});
