// Isolated DOM/control-flow smoke test. No browser, process launch, model call or real credentials.
const fs=require('node:fs'),path=require('node:path'),vm=require('node:vm'),assert=require('node:assert/strict');
const source=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/index.html'),'utf8');
const html=source;
// The page shell loads its scripts from DashboardAssets; evaluate them in the same order as the browser.
const mainScript=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/dashboard.js'),'utf8');
const sharedPages=['frame.js','pages.js','project-context.js','start-pages.js'].map(name=>fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets',name),'utf8'));
const sessions=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/managed-sessions.js'),'utf8');
const connectedChats=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/connected-chats.js'),'utf8');
const planningHuddles=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/planning-huddles.js'),'utf8');
const workspaceRefresh=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/workspace-refresh.js'),'utf8');
const nativeProjects=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/native-projects.js'),'utf8');
const projectFolder=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/project-folder-settings.js'),'utf8');
const projectAccess=fs.readFileSync(path.join(__dirname,'../../src/LlmHuddle.Cli/Server/DashboardAssets/project-access.js'),'utf8');
class Element{
 constructor(tag='div'){this.tagName=tag;this.children=[];this.hidden=false;this.value='';this.checked=false;this.textContent='';this.options=[];this.isConnected=true;this.dataset={};this.clientWidth=800;this.handlers={}}
 append(...children){for(const child of children){child.remove?.();child.parentElement=this;child.isConnected=true;this.children.push(child);if(this.tagName==='select')this.options.push(child)}}
 insertBefore(child,before){child.remove();child.parentElement=this;child.isConnected=true;const index=this.children.indexOf(before);this.children.splice(index<0?this.children.length:index,0,child)}
 contains(child){return this.descendants().includes(child)}
 replaceChildren(...children){this.children=[];if(this.tagName==='select')this.options=[];this.append(...children)}
 setAttribute(name,value){this[name]=value}
 getAttribute(name){return this[name]}
 removeAttribute(name){delete this[name]}
 addEventListener(name,handler){this.handlers[name]=handler}
 querySelector(tag){return this.children.flatMap(child=>[child,...child.descendants()]).find(child=>child.tagName===tag)||new Element(tag)}
 descendants(){return this.children.flatMap(child=>[child,...child.descendants()])}
 querySelectorAll(){return this.descendants().filter(child=>['button','input','textarea'].includes(child.tagName))}
 focus(){} scrollIntoView(){} remove(){if(this.parentElement){const siblings=this.parentElement.children;siblings.splice(siblings.indexOf(this),1);this.parentElement=null}this.isConnected=false}
}
async function scenario(hash,fixture={}){
 const elements=new Map(),calls=[],terminals=[],timers=[];
 const get=id=>{if(!elements.has(id))elements.set(id,new Element());return elements.get(id)};
 for(const match of html.matchAll(/<([a-z-]+)[^>]*\bid="([^"]+)"[^>]*>/g)){const el=new Element(match[1]);el.hidden=/\bhidden\b/.test(match[0]);elements.set(match[2],el)}
 const location={hash,pathname:'/',search:''};
 const context={console,URL,Date,Promise,AbortController,TextDecoder,JSON,Math,encodeURIComponent,decodeURIComponent,crypto:{randomUUID:()=>String(calls.length)},location,
  history:{replaceState:()=>{location.hash=''}},navigator:{clipboard:{writeText:async text=>{(fixture.copied||(fixture.copied=[])).push(text)}}},
  document:{visibilityState:'visible',addEventListener:()=>{},getElementById:get,createElement:tag=>new Element(tag)},window:{addEventListener:()=>{}},
  setTimeout:fn=>{timers.push(fn);return timers.length},clearTimeout:()=>{},
  Terminal:class{constructor(options){this.options=options;this.writes=[];terminals.push(this)}open(){}onData(fn){this.data=fn;return{dispose(){}}}write(text){this.writes.push(text)}reset(){}resize(){}focus(){}dispose(){}},
  fetch:async(url,options={})=>{calls.push({url,options});let body;
   if(url.startsWith('/api/operator/live?')&&fixture.live){const parts=[...fixture.live].map(part=>new TextEncoder().encode(part));return{ok:true,status:200,body:{getReader:()=>({read:()=>parts.length?Promise.resolve({value:parts.shift()}):new Promise(()=>{})})}}}
   if(url==='/api/operator/status'&&fixture.refuseOwner)return{ok:false,status:403,json:async()=>({error:'Open Huddle on the computer it runs on.'})};
   if(url==='/api/operator/status')body={operatorUserId:'test-user',projectsFolder:fixture.projectsFolder};
   else if(url==='/api/operator/workspace-project'&&options.method==='POST')body=fixture.project||{projectId:'workspace-project',name:'Workspace project'};
   else if(url==='/api/operator/planning-participants')body=fixture.participantCatalog||{items:[]};
   else if(url==='/api/operator/native-hosts')body=fixture.nativeHosts||{items:[]};
   else if(url==='/api/operator/native-project-hosts')body=fixture.projectHosts||{items:[]};
   else if(url.includes('/work-destinations/chats?'))body={items:fixture.workChats||[]};
   else if(url.includes('/work-destinations/')){const agentId=url.split('/').at(-1);if(options.method==='DELETE'){fixture.workDestinations=(fixture.workDestinations||[]).filter(item=>item.agentId!==agentId);body={revoked:true}}else{const value=JSON.parse(options.body);body={agentId,...value};fixture.workDestinations=(fixture.workDestinations||[]).filter(item=>item.agentId!==agentId).concat(body)}}
   else if(url.endsWith('/work-destinations'))body={items:fixture.workDestinations||[]};
   else if(url.endsWith('/auto-approval-policy')){if(options.method==='PUT'){const value=JSON.parse(options.body);if(value.expectedVersion!==(fixture.approvalPolicy?.version||0))return{ok:false,status:409,json:async()=>({error:'Permissions changed; refresh before deciding.'})};fixture.approvalPolicy={...fixture.approvalPolicy,...value,version:value.expectedVersion+1};body=fixture.approvalPolicy}else body={policy:fixture.approvalPolicy||null}}
   else if(url==='/api/operator/projects'&&options.method==='POST'){body={projectId:'created-project',kind:'Implementation',...JSON.parse(options.body)};fixture.projects=(fixture.projects||[]).filter(item=>item.projectId!==body.projectId).concat(body)}
   else if(/\/host-projects\/[^/]+\/chats$/.test(url)){if(options.method==='POST'){
    body={workflow:'interactive-chat',sessionId:'opened-native-session'};
   }else body=fixture.hostChats||{items:[],canStartNew:false,canOpenExisting:false}}
   else if(/\/host-projects\/[^/]+$/.test(url)&&options.method==='POST'){if(fixture.failHostBindingOnce){fixture.failHostBindingOnce=false;return{ok:false,status:503,json:async()=>({error:'Host setup unavailable'})}}const request=JSON.parse(options.body),host=url.split('/').at(-1);body={bindingId:'binding',host,kind:request.mode,status:request.mode==='native'?'opened':'folder-bound',...request};if(fixture.uncertainHostBinding===host)Object.assign(body,{status:'uncertain',detail:'Fixture native startup receipt is uncertain.'});fixture.hostBindings=(fixture.hostBindings||[]).filter(item=>item.host!==body.host).concat(body)}
   else if(url.endsWith('/mapped-chats'))body={items:fixture.mappedChats||[]};
   else if(url.endsWith('/host-projects'))body={items:fixture.hostBindings||[]};
   else if(url.includes('/planning-connections/')){if(fixture.failConnectionOnce){fixture.failConnectionOnce=false;return{ok:false,status:503,json:async()=>({error:'Planning host unavailable'})}}const agentId=url.split('/').at(-1),value={connectionId:'connection-'+agentId,agentId,projectId:'one',host:agentId==='codex'?'codex':'antigravity',workspacePath:'C:/fixture/node',enabled:JSON.parse(options.body).enabled,status:'waiting',ready:false};fixture.planningConnections=(fixture.planningConnections||[]).filter(item=>item.agentId!==agentId).concat(value);body=value}
   else if(url.endsWith('/planning-connections'))body={items:fixture.planningConnections||[]};
   else if(url.endsWith('/working-folder')){if(options.method==='PUT'){if(fixture.folderWriteGate)await fixture.folderWriteGate;if(fixture.failFolderOnce){fixture.failFolderOnce=false;return{ok:false,status:400,json:async()=>({error:'Folder could not be saved'})}}fixture.workingFolder=JSON.parse(options.body).workspacePath}body={workspacePath:fixture.workingFolder||null}}
   else if(url.includes('/native-chats/'))body={items:fixture.nativeChats||[]};
   else if(url.includes('/destinations/')&&options.method==='POST'){if(fixture.failDestinationOnce){fixture.failDestinationOnce=false;return{ok:false,status:503,json:async()=>({error:'Fixture dispatch unavailable'})}}const record={agentId:url.split('/').at(-1),...JSON.parse(options.body),status:'Selected',detail:'Selection recorded; waiting for approval.'};fixture.destinations=(fixture.destinations||[]).filter(item=>item.agentId!==record.agentId).concat(record);body=record}
   else if(url.endsWith('/project-default')&&options.method==='DELETE'){fixture.projectDefaults=[];body={}}
   else if(url.endsWith('/destinations'))body={items:fixture.destinations||[],projectDefaults:fixture.projectDefaults||[]};
   else if(url==='/api/operator/start-project'){if(fixture.startFailsOnce){fixture.startFailsOnce=false;return{ok:false,status:400,json:async()=>({error:'Folder is unavailable'})}}body={projectId:'created-project',threadId:'general',problems:fixture.startProblems||[]}}
   else if(url.endsWith('/work-mode')&&options.method==='PUT')body={approval:'auto',allowEdits:true};
   else if(url.endsWith('/team')){if(options.method==='POST'){if(fixture.failTeamOnce){fixture.failTeamOnce=false;return{ok:false,status:503,json:async()=>({error:'Agents could not be added'})}}fixture.team={workspacePath:fixture.workingFolder,workspaceMode:'auto',defaultThreadId:'general',agents:JSON.parse(options.body).agents.map(a=>({agentId:a.agentId||a.host,host:a.host,status:'ready',detail:'Ready.'})),...fixture.teamResult}}body=fixture.team||{agents:[]}}
   else if(url.endsWith('/existing-sessions'))body={items:fixture.sessions||[]};
   else if(url.endsWith('/sessions')&&url.includes('/projects/')&&options.method==='POST'){if(fixture.failLinkOnce){fixture.failLinkOnce=false;return{ok:false,status:409,json:async()=>({error:'A selected chat was not found.'})}}body={defaultThreadId:'general',sessions:[],promptWaiting:true}}
   else if(url.endsWith('/chats')&&options.method==='POST'&&!url.includes('/host-projects/'))body={huddleId:'new-chat',kind:'chat',...JSON.parse(options.body)};
   else if(url.endsWith('/huddles')&&options.method==='POST'){
    const payload=JSON.parse(options.body);
    body={huddleId:'new-huddle',...payload};
    if(fixture.trackHuddleCreates){
      const committed=fixture.committedHuddles||(fixture.committedHuddles=new Map());
      if(committed.has(payload.requestId))assert.deepEqual(committed.get(payload.requestId),body);
      else committed.set(payload.requestId,body);
      if(fixture.loseHuddleResponseOnce){fixture.loseHuddleResponseOnce=false;return{ok:false,status:503,json:async()=>({error:'Thread response unavailable'})}}
    }
   }
   else if(url.endsWith('/huddles'))body={items:fixture.huddles||[]};
   else if(url.includes('/huddles/')&&url.endsWith('/deliveries'))body={items:fixture.deliveries||[]};
   else if(url.includes('/huddles/')&&url.endsWith('/deliveries'))body={items:fixture.deliveries||[]};
   else if(url.includes('/huddles/')&&url.endsWith('/launch'))body={sessionId:'launched-session',invitationText:'Read this huddle using huddle_plan_read.'};
   else if(/\/huddles\/[^/]+\/work\/\d+$/.test(url))body=fixture.work||{};
   else if(url.includes('/huddles/')&&url.endsWith('/decision')){const decision=JSON.parse(options.body);if(fixture.planning&&decision.decision==='Approve'){fixture.planning.huddle.state='Approved';fixture.planning.huddle.workAuthorized=true}body=fixture.planning?.huddle||{}}
   else if(url.includes('/huddles/')&&url.endsWith('/messages')&&options.method==='POST'){
    const payload=JSON.parse(options.body||'{}'),h=fixture.planning?.huddle;
    if(h){
     const ids=(h.participants||[]).map(p=>p.agentId.toLowerCase()),rawTokens=[...(payload.mentions||[]).map(m=>String(m).toLowerCase()),...Array.from(String(payload.message||'').matchAll(/@([a-z0-9_-]+)/gi),m=>m[1].toLowerCase())];
     const expanded=rawTokens.flatMap(token=>token==='all'?ids:token==='leader'?(h.leaderAgentId?[h.leaderAgentId.toLowerCase()]:[]):[token]);
     const mentions=[...new Set(expanded.filter(token=>ids.includes(token)))].sort();
     (fixture.planning.events||(fixture.planning.events=[])).push({sequence:fixture.planning.events.length+1,eventId:'msg-'+calls.length,huddleId:h.huddleId,revision:h.revision,actorKind:'Owner',actorId:'test-user',kind:'owner.message',message:payload.message,dataJson:JSON.stringify({mentions,...(payload.replyToEventId?{replyToEventId:payload.replyToEventId}:{})}),createdAtUtc:'2026-12-13T20:30:00Z'});
    }
    body=h||{};
   }
   else if(url.includes('/huddles/')&&url.endsWith('/leader')&&options.method==='PUT'){
    const payload=JSON.parse(options.body||'{}'),h=fixture.planning?.huddle;
    if(h){
     h.leaderAgentId=payload.leaderAgentId;
     (fixture.planning.events||(fixture.planning.events=[])).push({sequence:fixture.planning.events.length+1,eventId:'leader-'+calls.length,huddleId:h.huddleId,revision:h.revision,actorKind:'Owner',actorId:'test-user',kind:'huddle.leader_elected',message:null,dataJson:JSON.stringify({leaderAgentId:payload.leaderAgentId,source:'owner-override'}),createdAtUtc:'2026-12-13T20:31:00Z'});
    }
    body=h||{};
   }
   else if(url.includes('/huddles/')&&url.endsWith('/workspace-mode')&&options.method==='PUT'){
    const payload=JSON.parse(options.body||'{}'),h=fixture.planning?.huddle;
    if(h){
     h.workspaceMode=payload.workspaceMode;
     if(payload.pathLeases!==undefined)h.pathLeases=payload.pathLeases;
     (fixture.planning.events||(fixture.planning.events=[])).push({sequence:fixture.planning.events.length+1,eventId:'mode-'+calls.length,huddleId:h.huddleId,revision:h.revision,actorKind:'Owner',actorId:'test-user',kind:'huddle.workspace_mode_updated',message:null,dataJson:JSON.stringify({workspaceMode:payload.workspaceMode,...(payload.pathLeases?{pathLeases:payload.pathLeases}:{})}),createdAtUtc:'2026-12-13T20:31:30Z'});
    }
    body=h||{};
   }
   else if(/\/huddles\/[^/]+\/checkpoints\/[^/]+\/resolve$/.test(url)&&options.method==='POST'){
    const payload=JSON.parse(options.body||'{}'),checkpointEventId=decodeURIComponent(url.split('/').at(-2)),h=fixture.planning?.huddle;
    if(h){
     const sourceEvent=(fixture.planning.events||[]).find(e=>e.eventId===checkpointEventId);
     const targetAgentId=sourceEvent?.actorId||null;
     (fixture.planning.events||(fixture.planning.events=[])).push({sequence:fixture.planning.events.length+1,eventId:'cp-res-'+calls.length,huddleId:h.huddleId,revision:h.revision,actorKind:'Owner',actorId:'test-user',kind:'work.checkpoint_resolved',message:payload.note||(payload.decision==='approve'?'Approved next step':payload.decision==='reject'?'Rejected next step':'Guidance provided'),dataJson:JSON.stringify({checkpointEventId,decision:payload.decision,targetAgentId,mentions:targetAgentId?[targetAgentId]:[]}),createdAtUtc:'2026-12-13T20:32:00Z'});
    }
    body=h||{};
   }
   else if(url.includes('/huddles/')&&url.endsWith('/worktrees')&&options.method==='POST'){
    if(!fixture.workingFolder)return{ok:false,status:400,json:async()=>({error:'Working folder is required to provision worktrees.'})};
    const h=fixture.planning?.huddle;
    if(h)h.workspaceMode='worktree';
    body=fixture.worktrees||{workspaceMode:'worktree',items:(h?.participants||[]).map(p=>({agentId:p.agentId,branch:'huddle/'+(h?.huddleId||'plan').slice(0,8)+'/'+p.agentId,path:fixture.workingFolder+'/.llm-huddle/worktrees/'+(h?.huddleId||'plan').slice(0,8)+'/'+p.agentId,provisioned:true,detail:'Git worktree ready'}))};
   }
   else if(/\/huddles\/[^/]+\/blackboard\/[^/?]+$/.test(url)){
    const key=decodeURIComponent(url.split('/').at(-1));
    const entry=(fixture.blackboardEntries||{})[key]||(fixture.planning?.blackboard||[]).find(item=>item.key===key);
    if(!entry)return{ok:false,status:404,json:async()=>({error:'Blackboard entry not found'})};
    body={content:'# Shared contract '+key,...entry};
   }
   else if(url.includes('/huddles/')&&url.endsWith('/blackboard'))body={items:fixture.planning?.blackboard||[]};
   else if(/\/huddles\/[^/]+\/events\?/.test(url)){
    const after=Number(new URL(url,'http://fixture').searchParams.get('afterSequence')||0),events=(fixture.planning?.events||[]).filter((e,i)=>(e.sequence??(i+1))>after);
    body={huddle:fixture.planning?.huddle||{},events,lastEventSequence:fixture.planning?.huddle?.lastEventSequence||events.at(-1)?.sequence||after};
   }
   else if(url.includes('/huddles/'))body=fixture.planning||{};
   else if(url==='/api/operator/connected-chats')body={items:fixture.chats||[]};
   else if(/^\/api\/operator\/projects\/[^/?]+$/.test(url))body=fixture.project||(fixture.projects||[]).find(project=>project.projectId===url.split('/').at(-1))||{projectId:'one',name:'Desktop project'};
   else if(url.endsWith('/chat-connections')&&options.method==='POST')body={connectionId:'new-connection',...JSON.parse(options.body)};
   else if(url.endsWith('/revoke')&&options.method==='POST'){if(fixture.connections?.[0])fixture.connections[0].revokedAtUtc='2026-11-23T10:00:00Z';body={revoked:true}}
   else if(url.includes('/chat-connections/')&&url.endsWith('/messages'))body={items:fixture.messages||[]};
   else if(url.endsWith('/chat-connections'))body={items:fixture.connections||[]};
   else if(/\/projects\/[^/]+\/conversations\?/.test(url))body={items:fixture.invitations?.filter(i=>String(i.needsDecision)===new URL(url,'http://fixture').searchParams.get('needsDecision'))||[]};
   else if(url.startsWith('/api/operator/approval-inbox'))body={items:[]};
   else if(url.startsWith('/api/operator/conversations/test/events'))body={items:[{eventId:'msg',kind:'Comment',actorId:'carbon',revision:1,message:'I accept this assignment.'}]};
   else if(url==='/api/operator/conversations/test')body={
    project:{projectId:'one',name:'Desktop project',kind:'Implementation'},
    invitation:{invitationId:'test',inviterAgentId:'codex',inviteeAgentId:'carbon',revision:1,state:'Ready',consentScope:'PairAlways',terms:{work:'Inspect the desktop interface.',inviterRole:'Author',inviteeRole:'Researcher'},inviterAccepted:true,inviteeAccepted:true},
    approval:{requesterMatchesOperator:true,needsHumanApproval:false,participantAgreement:'Both agents accepted this revision'}
   };
   else if(url.startsWith('/api/operator/projects')||url.startsWith('/api/operator/workspace-chats')){const request=new URL(url,'http://fixture');const all=url.startsWith('/api/operator/workspace-chats')?fixture.workspaceChats||[]:fixture.projects||[],offset=Number(request.searchParams.get('offset')||0),limit=Number(request.searchParams.get('limit')||30);body={items:all.slice(offset,offset+limit),nextOffset:offset+limit<all.length?offset+limit:null}}
   else if(url.startsWith('/api/operator/sessions?'))body={items:['one','two'].map(sessionId=>({sessionId,name:sessionId,providerName:'Test PTY',state:'Running',columns:100,rows:30}))};
   else if(url==='/api/operator/sessions/providers')body={items:[{providerId:'test',displayName:'Test PTY',available:true}]};
   else if(url.includes('/output?'))body={text:'\x1b[2J\x1b[HNative CLI prompt',nextCursor:30,state:'Running',hasMore:false,truncated:false};
   else if(/^\/api\/operator\/sessions\/(one|two)$/.test(url))body={sessionId:url.split('/').at(-1),name:'Test session',providerName:'Test PTY',state:'Running',columns:100,rows:30};
   else body={opened:true};
   return{ok:true,status:200,json:async()=>JSON.parse(JSON.stringify(body))};}
 };
 vm.createContext(context);for(const script of sharedPages)vm.runInContext(script,context);vm.runInContext(sessions,context);vm.runInContext(connectedChats,context);vm.runInContext(planningHuddles,context);vm.runInContext(workspaceRefresh,context);vm.runInContext(nativeProjects,context);vm.runInContext(projectFolder,context);vm.runInContext(projectAccess,context);vm.runInContext(mainScript,context);
 for(let n=0;n<30;n++)await new Promise(resolve=>setImmediate(resolve));
 return{elements,calls,terminals,location,context,timers};
}
module.exports={scenario};
if(require.main===module)(async()=>{
 const refused=await scenario('',{refuseOwner:true});assert.equal(refused.elements.get('workspace').hidden,true);assert.equal(refused.elements.get('notice').textContent,'Open Huddle on the computer it runs on.');
 const opened=await scenario('');assert.equal(opened.elements.get('workspace').hidden,false,'The page opens at once, without a sign-in');assert(opened.calls.every(call=>call.url.startsWith('/api/operator/')&&call.options.headers['X-Huddle-Desktop']==='1'));
 const dual=await scenario('#sessions/one/compare/two');assert.equal(dual.terminals.length,2);assert(dual.terminals.every(terminal=>terminal.writes[0].includes('\x1b[2J')),'VT output reaches each isolated renderer');
 assert(!dual.calls.some(call=>call.options.method==='POST'),'Opening terminals must not launch, send input or stop anything');
 assert(dual.calls.some(call=>call.url.endsWith('/output?afterCursor=0&maxCharacters=32768')),'A server without a live connection is read step by step');
 vm.runInContext('managedPaneCleanup()',dual.context);
 const streamed=JSON.stringify({type:'terminal',sessionId:'two',text:'grün ✓',nextCursor:6,truncated:false,state:'Running'})+'\n';
 const all=await scenario('#sessions/all',{live:[JSON.stringify({type:'start'})+'\n'+streamed.slice(0,40),streamed.slice(40)]});
 assert.equal(all.terminals.length,2,'Every running terminal is shown side by side');assert.deepEqual(all.terminals.map(terminal=>terminal.writes),[[],['grün ✓']]);
 assert.deepEqual(all.calls.filter(call=>call.url.includes('/live?')).map(call=>call.url),['/api/operator/live?terminals=one:0,two:0'],'All terminals share one connection');
 assert(!all.calls.some(call=>call.url.includes('/output?')||call.options.method==='POST'));
 vm.runInContext('managedPaneCleanup()',all.context);
 const home=await scenario(''),homeNodes=home.elements.get('view').descendants();
 assert(homeNodes.some(el=>el.tagName==='h2'&&el.textContent==='Workspace overview'));
 assert(!homeNodes.some(el=>el.textContent==='Invitations awaiting your decision'));
 const conversation=await scenario('#project/one/conversation/test');
 const nodes=conversation.elements.get('view').descendants();
 assert(nodes.some(el=>el.textContent==='Ready to start'));
 const manage=nodes.find(el=>el.tagName==='details'&&el.children[0]?.textContent==='Manage permission');
 assert.equal(manage?.open,false);
 assert(nodes.some(el=>el.textContent==='I accept this assignment.'));
 assert(!conversation.calls.some(call=>call.options.method==='POST'));
 console.log('Passed 5 dashboard workflows: workspace overview, approved conversation, no sign-in, refusal from elsewhere, two-terminal view. Terminal rendering is mocked; no CLI was launched.');
})().catch(error=>{console.error(error);process.exitCode=1});


