const assert=require('node:assert/strict'), vm=require('node:vm'), fs=require('node:fs');
class Node {
  constructor(tag='div',text=''){this.tag=tag;this.textContent=text;this.children=[];this.parentNode=null;this.dataset={};this.handlers={};this.classes=new Set();this.style={setProperty(){}};this.classList={add:(...x)=>x.forEach(x=>this.classes.add(x)),remove:(...x)=>x.forEach(x=>this.classes.delete(x)),toggle:(x,b)=>{if(b===undefined)b=!this.classes.has(x);if(b)this.classes.add(x);else this.classes.delete(x)}};this.hidden=false;this.open=false;this.value='';this.checked=false;this.scrollTop=0;this.scrollLeft=0;}
  get firstElementChild(){return this.children[0]||null;}
  get nextElementSibling(){if(!this.parentNode)return null;return this.parentNode.children[this.parentNode.children.indexOf(this)+1]||null;}
  append(...nodes){for(const node of nodes)this.insertBefore(node,null);}
  insertBefore(node,cursor){if(node.tag==='fragment'){for(const n of [...node.children])this.insertBefore(n,cursor);return;}if(node===cursor)return;if(cursor!==null&&cursor.parentNode!==this)throw new Error('Invalid insertBefore');node.remove();let i=cursor===null?this.children.length:this.children.indexOf(cursor);this.children.splice(i,0,node);node.parentNode=this;}
  replaceChildren(...nodes){for(const ch of [...this.children])ch.remove();this.append(...nodes);}
  remove(){if(this.parentNode){let i=this.parentNode.children.indexOf(this);if(i>=0)this.parentNode.children.splice(i,1);this.parentNode=null;}}
  querySelectorAll(){let result=[];for(const child of this.children){if('key' in child.dataset)result.push(child);result.push(...child.querySelectorAll());}return result;}
  addEventListener(event,fn){(this.handlers[event]??=[]).push(fn);}
  setAttribute(){}
  removeAttribute(name){delete this[name];}
  focus(){}
  select(){}
  fire(name){for(const callback of this.handlers[name]||[])callback({target:this,preventDefault(){},stopPropagation(){}});}
}
const ids={};for(const id of ['rootPath','stats','liveBadge','searchInput','expandBtn','collapseBtn','copyMdBtn','reconnectBtn','allBtn','noneBtn','chips','mainArea','tree','noResults','previewModal','modalTitle','copyPreviewBtn','closePreviewBtn','previewStatus','modalBody','modalCode','toast','route-data','exportAiMode','exportAiCompanion','exportAiLoadProjects','exportAiCompanionHint','exportAiProjects','exportAiBudget','exportAiBudgetFields','exportAiBudgetHint','exportAiSourceHint','exportAiBtn','exportAiModal','exportAiStart','exportAiClose','exportAiCount','exportAiIncludeMap','exportAiExcludeTests','exportAiExcludeGenerated','exportAiExcludeBinaryMap','exportAiDetails','exportAiReport','exportAiDirs','exportAiExts','exportAiCancel','exportAiProgress','exportAiStatus','exportAiResult','exportAiCopyPath'])ids[id]=new Node();
const file=(relativePath,ext,content)=>({relativePath,name:relativePath.split('/').pop(),isDirectory:false,extension:ext,content,status:'text',size:content.length});
const dir=(relativePath,name)=>({relativePath,name,isDirectory:true,extension:'',content:null,status:'directory',size:0});
const a=file('src/a.cs','cs','original'), b=file('src/b.vue','vue','other');
let current={rootPath:'C:\\repo',projectId:'one',epoch:'e',revision:1,stats:{folders:2,files:2,skipped:0},entries:[dir('','repo'),dir('src','src'),a,b]};
ids['route-data'].textContent=JSON.stringify({snapshot:current,livePort:47821,watching:true});
let source, update=null, reloads=0, fetchCalls=0, connectionCount=0;
const lifecycle={};
ids.exportAiModal.hidden=true; ids.exportAiMode.value='source'; ids.exportAiCompanion.value=''; ids.exportAiProjects.value='2'; ids.exportAiBudget.value='90000';
let exportFetch=null;
const document={getElementById:id=>ids[id],createElement:t=>new Node(t),createDocumentFragment:()=>new Node('fragment'),createTextNode:t=>new Node('#text',t),body:new Node(),addEventListener(){},execCommand(){return true;}};
const context=vm.createContext({document,window:{addEventListener(name,fn){lifecycle[name]=fn;}},location:{protocol:'http:',origin:'http://127.0.0.1:47821',reload(){reloads++;throw new Error('unexpected navigation');}},URLSearchParams,AbortController,TextDecoder,EventSource:class{constructor(){source=this;connectionCount++;}close(){}},localStorage:{getItem(){return null;},setItem(){}},navigator:{clipboard:{writeText:async()=>{}}},fetch:async(...args)=>{fetchCalls++;if(exportFetch)return exportFetch(...args);throw new Error('Unexpected HTTP fetch during sync');},setTimeout,clearTimeout,setInterval:()=>1,clearInterval(){},requestAnimationFrame:setImmediate,performance,console});
vm.runInContext(fs.readFileSync(require.resolve('../Assets/RouteMap.js'),'utf8'),context);
const tick=()=>new Promise(r=>setImmediate(r));
const btn=(node,title)=>{for(const n of [node,...walk(node)])if(n.tag==='button'&&n.textContent===title)return n;throw new Error('button not found '+title);};
function walk(n){return n.children.flatMap(c=>[c,...walk(c)]);}
const find=k=>ids.tree.querySelectorAll().find(n=>n.dataset.key===k);
let passed=0;
function check(name,fn){fn();passed++;console.log('PASS:',name);}
(async()=>{
await tick();source.onopen();source.onmessage({data:JSON.stringify({type:'update',projectId:'one',update:{active:true,watching:true,epoch:'e',revision:1,fromRevision:1,full:false,entries:[],removed:[]}})});await tick();
check('collapsed folder does not construct descendants',()=>{assert(find('src'));assert(!find('src/a.cs'));});
find('src').children[0].fire('click');
const originalRow=find('src/a.cs'), sibling=find('src/b.vue');
check('expanding a folder creates child rows',()=>{assert(originalRow);assert(sibling);});
btn(originalRow,'Preview').fire('click');ids.modalBody.scrollTop=37;
check('preview opens file content',()=>assert.equal(ids.modalCode.textContent,'original'));
current.revision=2;update={active:true,watching:true,epoch:'e',revision:2,fromRevision:1,full:false,entries:[{...a,content:'changed',size:7}],removed:[]};
source.onmessage({data:JSON.stringify({type:"update",projectId:"one",update})});await tick();await tick();
check('content update keeps identical DOM row and sibling',()=>{assert.equal(find('src/a.cs'),originalRow);assert.equal(find('src/b.vue'),sibling);});
check('live preview updates in-place and preserves scroll',()=>{assert.equal(ids.modalCode.textContent,'changed');assert.equal(ids.modalBody.scrollTop,37);assert.equal(ids.previewModal.hidden,false);});
current.revision=3;update={active:true,watching:true,epoch:'e',revision:3,fromRevision:2,full:false,entries:[file('src/new.ts','ts','new')],removed:[]};
source.onmessage({data:JSON.stringify({type:"update",projectId:"one",update})});await tick();await tick();
check('adding new file updates only affected folder and chip',()=>{assert(find('src/new.ts'));assert.equal(find('src/a.cs'),originalRow);assert(ids.chips.children.some(n=>n.dataset.ext==='ts'));});
current.revision=4;update={active:true,watching:true,epoch:'e',revision:4,fromRevision:3,full:false,entries:[],removed:['src/a.cs']};
source.onmessage({data:JSON.stringify({type:"update",projectId:"one",update})});await tick();await tick();
check('deleted preview updates without closing modal',()=>{assert(!find('src/a.cs'));assert.equal(ids.previewModal.hidden,false);assert(ids.copyPreviewBtn.disabled);});
ids.searchInput.value='.vue';ids.searchInput.fire('input');await new Promise(r=>setTimeout(r,150));
check('filter matches exact extension',()=>{assert(find('src/b.vue'));assert(!find('src/new.ts'));});
ids.noneBtn.fire('click');
check('None hides matching file despite extension search',()=>assert(!find('src/b.vue')));
check('zero navigation calls',()=>assert.equal(reloads,0));
check('direct pushes never use fetch and keep one EventSource',()=>{assert.equal(fetchCalls,0);assert.equal(connectionCount,1);});
ids.exportAiBtn.fire('click');
check('opening AI export dialog performs no request',()=>{assert.equal(fetchCalls,0);assert(!ids.exportAiModal.hidden);});
ids.exportAiCount.value='1';ids.exportAiIncludeMap.checked=true;ids.exportAiExcludeTests.checked=false;ids.exportAiExcludeGenerated.checked=true;ids.exportAiExcludeBinaryMap.checked=true;ids.exportAiDirs.value='logs';ids.exportAiExts.value='.csv';
let resolveRead,requestUrl,requestOptions,readCount=0;
const frames=[
  JSON.stringify({type:'progress',progress:{phase:'exporting',processed:1,total:2,exported:1,skipped:0,parts:1}})+'\n',
  JSON.stringify({type:'complete',result:{folder:'C:\\repo\\AI-Export\\Export-1',files:2,parts:1,skipped:0,inputSourceBytes:1000,outputSourceBytes:650,compacted:1,unchanged:1,unsupported:0,parserFallback:0,largePreserved:0,requestedParts:1,includedRouteMap:true,targetLines:15,targetBytes:800,largestPartLines:15,largestPartBytes:800,estimatedTokens:300,largestPartEstimatedTokens:300},folderOpened:true})+'\n'
].join('');
exportFetch=async(url,options)=>{
  requestUrl=url;requestOptions=options;
  return {ok:true,body:{getReader:()=>({
    read:()=>{readCount++;if(readCount===1)return new Promise(r=>resolveRead=r);
      if(readCount===2)return Promise.resolve({done:false,value:Buffer.from(frames.slice(15))});
      return Promise.resolve({done:true});},cancel:async()=>{},releaseLock(){}
  })}};
};
ids.exportAiStart.fire('click');ids.exportAiStart.fire('click');await tick();
check('export uses one POST and ignores the active tree filter',()=>{
  assert.equal(fetchCalls,1);assert.equal(requestOptions.method,'POST');
  const q=new URL(requestUrl).searchParams;
  assert.equal(q.get('project'),'one');assert.equal(q.get('targetParts'),'1');assert.equal(q.get('includeRouteMap'),'true');assert.equal(q.get('excludeTests'),'false');assert.equal(q.get('excludeGeneratedMetadata'),'true');assert.equal(q.get('excludeBinaryMapPaths'),'true');assert(!q.has('maxPartBytes'));
  assert.equal(q.get('excludeDirectories'),'logs');assert.equal(q.get('excludeExtensions'),'.csv');
  assert(!q.has('filter'));assert(!q.has('query'));assert(ids.exportAiStart.disabled);
});
resolveRead({done:false,value:Buffer.from(frames.slice(0,15))});await tick();await tick();
check('fragmented NDJSON progress and confirmed result update dialog',()=>{
  assert(!ids.exportAiResult.hidden);assert(ids.exportAiResult.textContent.includes('AI-Export'));
  assert(!ids.exportAiStart.disabled);assert(ids.exportAiStatus.textContent.includes('تکمیل شد'));assert(ids.exportAiStatus.textContent.includes('35.0'));assert(ids.exportAiStatus.textContent.includes('نقشه مسیرها'));assert(ids.exportAiStatus.textContent.includes('هدف خودکار'));
});
check('AI export preserves existing SSE and never navigates',()=>{assert.equal(connectionCount,1);assert.equal(reloads,0);assert.equal(fetchCalls,1);});
exportFetch=async(url,options)=>new Promise((resolve,reject)=>{
  options.signal.addEventListener('abort',()=>reject(new Error('aborted')),{once:true});
});
ids.exportAiStart.fire('click');await tick();ids.exportAiCancel.fire('click');await tick();
check('cancel aborts the active export and releases UI controls',()=>{
  assert.equal(fetchCalls,2);assert(!ids.exportAiStart.disabled);assert(ids.exportAiStatus.textContent.includes('لغو'));
});
exportFetch=async()=>({ok:true,body:{getReader:()=>({read:async()=>({done:true}),cancel:async()=>{},releaseLock(){}})}});
ids.exportAiStart.fire('click');await tick();
check('truncated stream is not reported as success',()=>{assert(ids.exportAiResult.hidden);assert(ids.exportAiStatus.textContent.includes('انجام نشد'));});
exportFetch=async()=>({ok:false,status:409,json:async()=>({reason:'An export is already running.'})});
ids.exportAiStart.fire('click');await tick();
check('concurrent server export conflict is shown without retry',()=>{assert(ids.exportAiStatus.textContent.includes('already running'));assert.equal(fetchCalls,4);});
ids.exportAiMode.value='map';ids.exportAiMode.fire('change');
exportFetch=async(url,options)=>({ok:true,json:async()=>({projects:[{id:'two',root:'C:\\companion'}]})});
ids.exportAiLoadProjects.fire('click');await tick();await tick();
check('companion listing only explicit one GET',()=>{assert.equal(fetchCalls,5);assert(ids.exportAiCompanion.children.some(n=>n.value==='two'));});
ids.exportAiCompanion.value='two';ids.exportAiCompanion.fire('change');
check('combined export automatically selects two projects and disables fixed share field',()=>{assert(ids.exportAiProjects.disabled);assert.equal(ids.exportAiProjects.value,'2');});
const mapFrame=JSON.stringify({type:'complete',result:{mode:'map',folder:'C:\\repo\\AI-Export',files:4,parts:1,bytes:89900,budgetBytes:90000,sharedBudgetBytes:90000,projectCount:2,combinedProjects:2,mapDetailedFiles:3,mapFactsIncluded:12,mapFactsAvailable:20,dependencyFilesSkipped:2,mapParserFallbacks:0,estimatedTokens:20000,mapProjects:[]},folderOpened:true})+'\n';
let sent=false;
exportFetch=async(url,options)=>{requestUrl=url;requestOptions=options;return {ok:true,body:{getReader:()=>({read:async()=>sent?{done:true}:(sent=true,{done:false,value:Buffer.from(mapFrame)}),cancel:async()=>{},releaseLock(){}})}}};
ids.exportAiStart.fire('click');await tick();await tick();
check('combined map sends one POST, exact settings and no navigation',()=>{const q=new URL(requestUrl).searchParams;assert.equal(fetchCalls,6);assert.equal(q.get('mode'),'map');assert.equal(q.get('companionProject'),'two');assert.equal(q.get('sharedBudgetBytes'),'90000');assert.equal(q.get('targetParts'),'1');assert.equal(requestOptions.method,'POST');assert.equal(reloads,0);assert.equal(connectionCount,1);assert(ids.exportAiStatus.textContent.includes('بودجه مشترک دو پروژه'));});
ids.exportAiMode.value='semantic';ids.exportAiMode.fire('change');
const semanticFrame=JSON.stringify({type:'complete',result:{mode:'semantic',folder:'C:\\repo\\AI-Export',files:4,parts:1,bytes:89900,budgetBytes:90000,sharedBudgetBytes:90000,projectCount:2,combinedProjects:2,mapDetailedFiles:3,mapFactsIncluded:12,mapFactsAvailable:20,dependencyFilesSkipped:2,mapParserFallbacks:0,estimatedTokens:20000,mapProjects:[],mapLogicIncluded:8,mapLogicCandidates:20,mapBodiesIncluded:2,mapSchemaIncluded:3,mapSchemaCandidates:5,mapLogicFiles:2},folderOpened:true})+'\n';
sent=false;exportFetch=async(url,options)=>{requestUrl=url;requestOptions=options;return {ok:true,body:{getReader:()=>({read:async()=>sent?{done:true}:(sent=true,{done:false,value:Buffer.from(semanticFrame)}),cancel:async()=>{},releaseLock(){}})}}};
ids.exportAiStart.fire('click');await tick();await tick();
check('semantic mode posts independently with one shared budget and reports logic/schema',()=>{const q=new URL(requestUrl).searchParams;assert.equal(q.get('mode'),'semantic');assert.equal(q.get('companionProject'),'two');assert.equal(q.get('sharedBudgetBytes'),'90000');assert.equal(fetchCalls,7);assert.equal(reloads,0);assert(ids.exportAiStatus.textContent.includes('گزیده منطق'));});
ids.exportAiMode.value='audit';ids.exportAiMode.fire('change');
const auditFrame=JSON.stringify({type:'complete',result:{mode:'audit',folder:'C:/repo/AI-Export',files:50,parts:1,bytes:200000,budgetBytes:90000,combinedProjects:2,auditOverBudget:true,dependencyFilesSkipped:3},folderOpened:true})+'\n';
sent=false;exportFetch=async(url,options)=>{requestUrl=url;requestOptions=options;return {ok:true,body:{getReader:()=>({read:async()=>sent?{done:true}:(sent=true,{done:false,value:Buffer.from(auditFrame)}),cancel:async()=>{},releaseLock(){}})}}};
ids.exportAiStart.fire('click');await tick();await tick();
check('audit mode keeps companion and count, warns of total budget without reload',()=>{const q=new URL(requestUrl).searchParams;assert.equal(fetchCalls,8);assert.equal(q.get('mode'),'audit');assert.equal(q.get('companionProject'),'two');assert.equal(q.get('targetParts'),'1');assert.equal(reloads,0);assert(ids.exportAiStatus.textContent.includes('هیچ سورسی'));});
lifecycle.pagehide();
console.log(passed+' DOM checks passed.');
})().catch(err=>{console.error(err);process.exit(1);});
