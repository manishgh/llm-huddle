// Host project creation + exact chat selection; isolated metadata and API doubles only.
const {scenario}=require('./dashboard_ui_smoke.cjs'),assert=require('node:assert/strict'),vm=require('node:vm');
const nodes=app=>app.elements.get('view').descendants(),find=(app,label)=>nodes(app).find(n=>n['aria-label']===label),button=(app,label)=>nodes(app).find(n=>n.tagName==='button'&&n.textContent===label),posts=app=>app.calls.filter(c=>c.options.method==='POST');
const projectHosts={items:['codex','claude','antigravity'].map(host=>({host,label:host,available:true,canBindFolder:true,canCreateNativeProject:false,detail:'Folder-backed context only.'}))};
const participantCatalog={items:[
 {agentId:'desktop',nativeHost:'codex',displayName:'Codex · desktop',registered:true,canConnectPlanning:true},
 {agentId:'carbon',nativeHost:'antigravity',displayName:'Carbon',registered:true,canConnectPlanning:true},
 {agentId:'claude',nativeHost:'claude',displayName:'Claude',registered:false,canConnectPlanning:false},
 {agentId:'api-example',nativeHost:'codex',displayName:'Metered',metered:true}
]};
async function expandApp(app,host){
 const row=nodes(app).find(n=>n.className==='project-app'&&n.dataset.host===host);
 row.open=true;row.ontoggle();await new Promise(resolve=>setTimeout(resolve,0));
}
function chooseHosts(app,hosts){
 for(const host of hosts){const input=nodes(app).find(item=>item.type==='checkbox'&&item.value===host);input.checked=true;input.onchange()}
}
async function openProjectForm(fixture,hosts){
 const app=await scenario('#new-project',fixture);
 find(app,'Project name').value='Shared evidence';
 find(app,'Project folder (optional)').value='C:/fixture/shared';
 chooseHosts(app,hosts);
 return {app,submit:()=>nodes(app).find(item=>item.tagName==='form').onsubmit({preventDefault(){}})};
}
async function verifySharedProject() {
 const dualHosts={items:projectHosts.items.map(item=>({...item,canCreateNativeProject:item.host!=='claude'}))};
 const fixture={projectHosts:dualHosts,participantCatalog,trackHuddleCreates:true,failTeamOnce:true,loseHuddleResponseOnce:true};
 const {app,submit}=await openProjectForm(fixture,['codex','antigravity','claude']);
 const goal=find(app,'Goal for a first work thread');
 goal.value='Agree on the evidence to review';goal.oninput();
 const teamWrites=()=>posts(app).filter(call=>call.url.endsWith('/team')),huddleWrites=()=>posts(app).filter(call=>call.url.endsWith('/huddles'));
 await submit();
 assert.equal(posts(app).filter(call=>call.url.endsWith('/chats')).length,0,'Native project creation includes its default chat');
 assert.equal(teamWrites().length,1);assert.equal(huddleWrites().length,0);
 await submit();assert.equal(huddleWrites().length,1);assert.equal(app.location.hash,'#new-project');
 await submit();assert.equal(huddleWrites().length,2);
 assert(teamWrites().every(call=>call.options.body===teamWrites()[0].options.body),'A retry repeats the same request');
 const team=JSON.parse(teamWrites()[0].options.body);
 assert.deepEqual(team.agents,[{host:'codex',agentId:'desktop'},{host:'claude'},{host:'antigravity',agentId:'carbon'}]);
 assert.equal(team.useWorktrees,false);assert.equal(team.allowWorkspaceEdits,true);
 assert.equal(huddleWrites()[0].options.body,huddleWrites()[1].options.body);
 assert.equal(fixture.committedHuddles.size,1);assert.equal(app.location.hash,'#project/created-project/huddle/new-huddle');
 const plan=JSON.parse(huddleWrites()[0].options.body);
 assert.deepEqual(plan.agentIds,['desktop','claude','carbon']);assert.equal(plan.requireManualApproval,true);assert.equal(plan.goal,goal.value);
 assert.equal(posts(app).filter(call=>call.url==='/api/operator/projects').length,1);
 assert.equal(posts(app).filter(call=>/\/host-projects\/[^/]+$/.test(call.url)).length,3);
 assert.equal(app.calls.filter(call=>call.url.includes('/destinations')||call.url.includes('/auto-approval-policy')).length,0);
}
async function verifyDefaultThread() {
 const starts=app=>posts(app).filter(call=>call.url==='/api/operator/start-project').map(call=>JSON.parse(call.options.body));
 const {app,submit}=await openProjectForm({projectHosts,participantCatalog,startFailsOnce:true},['codex','antigravity']);
 await submit();assert.equal(app.location.hash,'#new-project');assert(nodes(app).some(item=>item.textContent==='Folder is unavailable'));
 await submit();
 assert.equal(app.location.hash,'#project/created-project/huddle/general','Without a request the project opens in its General thread');
 const [first,second]=starts(app);
 assert.deepEqual(first,second,'A retry repeats the same request');assert.equal(first.message,null);assert.equal(posts(app).length,2);
 assert.deepEqual(first.agents,[{host:'codex',agentId:'desktop'},{host:'antigravity',agentId:'carbon'}]);
 const failed=await openProjectForm({projectHosts,participantCatalog,startProblems:['Claude: Its command-line tool is not installed on this computer.']},['claude']);
 await failed.submit();
 assert.equal(failed.app.location.hash,'#new-project');
 assert(nodes(failed.app).some(item=>item.textContent==='Project created. Claude: Its command-line tool is not installed on this computer.'));
}
async function verifyOneRequest() {
 for(const mode of ['auto','ask']){
  const app=await scenario('#new-project',{projectHosts,participantCatalog,projectsFolder:'C:\\project'}),request=find(app,'What do you want to do?');
  request.value='Build a small invoice app, please.';request.oninput();
  assert.equal(find(app,'Project name').value,'Build a small invoice app, please');
  if(mode==='ask')for(const radio of nodes(app).filter(n=>n.type==='radio'))radio.checked=radio.value==='ask';
  await nodes(app).find(item=>item.tagName==='form').onsubmit({preventDefault(){}});
  assert.equal(posts(app).length,1,'One request does everything');
  const {requestId,...sent}=JSON.parse(posts(app)[0].options.body);
  assert.deepEqual(sent,{name:'Build a small invoice app, please',description:'',workspacePath:'C:\\project\\build-a-small-invoice-app-please',createFolder:true,
   agents:[{host:'codex',agentId:'desktop'},{host:'claude'}],message:request.value,approval:mode,allowEdits:true,useWorktrees:false});
  assert.equal(app.location.hash,'#project/created-project/huddle/general');
 }
}
async function verifyProjectPrompt() {
 const app=await scenario('#project/one',{projectHosts,participantCatalog,team:{defaultThreadId:'general',workspaceMode:'auto',agents:[{agentId:'codex',host:'codex',status:'completed',detail:'Answered.'},{agentId:'claude',host:'claude',status:'failed',detail:'No answer.'}]}});
 assert(nodes(app).some(item=>item.textContent==='Failed · No answer.'));
 find(app,'Message to the project').value='Summarize the project';
 const to=find(app,'Send project message to');to.value='claude';to.onchange();
 await nodes(app).find(item=>item.className==='project-prompt').onsubmit({preventDefault(){}});
 const sent=posts(app).at(-1);
 assert.equal(sent.url,'/api/operator/projects/one/huddles/general/messages');
 assert.deepEqual(JSON.parse(sent.options.body).mentions,['claude']);assert.equal(app.location.hash,'#project/one/huddle/general');
}
async function verifyChatThread() {
 const app=await scenario('#project/one/start-huddle',{participantCatalog,workingFolder:'C:/fixture'});
 const [work,chat]=nodes(app).filter(item=>item.tagName==='form');
 assert.equal(work.hidden,true);assert.equal(chat.hidden,false);
 button(app,'Work').onclick();assert.equal(work.hidden,false);button(app,'Chat').onclick();
 const boxes=chat.descendants().filter(item=>item.type==='checkbox');
 assert.deepEqual(boxes.map(item=>item.value),['desktop','carbon','claude'],'Metered agents cannot join a chat');
 await chat.onsubmit({preventDefault(){}});assert.equal(posts(app).length,0);
 find(app,'Chat title').value='Ideas';boxes[1].checked=true;find(app,'First message').value='Hello';
 await chat.onsubmit({preventDefault(){}});
 assert.deepEqual(JSON.parse(posts(app)[0].options.body).agentIds,['carbon']);
 assert.equal(posts(app)[1].url,'/api/operator/projects/one/huddles/new-chat/messages');assert.equal(app.location.hash,'#project/one/huddle/new-chat');
}
async function verifyLinkedSessions() {
 const session=(host,id,title,more)=>({host,sessionId:id,title,folder:'C:/fixture',lastActiveUtc:'2026-12-22T10:00:00Z',status:'idle',problem:null,...more});
 const sessions=[session('codex','s1','Fix login',{status:'working'}),session('claude','s2','Payment API'),session('antigravity','s3','Design notes',{problem:'It cannot be copied.'})];
 const app=await scenario('#link-sessions',{sessions,failLinkOnce:true}),form=nodes(app).find(item=>item.className==='link-sessions');
 const boxes=nodes(app).filter(item=>item.type==='checkbox'&&item.value?.includes(':'));
 assert.deepEqual(boxes.map(item=>item.value),['codex:s1','claude:s2'],'A chat that cannot be linked is not selectable');
 assert(nodes(app).some(item=>item.textContent==='1 chat cannot be linked yet'));assert(nodes(app).some(item=>item.textContent==='It cannot be copied.'));
 assert(nodes(app).some(item=>item.textContent==='Codex · C:/fixture · Working now'));
 const search=find(app,'Search chats');search.value='payment';search.oninput();
 assert.deepEqual(nodes(app).filter(item=>item.className==='session-row').map(item=>Boolean(item.hidden)),[true,false]);
 const submit=()=>form.onsubmit({preventDefault(){}});
 await submit();assert.equal(posts(app).length,0);
 for(const box of boxes){box.checked=true;box.onchange()}
 await submit();assert.equal(posts(app).length,0,'A new project needs a name');
 find(app,'Project name').value='Shop';find(app,'Prompt for all agents').value='Agree on the next step';
 await submit();assert.equal(app.location.hash,'#link-sessions');
 await submit();assert.equal(app.location.hash,'#project/created-project/huddle/general');
 const links=posts(app).filter(call=>call.url.endsWith('/projects/created-project/sessions'));
 assert.equal(posts(app).filter(call=>call.url==='/api/operator/projects').length,1,'A retry keeps the created project');
 assert.equal(links.length,2);assert.equal(links[0].options.body,links[1].options.body);
 const body=JSON.parse(links[0].options.body);
 assert.deepEqual(body.sessions,[{host:'codex',sessionId:'s1'},{host:'claude',sessionId:'s2'}]);
 assert.equal(body.prompt,'Agree on the next step');assert.equal(body.shareSummaries,true);
 const inside=await scenario('#project/one/link-sessions',{sessions});
 assert(!find(inside,'Project name'));assert(button(inside,'Link to project'));
}
async function verifyUncertainNativeSetup() {
 const hosts={items:projectHosts.items.map(item=>({...item,canCreateNativeProject:item.host==='codex'}))};
 const {app,submit}=await openProjectForm({projectHosts:hosts,participantCatalog,uncertainHostBinding:'codex'},['codex','antigravity']);
 find(app,'Goal for a first work thread').value='Review uncertain setup';
 await submit();
 assert.equal(app.location.hash,'#new-project');
 assert(nodes(app).some(item=>item.textContent==='Host setup needs review. Fixture native startup receipt is uncertain.'));
 assert.equal(posts(app).filter(call=>call.url.endsWith('/huddles')||call.url.endsWith('/chats')).length,0);
 await button(app,'Continue after reviewing host setup').onclick();
 assert.equal(posts(app).filter(call=>call.url.endsWith('/host-projects/codex')).length,1);
 assert.equal(posts(app).filter(call=>call.url.endsWith('/chats')).length,0);
 assert.equal(app.location.hash,'#project/created-project/huddle/new-huddle');
}
(async()=>{const zero=await scenario('#new-project',{projectHosts});find(zero,'Project name').value='Huddle only';await nodes(zero).find(n=>n.tagName==='form').onsubmit({preventDefault(){}});assert.equal(posts(zero).length,1);assert.equal(zero.location.hash,'#project/created-project');
 const native=await scenario('#new-project',{projectHosts:{items:[{...projectHosts.items[0],canCreateNativeProject:true,nativeActionLabel:'Open folder in Codex'}]}});assert(nodes(native).filter(n=>n.type==='checkbox'&&n.value).every(n=>!n.checked),'No host is preselected');find(native,'Project name').value='Native context';find(native,'Goal for a first work thread').value='Step by step';find(native,'Project folder (optional)').value='C:/fixture/new-folder';const nativeCheck=nodes(native).find(n=>n.type==='checkbox'&&n.value==='codex');nativeCheck.checked=true;nativeCheck.onchange();assert.equal(find(native,'Project context for Codex').value,'native');nodes(native).find(n=>n.tagName==='label'&&n.descendants().some(c=>c.textContent==='Create this folder if missing (the parent folder must exist)')).children[0].checked=true;await nodes(native).find(n=>n.tagName==='form').onsubmit({preventDefault(){}});const nativeBody=JSON.parse(posts(native).find(c=>c.url.endsWith('/host-projects/codex')).options.body);assert.equal(nativeBody.mode,'native');assert.equal(nativeBody.workspacePath,'C:/fixture/new-folder');const folderWrite=native.calls.find(c=>c.url.endsWith('/working-folder')&&c.options.method==='PUT');assert.equal(JSON.parse(folderWrite.options.body).createFolder,true);
 const fixture={projectHosts,failHostBindingOnce:true},app=await scenario('#new-project',fixture),form=nodes(app).find(n=>n.tagName==='form');assert.equal(posts(app).length,0);find(app,'Project name').value='Evidence';find(app,'Goal for a first work thread').value='Step by step';find(app,'Project folder (optional)').value='C:/fixture/evidence';for(const host of ['codex','antigravity']){const check=nodes(app).find(n=>n.type==='checkbox'&&n.value===host);check.checked=true;check.onchange()}await form.onsubmit({preventDefault(){}});assert.equal(posts(app).filter(c=>c.url==='/api/operator/projects').length,1);assert(nodes(app).some(n=>n.textContent.includes('project already exists')));assert.equal(posts(app).filter(c=>c.url.endsWith('/host-projects/antigravity')).length,1);await button(app,'Retry Codex setup').onclick();assert.equal(posts(app).filter(c=>c.url==='/api/operator/projects').length,1,'Retry must preserve created project');assert.equal(posts(app).filter(c=>c.url.endsWith('/host-projects/antigravity')).length,1,'Successful other host is not repeated');assert.equal(app.location.hash,'#project/created-project/huddle/general');assert.equal(posts(app).filter(c=>c.url.endsWith('/chats')).length,0,'Project binding must not launch chat');assert(posts(app).filter(c=>c.url.includes('/host-projects/')).every(c=>JSON.parse(c.options.body).createFolder===undefined),'Folder creation must be explicit');
 const id1='11111111-2222-4333-8444-555555555555',id2='22222222-2222-4333-8444-555555555555',existing=await scenario('#project/one',{projectHosts,hostBindings:[{host:'codex',kind:'folder',workspacePath:'C:/fixture/evidence'}],hostChats:{items:[{nativeId:id1,title:'Same title',summary:'First evidence source',provenance:'verified native metadata'},{nativeId:id2,title:'Same title',summary:'Second evidence source',provenance:'verified native metadata'}],canStartNew:true,canOpenExisting:true}});assert.equal(posts(existing).length,0);const other=nodes(existing).find(n=>n.tagName==='details'&&n.children[0]?.textContent==='Agent chats');other.open=true;other.ontoggle();await new Promise(resolve=>setTimeout(resolve,0));await expandApp(existing,'codex');const select=find(existing,'Existing host chat');assert(select.options.some(o=>o.textContent==='Same title · 11111111'));assert(select.options.some(o=>o.textContent==='Same title · 22222222'));select.value=id2;select.onchange();assert(nodes(existing).some(n=>n.textContent==='Host summary: Second evidence source'));await button(existing,'Open selected Codex chat').onclick();assert.equal(JSON.parse(posts(existing).at(-1).options.body).nativeId,id2);assert.equal(existing.location.hash,'#sessions/opened-native-session');
 const unsupported=await scenario('#project/one',{projectHosts,hostBindings:[{host:'antigravity',kind:'folder',workspacePath:'C:/fixture/evidence'}],hostChats:{items:[],canStartNew:false,canOpenExisting:false,detail:'Interactive Antigravity unavailable.'}});const more=nodes(unsupported).find(n=>n.tagName==='details'&&n.children[0]?.textContent==='Agent chats');more.open=true;more.ontoggle();await new Promise(resolve=>setTimeout(resolve,0));await expandApp(unsupported,'antigravity');assert(nodes(unsupported).some(n=>n.textContent==='Interactive Antigravity unavailable.'));assert(!nodes(unsupported).some(n=>n.textContent==='Start new Antigravity chat'||n.textContent==='Open selected Antigravity chat'));assert.equal(posts(unsupported).length,0);
 for(const mode of ['existing','move']){
   const {app,submit}=await openProjectForm({projectHosts:{items:[{...projectHosts.items[0],canCreateNativeProject:true}]},mappedChats:[{threadId:id2,projectName:'Original project'}]},['codex']);
   if(mode==='existing')find(app,'Project folder (optional)').value='';
   const action=find(app,'Project context for Codex');action.value=mode;action.onchange();
   await submit();assert.equal(posts(app).length,0);
   await find(app,'Codex chat ID').onfocus();
   assert(nodes(app).some(item=>item.tagName==='option'&&item.value===id2&&item.textContent==='Original project'));
   find(app,'Codex chat ID').value=id2;await submit();
   const binding=JSON.parse(posts(app).find(c=>c.url.endsWith('/host-projects/codex')).options.body);
   assert.equal(binding.mode,mode);assert.equal(binding.threadId,id2);
   assert.equal(posts(app).filter(c=>c.url.endsWith('/chats')).length,0);
 }
 await verifySharedProject();await verifyDefaultThread();await verifyOneRequest();await verifyProjectPrompt();await verifyChatThread();await verifyLinkedSessions();await verifyUncertainNativeSetup();
 console.log('Passed native project UI, shared planning setup, optional native chat, partial-write retries, exact chat selection and unsupported host gates.');})().catch(e=>{console.error(e);process.exitCode=1});
