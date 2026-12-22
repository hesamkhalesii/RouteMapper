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

function describe(src,ext,semantic=false){
 const facts=[],seen=new Set();let failed=false;
 const add=(priority,text)=>{text=String(text||'').replace(/[\r\n]+/g,' ').trim();if(text.length&&text.length<=500&&!seen.has(text)&&facts.length<1600){seen.add(text);facts.push({priority,text})}};
 const G=n=>{if(!n)return '';try{return generate(n,{compact:true,minified:false,comments:false}).code}catch{return ''}};
 const name=n=>n?.type==='Identifier'?n.name:n?.type==='StringLiteral'?n.value:n?.type==='NumericLiteral'?String(n.value):G(n);
 const literal=n=>n?.type==='StringLiteral'?n.value:'';
 const isSafeRef=s=>typeof s==='string'&&s.length<=180&&!/[\s?#]/.test(s)&&!s.includes('://')&&!s.includes('@:')&&(!s.startsWith('//'));
 const annotation=n=>n?.typeAnnotation?':'+G(n.typeAnnotation):'';
 const param=n=>n?.type==='Identifier'?n.name+(n.optional?'?':'')+annotation(n.typeAnnotation):G(n);
 const sig=(n,k)=>k+(n.typeParameters?G(n.typeParameters):'')+'('+(n.params||[]).map(x=>x.type==='AssignmentPattern'?param(x.left)+'=?':param(x)).join(',')+')'+annotation(n.returnType);
 const signature=(n,k)=>{if(k&&k.length<120)add(3,(n.async?'async ':'')+sig(n,k))};
 const skip=new Set(['start','end','loc','extra','leadingComments','innerComments','trailingComments','comments','tokens','errors']);
 const domain=/order|basket|cart|checkout|payment|price|discount|coupon|wallet|stock|inventory|refund|reserv|transaction|gateway|campaign|credit|shipment|product|auth|validat/i;
 const effect=/save|commit|rollback|reserve|release|cancel|refund|charge|pay|send|publish|status|quantity|stock|price|wallet|coupon|discount|credit|balance|amount|useApi|fetch|navigateTo|router\./i;
 const fnKinds=new Set(['FunctionDeclaration','FunctionExpression','ArrowFunctionExpression','ObjectMethod','ClassMethod','ClassPrivateMethod']);
 const credential=/password|passwd|secret|apikey|api_key|accessToken|refreshToken|connectionString|clientSecret|privateKey|authorization/i;
 let semanticCount=0;
 function detail(priority,text){if(semanticCount<800&&text&&text.length<=490){semanticCount++;add(priority,text)}}
 function exact(n,max=350){
  if(!n||Number.isFinite(n.end)&&Number.isFinite(n.start)&&n.end-n.start>max*12)return '';
  let code=G(n);
  if(n.type==='Identifier'&&n.typeAnnotation)code=param(n);
  if(!code||code.length>max||/[\r\n\t]/.test(code))return '';
  // Avoid emitting obvious credentials in new body excerpts. This is
  // deliberately heuristic and not a claim of complete secret detection.
  if(/BEGIN PRIVATE KEY|AccountKey=|Password=|Bearer [A-Za-z0-9]/i.test(code))return '';
  let suspect=false;
  function visit(x,p){
   if(!x||typeof x!=='object'||suspect)return;
   if(Array.isArray(x)){for(const v of x)visit(v,p);return}
   if(x.type==='StringLiteral'){
    if(x.value.length>=48&&/^[A-Za-z0-9+/_=.-]+$/.test(x.value))suspect=true;
    if(['AssignmentExpression','VariableDeclarator','ObjectProperty','BinaryExpression'].includes(p?.type)&&credential.test(G(p)))suspect=true;
   }
   for(const [key,v] of Object.entries(x))if(!skip.has(key)&&v&&typeof v==='object')visit(v,x);
  }
  visit(n,null);return suspect?'':code;
 }
 function semanticFunction(n,k,lineOffset){
  if(!n.body||!k||k.length>100)return;
  const line=x=>(x?.loc?.start?.line||1)+lineOffset;
  const key=k+'@L'+line(n),b=exact(n.body,275),params=(n.params||[]).map(x=>exact(x,80));
  if(b&&params.every(Boolean)){
   const signature=key+'('+params.join(',')+')'+annotation(n.returnType);
   const fact='logic body '+signature+' '+(n.body.type==='BlockStatement'?b:'=>'+(['ObjectExpression','SequenceExpression'].includes(n.body.type)?'('+b+')':b));
   if(fact.length<=470){detail(effect.test(b)||domain.test(k)?1:3,fact);return}
  }
  const candidates=[];
  function walkPart(x,contexts=[]){
   if(!x||typeof x!=='object')return;
   if(Array.isArray(x)){for(const v of x)walkPart(v,contexts);return}
   if(fnKinds.has(x.type))return;
   let snippet='',priority=5,prefix='';
   if(x.type==='IfStatement'){snippet=exact(x.test,150);prefix='if ';priority=domain.test(k)?1:2}
   else if(x.type==='ReturnStatement'||x.type==='ThrowStatement'){snippet=exact(x,240);priority=1}
   else if(x.type==='ExpressionStatement'||x.type==='VariableDeclaration'){
    snippet=exact(x,240);priority=effect.test(snippet)||/[+*/%]=|[+*/%][0-9]/.test(snippet)?0:3;
   }else if(x.type==='ForOfStatement'||x.type==='ForInStatement'){
     const left=exact(x.left,70),right=exact(x.right,100);if(left&&right)snippet=left+(x.type==='ForOfStatement'?' of ':' in ')+right;prefix='for ';priority=3
   }else if(x.type==='WhileStatement'||x.type==='DoWhileStatement'){snippet=exact(x.test,120);prefix='loop ';priority=3}
   else if(x.type==='SwitchStatement'){snippet=exact(x.discriminant,120);prefix='switch ';priority=3}
   if(snippet){
    const ctx=contexts.join(' > '),fact='logic part '+key+'/L'+line(x)+' '+(ctx?(ctx.length<=140?'['+ctx+'] ':'[nested control @L'+line(x)+'] '):'')+prefix+snippet;
    if(fact.length<=490)candidates.push({priority,line:line(x),fact});
   }
   for(const [key,v] of Object.entries(x)){
    if(skip.has(key)||!v||typeof v!=='object')continue;
    let ctx=contexts;
    if(x.type==='IfStatement'&&['consequent','alternate'].includes(key))ctx=[...contexts,(key==='alternate'?'else ':'if ')+(exact(x.test,75)||'@L'+line(x))];
    else if(['ForStatement','ForOfStatement','ForInStatement','WhileStatement','DoWhileStatement'].includes(x.type)&&key==='body')ctx=[...contexts,'loop@L'+line(x)];
    else if(x.type==='CatchClause'&&key==='body')ctx=[...contexts,'catch@L'+line(x)];
    else if(x.type==='TryStatement'&&key==='finalizer')ctx=[...contexts,'finally@L'+line(x)];
    else if(x.type==='SwitchCase'&&key==='consequent')ctx=[...contexts,'case '+(exact(x.test,60)||'@L'+line(x))];
    walkPart(v,ctx);
   }
  }
  if(n.body.type==='BlockStatement')walkPart(n.body);
  else{const x=exact(n.body,270);if(x)detail(1,'logic part '+key+' =>'+x)}
  candidates.sort((a,b)=>a.priority-b.priority||a.line-b.line);
  for(const x of candidates.slice(0,10))detail(x.priority,x.fact);
 }
 function inspectCode(text,lang,lineOffset=0){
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
    if(semantic){
      const hook=parent?.type==='CallExpression'?name(parent.callee):'';
      const callback=['computed','watch','watchEffect','onMounted','onBeforeMount','onUnmounted','defineEventHandler','defineNuxtRouteMiddleware','defineNuxtPlugin','useAsyncData'].includes(hook)?(scope?scope+'.':'')+hook:'';
      semanticFunction(n,k||callback,lineOffset);
    }
   }
   if(n.type==='VariableDeclarator'&&n.id?.type==='Identifier'){
    let k=n.id.name,call=n.init?.type==='CallExpression'?name(n.init.callee):'';
    if(semantic&&n.init?.type==='CallExpression')local=k;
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
  if(semantic){
   let count=0;
   tree.walkRules(n=>{
    if(count>=80||n.selector.length>100)return;
    const decls=(n.nodes||[]).filter(x=>x.type==='decl').map(x=>x.prop+':'+x.value+(x.important?'!important':''));
    const body=decls.join(';');
    const fact='style part '+n.selector+'{'+body+'}';
    if(body&&fact.length<=330&&!/[\r\n]/.test(fact)&&!fact.includes('data:')){detail(6,fact);count++}
   });
  }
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
     if(semantic&&p.type===7&&['if','else-if','for','show','model','on','bind'].includes(p.name)&&p.exp?.content&&p.exp.content.length<=150&&!/[\r\n]/.test(p.exp.content)){
      const expression=p.exp.content.trim();
      if(!/BEGIN PRIVATE KEY|Bearer [A-Za-z0-9]/i.test(expression))
       detail(['if','for','model','on'].includes(p.name)?3:5,'view part <'+n.tag+'> v-'+p.name+(p.arg?.content?':'+p.arg.content:'')+'='+expression);
     }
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
   for(const block of [d.script,d.scriptSetup])if(block)safe(()=>block.src?add(2,'script '+block.src):inspectCode(block.content,block.lang||'js',Math.max(0,(block.loc?.start?.line||1)-1)));
   if(d.template)safe(()=>{if(d.template.src)add(2,'template '+d.template.src);else if(!d.template.lang||d.template.lang==='html')markupFacts(d.template.ast);else failed=true});
   for(const block of d.styles)safe(()=>{if(block.src)add(2,'style '+block.src);else if(!block.lang||['css','scss'].includes(block.lang))styleFacts(block.content,block.lang||'css');else failed=true});
  });
 }else if(ext==='.css'||ext==='.scss')safe(()=>styleFacts(src,ext.slice(1)));
 else if(ext==='.html'||ext==='.htm')safe(()=>markupFacts(vue.parse(src,{onError:e=>{throw e},comments:false})));
 else if(ext==='.yaml'||ext==='.yml')safe(()=>{for(const d of yaml.parseAllDocuments(src)){if(d.errors.length)throw Error('invalid YAML');if(yaml.isMap(d.contents))for(const p of d.contents.items)add(4,'key '+p.key?.value)}});
 else safe(()=>inspectCode(src,ext.slice(1)));
 return {kind:failed?'Partial':'Map',facts};
}

// Audit compaction: never use the code generator/minifier. Every literal,
// identifier, comment, punctuation token and original line break stays intact.
const auditStrip=new Set(['start','end','loc','range','tokens','errors','extra']);
function auditClean(v,skip=auditStrip){
 if(Array.isArray(v))return v.map(x=>auditClean(x,skip));
 if(v&&typeof v==='object')return Object.fromEntries(Object.keys(v).filter(k=>!skip.has(k)).sort().map(k=>[k,auditClean(v[k],skip)]));
 return v;
}
const auditSame=(a,b)=>a.replace(/[ \t]/g,'')===b.replace(/[ \t]/g,'');
const auditWhitespace=s=>s.replace(/[ \t]/g,'');
function auditCode(src,ext){
 const plugins=['decorators-legacy','importAttributes','explicitResourceManagement'];
 if(['.ts','.tsx','.mts','.cts'].includes(ext))plugins.push('typescript');
 if(['.tsx','.jsx'].includes(ext))plugins.push('jsx');
 const opt={sourceType:'unambiguous',plugins,tokens:true,errorRecovery:false};
 const parse=s=>babel.parse(s,opt),orig=parse(src);
 const signature=(s,p)=>p.tokens.map(t=>[t.type.label||t.type,s.slice(t.start,t.end)]);
 const tok=signature(src,orig),base=auditClean(orig.program);
 for(const mode of [0,1,2]){
  try{
   let out='',end=0,prev='';
   for(const t of orig.tokens){
    const token=src.slice(t.start,t.end),gap=src.slice(end,t.start);
    if(!/^\s*$/u.test(gap))throw Error('non-whitespace token gap');
    let g=gap;
    if(/[\r\n]/.test(g))g=auditWhitespace(g); 
    else if(/^[ \t]+$/.test(g)){
     const a=prev.slice(-1),b=token.slice(0,1),word=/[\p{ID_Continue}$]/u,punct=/[+\-/<>=!&|?*.:%^~]/;
     if(mode===0)g=word.test(a)&&word.test(b)||punct.test(a)&&punct.test(b)||prev.startsWith('//')?' ':'';
     else if(mode===1)g=/[;,{}()[\]]/.test(a)||/[;,{}()[\]]/.test(b)?'':' ';
     else g=' ';
    }
    out+=g+token;end=t.end;prev=token;
   }
   out+=src.slice(end);
   const check=parse(out);
   if(auditSame(src,out)&&equal(tok,signature(out,check))&&equal(base,auditClean(check.program)))return out;
  }catch{}
 }
 throw Error('audit source token/AST mismatch');
}
function auditMarkup(src,html=false){
 const parse=s=>vue.parse(s,{onError:e=>{throw e},comments:true,whitespace:'preserve'});
 const ast=parse(src),protectedSpans=[],tagSpans=[];
 function walk(n){
  if(n.type===2&&(html||n.loc.source.trim())||n.type===3||n.type===5)protectedSpans.push([n.loc.start.offset,n.loc.end.offset]);
  if(n.type===1){
   for(const p of n.props||[])protectedSpans.push([p.loc.start.offset,p.loc.end.offset]);
   if(html&&n.props?.length)tagSpans.push([n.loc.start.offset,n.props[n.props.length-1].loc.end.offset]);
   if(/^(pre|textarea|script|style)$/i.test(n.tag)){protectedSpans.push([n.loc.start.offset,n.loc.end.offset]);return}
  }
  for(const c of n.children||[])walk(c);
 }
 walk(ast);
 // Sorted intervals, linear sweep. Preserve directive values, raw text and comments.
 protectedSpans.sort((a,b)=>a[0]-b[0]);let i=0,coveredEnd=0;
 const edits=[];
 for(const m of src.matchAll(/^[ \t]+/gm)){
  const a=m.index,b=a+m[0].length;
  while(i<protectedSpans.length&&protectedSpans[i][0]<b){coveredEnd=Math.max(coveredEnd,protectedSpans[i++][1]);}
  if(a>=coveredEnd&&(!html||tagSpans.some(([x,y])=>a>=x&&b<=y)))edits.push([a,b,'']);
 }
 let out=src;for(const [a,b,v] of edits.reverse())out=out.slice(0,a)+v+out.slice(b);
 const skip=new Set(['loc','source','innerLoc','nameLoc','codegenNode']);
 if(!auditSame(src,out)||!equal(auditClean(ast,skip),auditClean(parse(out),skip)))throw Error('audit markup AST mismatch');
 // Vue render code validates meaningful whitespace and every expression. Plain
 // HTML text is protected, and no generative formatting is attempted.
 if(!html){
  const compile=s=>vue.compile(s,{mode:'module',whitespace:'preserve',comments:true,onError:e=>{throw e}}).code;
  if(compile(src)!==compile(out))throw Error('audit Vue render mismatch');
 }
 return out;
}
function auditCss(src,ext){
 const parse=ext==='.scss'?scss.parse:postcss.parse,root=parse(src),copy=root.clone();
 function fp(n){const o={type:n.type};for(const k of ['name','params','selector','prop','value','important','text','variable'])if(n[k]!==undefined)o[k]=n[k];
  for(const k of ['value','selector','params','important'])if(n.raws[k]!==undefined)o['raw_'+k]=n.raws[k];
  if(n.nodes)o.nodes=n.nodes.map(fp);return o;
 }
 copy.walk(n=>{
  for(const k of ['before','after','between'])if(typeof n.raws[k]==='string'&&/^[\s:]*$/.test(n.raws[k])){
   // Custom property values can contain meaningful leading whitespace.
   if(k==='between'&&n.type==='decl'&&n.prop.startsWith('--'))continue;
   n.raws[k]=auditWhitespace(n.raws[k]);
  }
 });
 if(typeof copy.raws.after==='string')copy.raws.after=auditWhitespace(copy.raws.after);
 const out=copy.toString(ext==='.scss'?scss.stringify:undefined);
 if(!auditSame(src,out)||!equal(fp(root),fp(parse(out))))throw Error('audit stylesheet structure changed');
 return out;
}
function auditVue(src){
 const parse=s=>{const p=sfc.parse(s,{filename:'Component.vue',sourceMap:false});if(p.errors.length)throw Error('SFC parse failed');return p.descriptor};
 const d=parse(src),edits=[];
 const apply=(b,fn)=>{if(!b||b.src||!b.content)return;const text=fn(b.content);if(text!==b.content)edits.push([b.loc.start.offset,b.loc.end.offset,text])};
 if(!d.template?.lang||d.template.lang==='html')apply(d.template,b=>auditMarkup(b));
 for(const b of [d.script,d.scriptSetup])if(b&&['js','jsx','ts','tsx','mts','cts'].includes(b.lang||'js'))apply(b,s=>auditCode(s,'.'+(b.lang||'js')));
 for(const b of d.styles)if(!b.lang||['css','scss'].includes(b.lang))apply(b,s=>auditCss(s,b.lang==='scss'?'.scss':'.css'));
 let out=src;for(const [a,b,v] of edits.sort((a,b)=>b[0]-a[0]))out=out.slice(0,a)+v+out.slice(b);
 const check=parse(out),shape=x=>[x.template,x.script,x.scriptSetup,...x.styles,...x.customBlocks].map(b=>b?{type:b.type,attrs:b.attrs,lang:b.lang,src:b.src}:null);
 if(!auditSame(src,out)||!equal(shape(d),shape(check)))throw Error('audit SFC structure changed');
 return out;
}
function audit(src,ext){
 try{
  let out;
  if(['.js','.mjs','.cjs','.ts','.tsx','.mts','.cts','.jsx'].includes(ext))out=auditCode(src,ext);
  else if(ext==='.vue')out=auditVue(src);
  else if(ext==='.css'||ext==='.scss')out=auditCss(src,ext);
  else if(ext==='.html'||ext==='.htm')out=auditMarkup(src,true);
  else return {content:src,kind:'Unsupported',reason:'Audit: original grammar preserved'};
  if(!auditSame(src,out))throw Error('audit line/token mismatch');
  return Buffer.byteLength(out)<Buffer.byteLength(src)?{content:out,kind:'Compacted'}:{content:src,kind:'AlreadyCompact'};
 }catch(e){return {content:src,kind:'ParserFallback',reason:'Audit: original preserved; '+String(e.message||e).slice(0,130)}}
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
  try{const r=JSON.parse(line);const result=r.operation==='describe'||r.operation==='semantic'?describe(r.source,r.ext,r.operation==='semantic'):r.operation==='audit'?audit(r.source,r.ext):compact(r.source,r.ext);process.stdout.write(JSON.stringify(result)+'\n');}
  catch(e){process.stdout.write(JSON.stringify({kind:'ParserFallback',reason:'invalid worker input'})+'\n');}
 });
}
module.exports={compact,audit,describe,code,vueFile,template,css};
