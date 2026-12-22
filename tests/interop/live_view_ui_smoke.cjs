// Isolated DOM/control-flow smoke test for the Live tab. No browser, process launch, model call or real credentials.
const fs=require('node:fs'),path=require('node:path'),vm=require('node:vm'),assert=require('node:assert/strict');
const {scenario}=require('./dashboard_ui_smoke.cjs');
const source=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/live.js'),'utf8');
const settle=async()=>{for(let n=0;n<20;n++)await new Promise(resolve=>setImmediate(resolve))};
(async()=>{
 const {context,calls,terminals}=await scenario('',true);
 const Plain=context.document.createElement('div').constructor;
 Plain.prototype.getBoundingClientRect=()=>({width:0,height:0});
 context.document.createElement=tag=>{const element=new Plain(tag),classes=new Set();
  element.style={setProperty(name,value){this[name]=value}};
  element.classList={toggle:(name,on)=>on?classes.add(name):classes.delete(name),contains:name=>classes.has(name)};
  return element};
 context.ResizeObserver=class{observe(){}disconnect(){}};context.setInterval=()=>0;context.clearInterval=()=>{};
 const sent=[],streams=[],session={sessionId:'term-1',providerId:'codex',agentId:'codex',projectId:'p1',state:'Running',columns:100,rows:30};
 let sessions=[session,{...session,sessionId:'other-project',projectId:'p2',agentId:'claude'}],refreshed=0;
 const plain=context.fetch;
 context.fetch=async(url,options={})=>{
  if(url.includes('/live?')){let push;const waiting=[];streams.push({url,signal:options.signal,send:line=>push?push(line):waiting.push(line)});
   return{ok:true,status:200,body:{getReader:()=>({read:()=>new Promise(resolve=>{const give=line=>{push=null;resolve({value:new TextEncoder().encode(JSON.stringify(line)+'\n')})};waiting.length?give(waiting.shift()):push=give})})}}}
  let body;
  if(url.includes('/sessions?'))body={items:sessions};
  else if(url.endsWith('/sessions/providers'))body={items:[{providerId:'claude',available:true},{providerId:'codex',available:true}]};
  else if(url.endsWith('/sessions')&&options.method==='POST'){sent.push([url,JSON.parse(options.body)]);body={...session,sessionId:'term-2',agentId:'claude',providerId:'claude'}}
  else if(options.method==='POST'){sent.push([url,JSON.parse(options.body)]);body={}}
  else return plain(url,options);
  return{ok:true,status:200,json:async()=>JSON.parse(JSON.stringify(body))}};
 vm.runInContext(source,context);
 context.room={projectId:'p1',huddleId:'h1',closed:()=>false,refresh:()=>{refreshed++},say:text=>{throw new Error(text)},title:()=>'Shop',lastMessage:id=>id==='claude'?'<b>Earlier</b>':'',
  agents:()=>['claude','codex'].map(id=>({id,name:id,host:id,status:'Ready',avatar:()=>context.document.createElement('span')}))};
 const live=vm.runInContext('livePanes(room)',context);await settle();
 const [claude,codex]=live.root.children,shown=(tile,name)=>tile.children.find(child=>child.className===name),button=(tile,text)=>tile.descendants().find(el=>el.tagName==='button'&&el.textContent===text&&!el.hidden);
 const text=element=>element.descendants().map(el=>el.textContent).join('\n');
 assert.equal(live.root.children.length,2,'One pane per agent');
 assert(text(shown(claude,'feed')).includes('<b>Earlier</b>'),'Agent text is shown as text');
 assert.equal(terminals.length,1,'Only the terminal of this project is shown');assert.equal(shown(codex,'feed').hidden,true);assert(!button(codex,'Open terminal'));
 assert.equal(streams.filter(s=>!s.signal.aborted).length,1,'All panes share one connection');
 let stream=streams.at(-1);assert(stream.url.endsWith('/live?projectId=p1&huddleId=h1&terminals=term-1:0'));

 stream.send({type:'start'});stream.send({type:'terminal',sessionId:'term-1',text:'screen',nextCursor:6,truncated:false,state:'Running'});
 const step=(id,kind,label,more={})=>stream.send({type:'activity',entry:{agentId:'claude',id,kind,text:label,atUtc:new Date().toISOString(),running:false,...more}});
 step('t','turn','Working',{running:true});step('t:1','run','"C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe" -Command \'dotnet test\'',{running:true});await settle();
 assert.deepEqual(terminals[0].writes,['screen']);
 const feed=shown(claude,'feed');
 assert(feed.descendants().some(el=>el.tagName==='code'&&el.textContent==='$ dotnet test'),'The command is shown without the shell that runs it');
 assert(claude.classList.contains('busy'));assert(feed.children.at(-1).className.includes('is-turn running'),'The state of the turn stays below its steps');
 step('t:1','run','dotnet test',{detail:'Passed'});step('t','turn','Finished',{running:false,endedAtUtc:new Date().toISOString()});await settle();
 assert(text(feed).includes('Passed'));assert(!claude.classList.contains('busy'));assert(feed.children.at(-1).children[0].textContent.startsWith('Finished · 0:0'));

 terminals[0].data('a');terminals[0].data('b');terminals[0].data('c');await settle();
 const typed=sent.filter(([url])=>url.endsWith('/term-1/input')).map(([,body])=>body.input);
 assert.equal(typed.join(''),'abc');assert(typed.length<3,'Keys pressed while a request is on its way go out together');
 await button(claude,'Open terminal').onclick();await settle();
 const launch=sent.find(([url])=>url.endsWith('/sessions'))[1];
 assert.deepEqual([launch.providerId,launch.agentId,launch.projectId],['claude','claude','p1']);assert.equal(terminals.length,2);
 stream=streams.at(-1);assert(stream.url.endsWith('terminals=term-1:6,term-2:0'),'The new connection continues where the old one ended');
 assert.equal(streams.filter(s=>!s.signal.aborted).length,1);
 const end=button(codex,'End');await end.onclick();assert(!sent.some(([url])=>url.endsWith('/stop')),'Ending a terminal takes a second click');
 sessions=[];await end.onclick();await settle();assert(sent.some(([url])=>url.endsWith('/term-1/stop')));
 button(claude,'Enlarge').onclick();assert.equal(codex.hidden,true);button(claude,'Show all').onclick();assert.equal(codex.hidden,false);
 live.dispose();assert(streams.every(s=>s.signal.aborted));
 console.log('Passed Live tab: one pane per agent, steps, shared connection, typing, opening, ending and enlarging terminals.');
})().catch(error=>{console.error(error);process.exit(1)});
