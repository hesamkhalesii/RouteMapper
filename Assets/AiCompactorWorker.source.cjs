'use strict';
const readline=require('node:readline');
const babel=require('@babel/parser');
const generate=require('@babel/generator').default;
const vue=require('@vue/compiler-dom');
const sfc=require('@vue/compiler-sfc');
const postcss=require('postcss');
const scss=require('postcss-scss');
const yaml=require('yaml');
const ignored=new Set(['start','end','loc','extra','leadingComments','innerComments','trailingComments','comments','tokens','errors']);
function canonical(v){
 if(Array.isArray(v))return v.map(canonical);
 if(v&&typeof v==='object'){
  const o={};for(const k of Object.keys(v).sort())if(!ignored.has(k)&&v[k]!==undefined)o[k]=canonical(v[k]);return o;
 }
 return v;
}
const equal=(a,b)=>JSON.stringify(a)===JSON.stringify(b);
const important=s=>/[@#](?:ts-|jsx|license|preserve|vite-ignore|__PURE__|__NO_SIDE_EFFECTS__|__INLINE__)|eslint|prettier-ignore|istanbul|^!/i.test(s);
function code(src,ext){
 const plugins=['decorators-legacy','importAttributes','explicitResourceManagement'];
 if(['.ts','.tsx','.mts','.cts'].includes(ext))plugins.push('typescript');
 if(['.tsx','.jsx'].includes(ext))plugins.push('jsx');
 const opt={sourceType:'unambiguous',plugins,allowReturnOutsideFunction:false,errorRecovery:false};
 const original=babel.parse(src,opt);
 if(original.errors.length)throw Error('syntax errors');
 // Babel's aggressive printer can omit empty constructor parentheses and even
 // associated TS type arguments. Always try the compact non-minifying printer
 // too, and accept a candidate only after an exact normalized AST match.
 const baseline=canonical(original.program),valid=[];
 for(const minified of [false,true]){
  try{
   const candidate=generate(original,{compact:true,minified,comments:true,shouldPrintComment:important,jsescOption:{minimal:true}}).code;
   const parsed=babel.parse(candidate,opt);
   if(parsed.errors.length||!equal(baseline,canonical(parsed.program)))continue;
   if((original.comments||[]).some(c=>important(c.value)&&!candidate.includes(c.value)))continue;
   valid.push(candidate);
  }catch{}
 }
 if(!valid.length)throw Error('AST mismatch');
 return valid.reduce((a,b)=>Buffer.byteLength(a)<=Buffer.byteLength(b)?a:b);

}
function css(src,ext){
 const parse=ext==='.scss'?scss.parse:postcss.parse;
 const original=parse(src);
 const copy=original.clone();
 copy.walkComments(n=>{if(!important(n.text))n.remove()});
 const fingerprint=root=>{
  function visit(n){const o={type:n.type};for(const k of ['name','params','selector','prop','value','important','text','variable'])if(n[k]!==undefined)o[k]=n[k];if(n.nodes)o.nodes=n.nodes.map(visit);return o}
  return visit(root);
 };
 // Keep original selector, value and at-rule tokens. Drop only structural indentation
 // and separator whitespace, not whitespace inside custom-property values.
 copy.walk(n=>{
  n.raws.before='';n.raws.after='';
  if(n.type==='decl') {
   n.raws.between=':';
   if(n.important)n.raws.important='!important';
  } else if(n.type==='rule'||n.type==='atrule')n.raws.between='';
 });
 copy.raws.after='';
 const candidate=copy.toString(ext==='.scss'?scss.stringify:undefined);
 if(!equal(fingerprint(copy),fingerprint(parse(candidate))))throw Error('CSS/SCSS structure changed');
 return candidate;
}
function domCanonical(n){
 if(Array.isArray(n))return n.map(domCanonical);
 if(n&&typeof n==='object'){
  const o={};for(const k of Object.keys(n).sort())if(!['loc','source','innerLoc','nameLoc','codegenNode','helpers','components','directives','hoists','imports','cached','temps','transformed','ssrCodegenNode'].includes(k)&&n[k]!==undefined)o[k]=domCanonical(n[k]);
  return o;
 }return n;
}
function template(src, plainHtml=false){
 const parse=(s,whitespace='condense')=>vue.parse(s,{onError:e=>{throw e},comments:true,whitespace});
 const original=parse(src);
 const changes=[];
 function walk(n){
  if(n.type===1){
   // Compact whitespace between the element name and attribute tokens, preserving
   // attribute values exactly, including embedded expressions and quoted whitespace.
   let start=n.loc.start.offset;
   const name=/^<[^\s/>]+/.exec(src.slice(start));if(!name)return;
   let end=start+name[0].length,q='';
   for(;end<src.length;end++){const c=src[end];if(q){if(c===q)q='';}else if(c==='"'||c==="'")q=c;else if(c==='>')break;}
   if(end<src.length){
    let raw=src.slice(start,end+1),out='',quote='',space=false;
    for(const c of raw){if(quote){out+=c;if(c===quote)quote='';continue;}if(c==='"'||c==="'"){if(space&&out&&!/[=<]$/.test(out))out+=' ';space=false;quote=c;out+=c;continue;}if(/\s/.test(c)){space=true;continue;}if(space&&out&&!/[=</]$/.test(out)&&!/[=>/]/.test(c))out+=' ';space=false;out+=c;}
    if(out!==raw)changes.push([start,end+1,out]);
   }
  }
  for(const c of n.children||[])walk(c);
 }
 walk(original);
 let candidate=src;
 for(const [a,b,v] of changes.sort((a,b)=>b[0]-a[0]))candidate=candidate.slice(0,a)+v+candidate.slice(b);
 const fingerprint=domCanonical(original);
 const preservedFingerprint=domCanonical(parse(src,'preserve'));
 // Preserve raw HTML inter-tag whitespace (CSS may make the gap visible).
 // Vue template compaction must match both compiler whitespace modes.
 const noIndent=candidate.replace(/>[\t \r\n]+</g,m=>m.includes('\n')?'><':m).trim();
 const oneNewline=candidate.replace(/>[\t \r\n]+</g,m=>m.includes('\n')?'>\n<':m).trim();
 for(const attempt of plainHtml?[candidate]:[noIndent,oneNewline,candidate]){
  try{if(equal(fingerprint,domCanonical(parse(attempt)))&&equal(preservedFingerprint,domCanonical(parse(attempt,'preserve'))))return attempt;}catch{}
 }
 throw Error('template structure changed');
}
function htmlFile(src){
 let out=template(src,true);
 const ast=vue.parse(out,{onError:e=>{throw e},whitespace:'preserve',comments:true});
 const edits=[];
 function walk(n){
  if(n.type===1&&(n.tag==='style'||n.tag==='script')&&n.children?.length===1&&n.children[0].type===2){
   const attr=k=>n.props?.find(p=>p.type===6&&p.name===k)?.value?.content;
   const t=attr('type')||'',c=n.children[0],a=c.loc.start.offset,b=c.loc.end.offset,body=out.slice(a,b);
   try{
    let candidate;
    if(n.tag==='style'&&(!t||t==='text/css'))candidate=css(body,'.css');
    else if(n.tag==='script'&&!attr('src')&&(!t||/^(module|text\/javascript|application\/javascript)$/.test(t)))candidate=code(body,'.js');
    if(candidate!==undefined&&Buffer.byteLength(candidate)<Buffer.byteLength(body)&&!/<\/(?:script|style)/i.test(candidate))edits.push([a,b,candidate]);
   }catch{}
  }
  for(const c of n.children||[])walk(c);
 }
 walk(ast);for(const [a,b,v] of edits.sort((a,b)=>b[0]-a[0]))out=out.slice(0,a)+v+out.slice(b);
 vue.parse(out,{onError:e=>{throw e},whitespace:'preserve',comments:true});
 return out;
}
function vueFile(src){
 const parsed=sfc.parse(src,{filename:'Component.vue',sourceMap:false});
 if(parsed.errors.length)throw Error('SFC parse failed');
 const d=parsed.descriptor,edits=[];
 const apply=(block,fn)=>{
  if(!block||block.src||!block.content)return;
  try{const c=fn(block.content);if(Buffer.byteLength(c)<Buffer.byteLength(block.content))edits.push([block.loc.start.offset,block.loc.end.offset,c]);}catch{}
 };
 apply(d.template,body=>(!d.template.lang||d.template.lang==='html')?template(body):body);
 for(const block of [d.script,d.scriptSetup])apply(block,body=>{let lang=block.lang||'js';return ['ts','tsx','js','jsx','mts','cts'].includes(lang)?code(body,'.'+lang):body});
 for(const block of d.styles)apply(block,body=>!block.lang||['css','scss'].includes(block.lang)?css(body,block.lang==='scss'?'.scss':'.css'):body);
 let out=src;for(const [a,b,v] of edits.sort((a,b)=>b[0]-a[0]))out=out.slice(0,a)+v+out.slice(b);
 const check=sfc.parse(out,{filename:'Component.vue',sourceMap:false});if(check.errors.length)throw Error('generated SFC invalid');
 const attrs=x=>x?{type:x.type,attrs:x.attrs,lang:x.lang,src:x.src}:null;
 const shape=x=>[attrs(x.template),attrs(x.script),attrs(x.scriptSetup),x.styles.map(attrs),x.customBlocks.map(attrs)];
 if(!equal(shape(d),shape(check.descriptor)))throw Error('SFC block structure changed');
 return out;
}
function yamlCompact(src){
 const parse=s=>yaml.parseAllDocuments(s,{strict:true,keepSourceTokens:true});
 const normalize=docs=>docs.map(d=>{
  if(d.errors.length)throw Error('invalid YAML');
  const clean=node=>{if(!node)return;if(node.comment&&!important(node.comment))node.comment=undefined;if(node.commentBefore&&!important(node.commentBefore))node.commentBefore=undefined;node.spaceBefore=false};
  clean(d);
  yaml.visit(d,(_,node)=>{clean(node)});
  return d.toString({indent:1,lineWidth:0,flowCollectionPadding:false});
 });
 const originals=parse(src);
 const printed=normalize(originals).join('');
 if(equal(normalize(parse(printed)),normalize(parse(src))))return printed;
 return src;
}

function describe(src,ext){
 const facts=[],seen=new Set();let failed=false;
 const add=(priority,text)=>{text=String(text||'').replace(/[\r\n]+/g,' ').trim();if(text.length&&text.length<=500&&!seen.has(text)&&facts.length<1600){seen.add(text);facts.push({priority,text})}};
 const G=n=>{if(!n)return '';try{return generate(n,{compact:true,minified:false,comments:false}).code}catch{return ''}};
 const name=n=>n?.type==='Identifier'?n.name:n?.type==='StringLiteral'?n.value:n?.type==='NumericLiteral'?String(n.value):G(n);
 const literal=n=>n?.type==='StringLiteral'?n.value:'';
 const isSafeRef=s=>typeof s==='string'&&s.length<=180&&!/[\s?#]/.test(s)&&!s.includes('://')&&!s.includes('@:')&&(!s.startsWith('//'));
 const sig=(n,k)=>k+(n.typeParameters?G(n.typeParameters):'')+'('+(n.params||[]).map(x=>x.type==='AssignmentPattern'?G(x.left)+'=?':G(x)).join(',')+')'+G(n.returnType);
 const signature=(n,k)=>{if(k&&k.length<120)add(3,(n.async?'async ':'')+sig(n,k))};
 const skip=new Set(['start','end','loc','extra','leadingComments','innerComments','trailingComments','comments','tokens','errors']);
 function inspectCode(text,lang){
  const plugins=['decorators-legacy','importAttributes','explicitResourceManagement'];
  if(['ts','tsx','mts','cts'].includes(lang))plugins.push('typescript');
  if(['jsx','tsx'].includes(lang))plugins.push('jsx');
  const ast=babel.parse(text,{sourceType:'unambiguous',plugins});
  function walk(n,parent,scope){
   if(!n||typeof n!=='object')return;
   if(Array.isArray(n)){for(const v of n)walk(v,parent,scope);return}
   let local=scope;
   if(n.type==='ImportDeclaration'||n.type==='ExportAllDeclaration'||n.type==='ExportNamedDeclaration'){
    if(isSafeRef(n.source?.value))add(3,'import '+n.source.value);
    if(n.type==='ExportNamedDeclaration')for(const x of n.specifiers||[])add(2,'export '+name(x.exported));
   }
   if(n.type==='FunctionDeclaration'||n.type==='FunctionExpression'||n.type==='ArrowFunctionExpression'||n.type==='ObjectMethod'||n.type==='ClassMethod'){
    let k=n.id?.name||(parent?.type==='VariableDeclarator'?name(parent.id):parent?.type==='ObjectProperty'?name(parent.key):name(n.key));
    if(k){signature(n,k);local=k;}
   }
   if(n.type==='VariableDeclarator'&&n.id?.type==='Identifier'){
    let k=n.id.name,call=n.init?.type==='CallExpression'?name(n.init.callee):'';
    if(['ref','reactive','computed','shallowRef','toRef','useState','defineStore','useRuntimeConfig','useRoute','useRouter'].includes(call))
     add(3,k+':'+call+(n.init.typeParameters?G(n.init.typeParameters):''));
    if(n.id.typeAnnotation)add(4,k+G(n.id.typeAnnotation));
    if(['defineProps','defineEmits','defineExpose','defineModel','withDefaults'].includes(call)){
     if(n.init.typeParameters)add(2,call+G(n.init.typeParameters));
     else if(n.init.arguments[0]?.type==='ArrayExpression')add(2,call+'('+n.init.arguments[0].elements.map(name).join(',')+')');
     else if(n.init.arguments[0]?.type==='ObjectExpression')add(2,call+'('+n.init.arguments[0].properties.map(x=>name(x.key)).filter(Boolean).join(',')+')');
    }
   }
   if(['TSTypeAliasDeclaration','TSInterfaceDeclaration','TSEnumDeclaration','ClassDeclaration'].includes(n.type)){
    const k=n.id?.name;
    if(k){
     add(2,n.type.replace(/^TS/,'').replace(/Declaration$/,'')+' '+k+(n.typeParameters?G(n.typeParameters):''));
     if(n.type==='TSTypeAliasDeclaration')add(4,G(n));
     if(n.type==='TSInterfaceDeclaration')for(const m of n.body.body)add(4,k+'.'+G(m));
     if(n.type==='TSEnumDeclaration')for(const m of n.members)add(4,k+'.'+G(m));
    }
   }
   if(['MemberExpression','OptionalMemberExpression'].includes(n.type)&&['useApi','$api','api'].includes(name(n.object))){
    const k=name(n.property);if(/^[\w$]+$/.test(k)){add(1,'API '+k);if(local)add(2,local+'->'+k)}
   }
   if(['CallExpression','OptionalCallExpression'].includes(n.type)){
    const k=name(n.callee),arg=n.arguments?.[0];
    if(k==='useRequestCenter'&&isSafeRef(literal(arg))&&literal(arg)){
     const alias=parent?.type==='ObjectProperty'?name(parent.key):parent?.type==='VariableDeclarator'?name(parent.id):'';
     const verb=literal(n.arguments[1]).toUpperCase();
     add(0,(alias?alias+'=':'')+(verb||'?')+' '+literal(arg));
    }
    if(['navigateTo','useFetch','$fetch','fetch'].includes(k)&&literal(arg).startsWith('/')&&isSafeRef(literal(arg)))add(2,k+' '+literal(arg));
    if(['onMounted','onBeforeMount','onUnmounted','watch','watchEffect','definePageMeta','defineNuxtRouteMiddleware','defineEventHandler','defineNuxtPlugin','useHead','useAsyncData','useSchemaOrg'].includes(k))add(4,'hook '+k);
    if(k==='defineNuxtConfig'&&arg?.type==='ObjectExpression'){
     for(const p of arg.properties){
      const key=name(p.key); if(!key)continue;add(2,'config '+key);
      if(['css','modules','plugins'].includes(key)&&p.value?.type==='ArrayExpression')
       for(const v of p.value.elements){const ref=literal(v);if(ref&&isSafeRef(ref))add(1,key+' '+ref)}
     }
    }
   }
   for(const [key,v] of Object.entries(n))if(!skip.has(key)&&v&&typeof v==='object')walk(v,n,local);
  }
  walk(ast.program,null,'');
 }
 function styleFacts(text,lang){
  const tree=(lang==='scss'?scss.parse:postcss.parse)(text);
  let rules=0,media=0,variables=0;tree.walkRules(()=>rules++);tree.walkAtRules('media',()=>media++);tree.walkDecls(n=>{if(n.prop.startsWith('--')||n.prop.startsWith('$'))variables++});
  add(3,'style rules='+rules+', media='+media+', variables='+variables);
  tree.walkAtRules(n=>{if(['import','use','forward'].includes(n.name)&&n.params.length<180&&!n.params.includes('://'))add(2,'@'+n.name+' '+n.params);
   else if(['media','supports','keyframes','container','layer'].includes(n.name))add(5,'@'+n.name+' '+n.params)});
  tree.walkDecls(n=>{if(n.prop.startsWith('--')||n.prop.startsWith('$'))add(5,'var '+n.prop)});
  tree.walkRules(n=>{if(n.selector.length<=180)add(7,n.selector)});
 }
 function markupFacts(ast){
  const visit=n=>{
   if(!n||typeof n!=='object')return;
   if(n.type===1){
    if(n.tagType===1||/^[A-Z]/.test(n.tag))add(2,'component '+n.tag);
    else if(['form','input','select','textarea','button','table','dialog','video','canvas','script','style','link','meta'].includes(n.tag))add(4,'tag '+n.tag);
    for(const p of n.props||[]){
     const val=p.value?.content;
     if(p.type===7&&p.name==='on'&&p.arg?.content&&p.exp?.content&&/^[\w$.]+(?:\([^)]{0,60}\))?$/.test(p.exp.content.trim()))add(4,'on:'+p.arg.content+'='+p.exp.content.trim());
     else if(p.type===7&&p.name==='model'&&/^[\w$.]+$/.test(p.exp?.content||''))add(3,'model '+p.exp.content);
     else if(p.type===6&&['to','href','action'].includes(p.name)&&val?.startsWith('/')&&isSafeRef(val))add(3,p.name+' '+val);
     else if(p.type===6&&['id','name','type'].includes(p.name)&&/^[\w-]{1,60}$/.test(val||''))add(5,p.name+'='+val);
    }
   }
   for(const child of n.children||[])visit(child);
  };visit(ast);
 }
 const safe=fn=>{try{fn()}catch{failed=true}};
 if(ext==='.vue'){
  safe(()=>{
   const {descriptor:d,errors}=sfc.parse(src,{filename:'Component.vue',sourceMap:false});if(errors.length)failed=true;
   for(const block of [d.script,d.scriptSetup])if(block)safe(()=>block.src?add(2,'script '+block.src):inspectCode(block.content,block.lang||'js'));
   if(d.template)safe(()=>{if(d.template.src)add(2,'template '+d.template.src);else if(!d.template.lang||d.template.lang==='html')markupFacts(d.template.ast);else failed=true});
   for(const block of d.styles)safe(()=>{if(block.src)add(2,'style '+block.src);else if(!block.lang||['css','scss'].includes(block.lang))styleFacts(block.content,block.lang||'css');else failed=true});
  });
 }else if(ext==='.css'||ext==='.scss')safe(()=>styleFacts(src,ext.slice(1)));
 else if(ext==='.html'||ext==='.htm')safe(()=>markupFacts(vue.parse(src,{onError:e=>{throw e},comments:false})));
 else if(ext==='.yaml'||ext==='.yml')safe(()=>{for(const d of yaml.parseAllDocuments(src)){if(d.errors.length)throw Error('invalid YAML');if(yaml.isMap(d.contents))for(const p of d.contents.items)add(4,'key '+p.key?.value)}});
 else safe(()=>inspectCode(src,ext.slice(1)));
 return {kind:failed?'Partial':'Map',facts};
}

function compact(src,ext){
 try{
  let out;
  if(['.ts','.tsx','.mts','.cts','.jsx'].includes(ext))out=code(src,ext);
  else if(ext==='.vue')out=vueFile(src);
  else if(ext==='.html'||ext==='.htm')out=htmlFile(src);
  else if(ext==='.scss'||ext==='.css')out=css(src,ext);
  else if(ext==='.yaml'||ext==='.yml')out=yamlCompact(src);
  else return {content:src,kind:'Unsupported'};
  return Buffer.byteLength(out)<Buffer.byteLength(src)?{content:out,kind:'Compacted'}:{content:src,kind:'AlreadyCompact'};
 }catch(e){return {content:src,kind:'ParserFallback',reason:String(e.message||e).slice(0,200)}}
}
if(require.main===module){
 const input=readline.createInterface({input:process.stdin,crlfDelay:Infinity});
 input.on('line',line=>{
  try{const r=JSON.parse(line);const result=r.operation==='describe'?describe(r.source,r.ext):compact(r.source,r.ext);process.stdout.write(JSON.stringify(result)+'\n');}
  catch(e){process.stdout.write(JSON.stringify({kind:'ParserFallback',reason:'invalid worker input'})+'\n');}
 });
}
module.exports={compact,describe,code,vueFile,template,css};
