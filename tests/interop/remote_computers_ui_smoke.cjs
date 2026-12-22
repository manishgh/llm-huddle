// Isolated DOM/control-flow smoke test for Home, a project's agents and other computers. No browser, process launch, model call or real credentials.
const vm=require('node:vm'),assert=require('node:assert/strict');
const {scenario}=require('./dashboard_ui_smoke.cjs');
const settle=async()=>{for(let n=0;n<20;n++)await new Promise(resolve=>setImmediate(resolve))};
(async()=>{
 const {context}=await scenario('',true);
 context.document.createElementNS=(space,tag)=>context.document.createElement(tag);
 const sent=[],plain=context.fetch;let computers=[],agents=[{agentId:'codex',displayName:'Codex',host:'codex',status:'ready',detail:'Ready.'}],refuse='Huddle could not connect to "devbox". Connection refused.';
 context.fetch=async(url,options={})=>{
  const path=url.replace('/api/operator',''),post=options.method==='POST'?JSON.parse(options.body):null;let body;
  if(post)sent.push([path,post]);
  if(path==='/computers'&&post){if(refuse)return{ok:false,status:409,json:async()=>({error:refuse})};computers=[{...post,agents:[]}];body={name:post.name,detail:'Connected.',found:['codex'],tools:true}}
  else if(path==='/computers')body={items:computers};
  else if(options.method==='DELETE'){sent.push([path,'DELETE']);computers=[];body={items:[]}}
  else if(path==='/native-project-hosts')body={items:[{host:'codex',label:'Codex',available:true},{host:'cursor',label:'Cursor',available:true}]};
  else if(path.endsWith('/team')){if(post){agents=[...agents,{agentId:'claude-devbox',displayName:'Claude (devbox)',host:'claude',status:'ready',detail:'Ready.',place:'devbox:~/app'}]}body={workspaceMode:'auto',defaultThreadId:'general',agents}}
  else if(path==='/studio')body={projects:[{projectId:'p',name:'Shop'},{projectId:'q',name:'Empty'}],plugins:[],threads:[
   {projectId:'p',huddleId:'general',name:'General',kind:'chat',isDefault:true,state:'Open',agentIds:['codex','claude-devbox'],questions:[]},
   {projectId:'p',huddleId:'w',name:'Booking <b>',kind:'work',state:'ReadyForApproval',needsApproval:true,agentIds:['codex'],questions:[]},
   {projectId:'p',huddleId:'old',name:'Old',kind:'work',state:'Stopped',agentIds:['gemini'],questions:[]}]};
  else return plain(url,options);
  return{ok:true,status:200,json:async()=>JSON.parse(JSON.stringify(body))}};
 const run=code=>vm.runInContext(code,context),all=root=>root.descendants(),text=root=>all(root).map(el=>el.textContent).filter(Boolean).join('\n');
 const button=(root,label)=>all(root).find(el=>el.tagName==='button'&&el.textContent===label);

 // One project: agents side by side, and the form that adds more.
 const team=context.team=context.document.createElement('div'),side=context.side=context.document.createElement('div');
 await run("teamCards({projectId:'p',name:'Shop'},routeVersion,team,side)");await settle();
 assert(text(team).includes('This computer'));assert(!text(team).includes('Cursor'),'Only tools that Huddle can start are offered');
 const [where]=all(team).filter(el=>el.tagName==='select'),forms=root=>all(root).filter(el=>el.tagName==='form'),fields=root=>all(root).filter(el=>el.tagName==='input');
 assert.equal(where.options.length||where.children.length,1);

 // A computer that does not answer is not added, and the page says why.
 const [connect]=forms(side),[name,target]=fields(connect);
 name.value='devbox';target.value='shop.devpod';
 await connect.onsubmit({preventDefault(){}});await settle();
 assert(text(side).includes('Connection refused'));assert.equal(where.children.length,1);
 refuse=null;await connect.onsubmit({preventDefault(){}});await settle();
 assert.deepEqual(sent.at(-1),['/computers',{name:'devbox',kind:'ssh',target:'shop.devpod'}]);
 assert.deepEqual(where.children.map(option=>option.value),['','devbox'],'A new computer can be chosen at once');

 const [add]=forms(team);where.value='devbox';where.onchange();
 const picks=fields(add).filter(input=>input.name==='agent');assert.deepEqual(picks.map(input=>input.value),['codex','claude','gemini']);
 await add.onsubmit({preventDefault(){}});assert(text(team).includes('Choose at least one agent.'));
 picks[1].checked=true;fields(add).find(input=>input.placeholder?.startsWith('/home')).value=' ~/app ';
 await add.onsubmit({preventDefault(){}});await settle();
 const [path,request]=sent.at(-1);assert.equal(path,'/projects/p/team');assert.deepEqual(request.agents,[{host:'claude',computer:'devbox',folder:'~/app'}]);
 assert(text(team).includes('devbox:~/app'));assert.equal(add.hidden,true);
 const remove=button(side,'Remove');await remove.onclick();assert(!sent.some(([,body])=>body==='DELETE'),'Removing a computer takes a second click');
 await remove.onclick();await settle();assert.deepEqual(sent.at(-1),['/computers/devbox','DELETE']);assert.equal(where.children.length,1);

 // Home: what needs the owner first, then every project with its open threads.
 run('frameRefresh=async()=>{frameData.index=await api("/studio")}');
 await run('homePage(routeVersion)');await settle();
 const view=context.document.getElementById('view'),links=all(view).filter(el=>el.tagName==='a');
 assert(text(view).includes('Needs you'));assert(links.some(a=>a.textContent==='Review plan'&&a.href.includes('/huddle/w')));
 assert(text(view).includes('Booking <b>'),'Names are shown as text');assert(!text(view).includes('Old'));
 assert(text(view).includes('Choose agents and ask the first question'));
 console.log('Passed Home and remote computers: agents side by side, add and remove a computer, add an agent there, project cards.');
})().catch(error=>{console.error(error);process.exit(1)});
