// The thread page in a stand-in document, for smoke tests. No browser, process launch, model call or real credentials.
const fs=require('node:fs'),path=require('node:path'),vm=require('node:vm');
const {scenario}=require('./dashboard_ui_smoke.cjs');
const assets=path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets'),read=name=>fs.readFileSync(path.join(assets,name),'utf8');
const settle=async()=>{for(let n=0;n<30;n++)await new Promise(resolve=>setImmediate(resolve))};
async function threadPage(){
 const {context}=await scenario(''),document=context.document,Plain=document.createElement('div').constructor;
 // The stand-in page needs classes, simple selectors and templates for the thread page.
 const names=el=>String(el.className||'').split(/\s+/);
 const matches=(el,part)=>{const [,tag,cls]=/^([a-z0-9]*)(?:\.([\w-]+))?/.exec(part);return Boolean(tag||cls)&&(!tag||el.tagName===tag)&&(!cls||names(el).includes(cls))};
 const find=(root,selector)=>selector.trim().split(/\s+/).reduce((roots,part)=>roots.flatMap(el=>el.descendants().filter(child=>matches(child,part))),[root]);
 class Dom extends Plain{
  constructor(tag){super(tag);const self=this;this.style={};this.scrollTop=this.scrollHeight=this.clientHeight=0;
   this.classList={add:name=>{if(!names(self).includes(name))self.className=(self.className||'')+' '+name},remove:name=>{self.className=names(self).filter(n=>n!==name).join(' ')},
    contains:name=>names(self).includes(name),toggle:(name,on)=>on?self.classList.add(name):self.classList.remove(name)}}
  prepend(child){this.insertBefore(child,this.children[0])}
  append(...children){super.append(...children.map(child=>typeof child==='string'?Object.assign(new Dom('#text'),{textContent:child}):child))}
  add(option){this.append(option)}
  blur(){}
  querySelector(selector){return selector.includes('[')?null:find(this,selector)[0]||null}
  querySelectorAll(selector){return selector.includes('[')?[]:find(this,selector)}
 }
 document.createElement=tag=>new Dom(tag);document.createElementNS=(space,tag)=>new Dom(tag);document.removeEventListener=()=>{};document.body=new Dom('body');document.hidden=false;
 context.Option=function(text,value){const option=new Dom('option');option.textContent=text;option.value=value;return option};
 context.innerWidth=1400;context.window.removeEventListener=()=>{};context.queueMicrotask=queueMicrotask;
 const template=id=>{
  const html=new RegExp('<template id="'+id+'">([\\s\\S]*?)</template>').exec(read('index.html'))[1];
  return {cloneNode(){
   const root=new Dom('root'),open=[root];
   for(const [,end,tag,attributes] of html.matchAll(/<(\/?)([a-z0-9]+)([^>]*)>/g)){
    if(end){open.pop();continue}
    const el=new Dom(tag);el.className=/class="([^"]*)"/.exec(attributes)?.[1]||'';el.hidden=/\bhidden\b/.test(attributes);
    open.at(-1).append(el);if(!['input','img','br'].includes(tag))open.push(el);
   }
   return root.children[0]}}};
 for(const id of ['studio-template','rail-template'])document.getElementById(id).content={firstElementChild:template(id)};
 document.getElementById('workspace').classList=new Dom('div').classList;
 const view=vm.runInContext('view',context);
 const run=code=>vm.runInContext(code,context),text=el=>el.descendants().map(child=>child.textContent).filter(Boolean).join('\n');
 context.history.replaceState=(state,title,hash)=>{context.location.hash=hash};
 context.crypto??={randomUUID:()=>'id-'+Math.random()};
 for(const name of ['plans.js','studio.js'])vm.runInContext(read(name),context);
 run('studioEnabled=true');
 const go=async hash=>{context.location.hash=hash;await run('renderRoute()');await settle()};
 return {context,document,view,find,text,run,go,settle};
}
module.exports={threadPage};
