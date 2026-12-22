const assert=require('node:assert/strict');
const {spawnSync}=require('node:child_process');
const path=require('node:path');
const cases=[
 {ext:'.ts',source:'const queue = new Map<number, (time: number) => void>();',verify:r=>r.kind==='Compacted'&&r.content.includes('new Map<number,(time:number)=>void>()')},
 {ext:'.ts',source:'import type { Foo } from "x"\nconst count : number = 1\nconst f = (a : Foo): Foo => a',verify:r=>r.kind==='Compacted'&&r.content.includes('count:number')&&r.content.includes('import type')},
 {ext:'.tsx',source:'type P = { name: string };const E = (p: P) => <div> A  B {p.name} </div>;',verify:r=>r.kind==='Compacted'&&r.content.includes('A  B')&&r.content.includes('name:string')},
 {ext:'.vue',source:'<template>\n <div  class="x" >\n<span>{{ count }}</span>\n</div>\n</template>\n<script setup lang="ts">\nconst count: number = 1\n</script>\n<style scoped>\n.x { color: red; }\n</style>',verify:r=>r.kind==='Compacted'&&r.content.includes('count:number=1')&&r.content.includes('{{ count }}')&&r.content.includes('.x{color:red;}')},
 {ext:'.vue',source:'<template><pre>\n   a  b\n</pre></template>',verify:r=>r.content.includes('\n   a  b\n')},
 {ext:'.html',source:'<div>\n  <span>a</span>\n  <span>b</span>\n</div>',verify:r=>r.content.includes('</span>\n  <span>')},
 {ext:'.yaml',source:'# ordinary\nname: build\n\njobs:\n    build:\n      run: |\n        a\n        b\n',verify:r=>r.kind==='Compacted'&&r.content.includes('run: |')&&r.content.includes('a\n')&&r.content.includes('b\n')},
 {ext:'.scss',source:'.a {\n color: red;\n &:hover { color: blue; }\n}',verify:r=>r.kind==='Compacted'&&r.content.includes('&:hover')},
 {ext:'.ts',source:'const broken: = ;',verify:r=>r.kind==='ParserFallback'&&r.content==='const broken: = ;'},
 {ext:'.ts',source:'// @ts-expect-error\nconst x: number = "hello";',verify:r=>r.content.includes('@ts-expect-error')&&r.content.includes('hello')}
];
const worker=path.join(__dirname,'../Assets/AiCompactorWorker.cjs');
const p=spawnSync(process.execPath,[worker],{input:cases.map(({ext,source})=>JSON.stringify({ext,source})).join('\n')+'\n',encoding:'utf8',timeout:20000,maxBuffer:2*1024*1024});
assert.equal(p.status,0,p.stderr);const lines=p.stdout.trim().split('\n').map(JSON.parse);assert.equal(lines.length,cases.length);
cases.forEach((c,i)=>{assert(c.verify(lines[i]),c.ext+': '+JSON.stringify(lines[i]));console.log('PASS: advanced worker '+(i+1)+' '+c.ext)});console.log(cases.length+' worker checks passed.');
// Semantic output contains declared facts, never a copied code body.
const descriptions=[
 {ext:'.html',source:'<!DOCTYPE html><html><head><style> .a { color: red; } </style></head><body><form><input name="email"></form></body></html>',verify:r=>r.kind==='Map'&&r.facts.some(f=>f.text==='tag form')},
 {ext:'.scss',source:'$foo: red; .main { color: $foo; @media print {color: black}}',verify:r=>r.kind==='Map'&&r.facts.some(f=>f.text.startsWith('style rules='))&&r.facts.some(f=>f.text==='var $foo')},
 {ext:'.ts',source:"export const useApi={create:useRequestCenter('Order/Create','POST')}; const x=()=>useApi.create();",verify:r=>r.kind==='Map'&&r.facts.some(f=>f.text==='create=POST Order/Create')&&r.facts.some(f=>f.text==='x->create')},
 {ext:'.vue',source:'<template><ProductCard @click="buy" /></template><script setup>const buy=()=>useApi.create()</script>',verify:r=>r.kind==='Map'&&r.facts.some(f=>f.text==='component ProductCard')},
 {ext:'.ts',source:'const broken: = ;',verify:r=>r.kind==='Partial'}
];
const d=spawnSync(process.execPath,[worker],{input:descriptions.map(({ext,source})=>JSON.stringify({ext,source,operation:'describe'})).join('\n')+'\n',encoding:'utf8',timeout:20000});
assert.equal(d.status,0,d.stderr);
d.stdout.trim().split('\n').map(JSON.parse).forEach((r,i)=>{assert(descriptions[i].verify(r),JSON.stringify(r));console.log('PASS: map worker '+descriptions[i].ext)});
const html=spawnSync(process.execPath,[worker],{input:JSON.stringify({ext:'.html',source:'<!DOCTYPE html><html><head><style> .a { color: red; } </style></head><body><script> const value = 1; </script><pre> a  b </pre></body></html>'})+'\n',encoding:'utf8',timeout:20000});
const compactHtml=JSON.parse(html.stdout);
assert(compactHtml.kind==='Compacted'&&compactHtml.content.includes('.a{color:red;}')&&compactHtml.content.includes('const value=1')&&compactHtml.content.includes('<pre> a  b </pre>'),JSON.stringify(compactHtml));console.log('PASS: HTML embedded style/script compaction preserves pre');
const semantics=[
 {ext:'.ts',source:'const price=(p:number,d:number)=>p-(p*d/100);',verify:r=>r.facts.some(f=>f.text.includes('logic body price@L')&&f.text.includes('p:number,d:number')&&f.text.includes('p-p*d/100'))},
 {ext:'.vue',source:'<template><button v-if="price>0" @click="buy">Buy</button></template><script setup>const price=computed(()=>100-15);const buy=()=>useApi.create()</script><style>.buy {display:flex;color:red}</style>',verify:r=>r.facts.some(f=>f.text.includes('logic body price.computed@L'))&&r.facts.some(f=>f.text.includes('view part <button> v-if=price>0'))&&r.facts.some(f=>f.text.includes('style part .buy{display:flex;color:red}'))},
 {ext:'.ts',source:'function checkout(ok){ if(ok){store.total=price*quantity;awaitNever();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong();doSomethingVeryLong()}else{store.status=2;} }',verify:r=>r.facts.some(f=>f.text.includes('logic part checkout@L')&&f.text.includes('[if ok]')&&f.text.includes('store.total=price*quantity'))&&r.facts.some(f=>f.text.includes('[else ok]')&&f.text.includes('store.status=2'))},
 {ext:'.ts',source:'const authenticate=()=>{const apiKey="PRIVATE_TEST_LITERAL";return apiKey;}',verify:r=>!JSON.stringify(r).includes('PRIVATE_TEST_LITERAL')},
 {ext:'.ts',source:'const broken: = ;',verify:r=>r.kind==='Partial'}
];
const sem=spawnSync(process.execPath,[worker],{input:semantics.map(({ext,source})=>JSON.stringify({ext,source,operation:'semantic'})).join('\n')+'\n',encoding:'utf8',timeout:20000,maxBuffer:2*1024*1024});
assert.equal(sem.status,0,sem.stderr);const semLines=sem.stdout.trim().split('\n').map(JSON.parse);assert.equal(semLines.length,semantics.length);
semLines.forEach((r,i)=>{assert(semantics[i].verify(r),JSON.stringify(r));console.log('PASS: semantic worker '+semantics[i].ext)});

// Audit does not change a single non-horizontal-whitespace character, including
// comments, punctuation, literal spellings or original CRLF/LF sequences.
const auditCases=[
 {ext:'.ts',source:'  // comment\r\n  const f = (x: number) => x + 1;\r\n  const s = " a  b ";\n',verify:r=>r.kind==='Compacted'&&r.content.includes('// comment')&&r.content.includes('" a  b "')},
 {ext:'.js',source:'  const broken = ;\n',verify:(r,c)=>r.kind==='ParserFallback'&&r.content===c.source},
 {ext:'.vue',source:'<template>\n  <pre>\n    x  y\n  </pre>\n  <button @click="f">OK</button>\n</template>\n<script setup lang="ts">\n  const f = () => 2 + 3;\n</script>\n<style>\n .x { color: red; }\n</style>',verify:r=>r.kind==='Compacted'&&r.content.includes('<pre>\n    x  y\n  </pre>')&&r.content.includes('const f=()=>2+3;')},
 {ext:'.vue',source:'<template><div></div></template><script setup>  const x = ; </script>',verify:(r,c)=>r.kind==='ParserFallback'&&r.content===c.source},
 {ext:'.css',source:'/* preserve  comment */\n  .a .b { --space:  a  b; color: red; content: " a  b "; }',verify:r=>r.kind==='Compacted'&&r.content.includes('/* preserve  comment */')&&r.content.includes('--space:  a  b')&&r.content.includes('" a  b "')},
 {ext:'.html',source:'<span>A</span>\n  <span>B</span>\n<div\n   class="x"\n   id="y">text  here</div>',verify:r=>r.kind==='Compacted'&&r.content.includes('</span>\n  <span>')&&r.content.includes('text  here')},
 {ext:'.tsx',source:'const P = () => <div> A  B </div>;\n',verify:r=>r.content.includes(' A  B ')},
 {ext:'.scss',source:'  $a: red;\n  .x { color: $a; }\n',verify:r=>r.kind==='Compacted'&&r.content.includes('$a:')}
];
const ar=spawnSync(process.execPath,[worker],{input:auditCases.map(({ext,source})=>JSON.stringify({operation:'audit',ext,source})).join('\n')+'\n',encoding:'utf8',timeout:20000});
assert.equal(ar.status,0,ar.stderr);
ar.stdout.trim().split('\n').map(JSON.parse).forEach((r,i)=>{const c=auditCases[i];assert(c.verify(r,c),JSON.stringify(r));assert.equal(r.content.replace(/[ \t]/g,''),c.source.replace(/[ \t]/g,''));console.log('PASS: audit worker '+i+' '+c.ext)});
