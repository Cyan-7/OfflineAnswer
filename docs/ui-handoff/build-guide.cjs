// Rebuild the standalone, offline guide after revising README.md or prototype.html.
// Requires Node.js and marked. Reading index.html needs no tools or server.
const fs=require('node:fs'), path=require('node:path'), {marked}=require('marked');
const read=name=>fs.readFileSync(path.join(__dirname,name),'utf8');
let nav='';
let body=marked.parse(read('README.md')).replace(/<h2>(\d\d)　(.*?)<\/h2>/g,(_,n,t)=>{
 nav+='<a href="#s'+n+'"><small>'+n+'</small>'+t+'</a>';
 return '<h2 id="s'+n+'"><span>'+n+'</span>'+t+'</h2>'
}).replace(/<table>/g,'<div class="scroll"><table>').replace(/<\/table>/g,'</table></div>')
.replace(/src="(screens\/[\w-]+.png)"/g,(_,name)=>'src="data:image/png;base64,'+fs.readFileSync(path.join(__dirname,name)).toString('base64')+'"')
.replace(/<p><img (.*?) alt="(.*?)"><\/p>/g,'<figure><img $1 alt="$2"><figcaption>$2</figcaption></figure>');
const local=JSON.stringify(Object.fromEntries(['prototype.html','original.html','spec.json','verify.cjs'].map(name=>[name,read(name)]))).replace(/</g,'\\u003c');
const top=body.indexOf('<figure>');
if(!nav||top<0)throw Error('Check heading and image formats');
body=body.slice(0,top)+'<section id="preview"><iframe title="可操作的界面原型" id="demo"></iframe></section>'+body.slice(top);
const html=`<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>OfflineAnswer 2.0 · 界面精修执行书</title>
<style>
*{box-sizing:border-box}html{scroll-padding-top:24px}body{margin:0;font:15px/1.85 "Segoe UI Variable Text","Microsoft YaHei UI",sans-serif;color:#222732;background:#fff}
.shell{display:grid;grid-template-columns:242px minmax(0,1fr);max-width:1320px;margin:auto;gap:clamp(30px,4vw,72px);padding:0 4%}
aside{align-self:start;position:sticky;top:0;padding:50px 0 24px;max-height:100vh;overflow-y:auto}aside b{font-size:18px;letter-spacing:-.3px}
nav{display:grid;gap:4px;margin-top:24px}a{color:#075cb9;text-decoration:none}a:hover{text-decoration:underline}nav a{display:flex;gap:10px;line-height:1.5;font-size:13px;color:#424955;padding:8px;border-radius:7px}nav a:hover,nav a.active{background:#eff5fd;text-decoration:none;color:#075cb9}small{color:#66758b;font-variant-numeric:tabular-nums;padding-top:1px}
main{min-width:0;padding:50px 0 100px;overflow-wrap:anywhere}h1,h2,h3{line-height:1.4;letter-spacing:-.02em;color:#141922}h1{font-size:clamp(25px,3vw,37px);margin:0 0 4px}h1+p{color:#657083;font-size:13px;margin:6px 0 23px}
h2{font-size:24px;margin:60px 0 22px;border-top:1px solid #e3e7ed;padding-top:24px}h2 span{font-size:15px;color:#66758b;margin-right:14px;font-weight:500}h3{font-size:18px;margin:32px 0 10px}
p{margin:14px 0}li{padding:4px 0}ul,ol{padding-left:23px}blockquote{background:#f4f7fb;padding:3px 22px;border-left:3px solid #5386c5;margin:18px 0;font-size:14px}
#preview{margin:26px 0 38px}iframe{display:block;width:100%;height:755px;border:1px solid #e3e7ed;border-radius:12px;background:#f6f7fa}
figure{text-align:center;margin:25px 0}img{display:block;height:auto;max-width:100%;margin:auto;border-radius:10px}figcaption{font-size:13px;color:#596476;margin:8px 0 0}
.scroll{overflow:auto;margin:20px 0}table{width:100%;min-width:570px;border-collapse:collapse;line-height:1.7;font-size:14px;text-align:left}th,td{padding:11px 13px;border-bottom:1px solid #e1e5eb;vertical-align:top}th{font-weight:600;color:#49556a;background:#f4f6f9}td:first-child{min-width:78px;font-weight:500}tr:hover td{background:#fafbfc}code{font: .93em/1.65 Consolas,monospace;background:#f3f5f8;padding:2px 4px;border-radius:4px}pre{background:#f3f5f8;padding:16px;overflow:auto;border-radius:10px}pre code{padding:0}
@media(max-width:1000px){.shell{display:block;max-width:920px}aside{position:static;padding:16px 0 0}aside b{display:none}nav{display:flex;overflow-x:auto;margin:0;white-space:nowrap}main{padding-top:22px}}
@media(max-width:710px){iframe{height:865px}body{font-size:14px}h2{font-size:21px}}
@media print{aside,#preview{display:none}.shell{display:block;padding:0}main{padding:0}tr,figure,pre{break-inside:avoid}h2,h3{break-after:avoid}table{min-width:0}body,table{font-size:10pt}pre{white-space:pre-wrap}img{max-height:420px}}
</style></head><body><div class="shell"><aside><b>OfflineAnswer</b><nav><a href="#preview"><small>↗</small>交互原型</a>${nav}</nav></aside><main>${body}</main></div>
<script>
const files=${local}, demo=document.getElementById('demo');
function loadSample(search){
 demo.srcdoc=files['prototype.html'].replace('new URLSearchParams(location.search)','new URLSearchParams('+JSON.stringify(search)+')').replace(/<a href="index.html"[^>]*>执行文档<\\/a>/,'');
}
loadSample('');
document.querySelectorAll('main a').forEach(a=>{
 const href=a.getAttribute('href').replaceAll('&amp;','&'),[file,params]=href.split('?');
 if(file==='prototype.html'){a.href='#preview';a.onclick=()=>{loadSample(params||'');document.getElementById('preview').scrollIntoView({block:'start'})}}
 else if(files[file]){a.href=URL.createObjectURL(new Blob([files[file]],{type:file.endsWith('html')?'text/html;charset=utf-8':'text/plain;charset=utf-8'}));a.target='_blank';a.rel='noopener'}
 else if(/^https:/.test(href)){a.target='_blank';a.rel='noopener'}
});
function mark(){const sec=[...document.querySelectorAll('h2, #preview')].filter(e=>e.getBoundingClientRect().top<135).pop();document.querySelectorAll('nav a').forEach(a=>a.classList.toggle('active',a.hash==='#'+(sec?.id||'preview')))}
addEventListener('scroll',mark,{passive:true});mark();
</script></body></html>`;
fs.writeFileSync(path.join(__dirname,'index.html'),html);
console.log('Built offline guide',Buffer.byteLength(html),'bytes');
