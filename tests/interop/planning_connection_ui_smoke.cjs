// Explicit project-scoped native planning consent. Disposable API/DOM only.
const {scenario}=require('./dashboard_ui_smoke.cjs'),assert=require('node:assert/strict');
const nodes=app=>app.elements.get('view').descendants(),button=(app,label)=>nodes(app).find(node=>node.tagName==='button'&&node.textContent===label),writes=app=>app.calls.filter(call=>call.options.method==='PUT');
(async()=>{const fixture={participantCatalog:{items:[{agentId:'codex',displayName:'Codex'},{agentId:'carbon',displayName:'Carbon'}]},workingFolder:'C:/saved',planningConnections:[{agentId:'codex',enabled:true,status:'idle',ready:false,lastHeartbeatUtc:'2020-01-01T00:00:00Z'}],failConnectionOnce:true};const app=await scenario('#project/one/start-huddle',true,fixture),form=nodes(app).find(node=>node.tagName==='form'),goal=form.descendants().find(node=>node.tagName==='textarea'),checks=form.descendants().filter(node=>node.type==='checkbox');checks[0].checked=checks[1].checked=true;checks[0].onchange();goal.value='Preserve my planning draft';const folder=nodes(app).find(node=>node['aria-label']==='Project folder (optional)');folder.value='C:/draft';folder.oninput();
 assert.equal(writes(app).length,0);assert(nodes(app).some(node=>node.textContent==='Host offline'),'Persisted idle is not live readiness');await button(app,'Connect Carbon for planning').onclick();assert.equal(goal.value,'Preserve my planning draft');assert.equal(folder.value,'C:/draft');assert(nodes(app).some(node=>node.textContent==='Planning host unavailable'));assert.equal(writes(app).length,1);
 await button(app,'Connect Carbon for planning').onclick();assert.deepEqual(JSON.parse(writes(app)[1].options.body),{enabled:true});assert(nodes(app).some(node=>node.textContent==='Host offline'));fixture.planningConnections.find(item=>item.agentId==='carbon').ready=true;fixture.planningConnections.find(item=>item.agentId==='carbon').status='idle';await app.timers[0]();assert(nodes(app).some(node=>node.textContent==='Host ready'));assert.equal(goal.value,'Preserve my planning draft');assert.equal(folder.value,'C:/draft');assert.equal(checks[0].checked,true);assert(!app.calls.some(call=>call.url.endsWith('/huddles')&&call.options.method==='POST'));
 await button(app,'Disconnect Carbon').onclick();assert.deepEqual(JSON.parse(writes(app).at(-1).options.body),{enabled:false});assert.equal(button(app,'Connect Carbon for planning').hidden,false);assert(nodes(app).some(node=>node.textContent.includes('Host billing applies. Work needs your approval.')));
 const waiting=await scenario('#project/one/huddle/plan',true,{participantCatalog:fixture.participantCatalog,planningConnections:[{agentId:'codex',enabled:true,status:'idle',ready:true}],planning:{huddle:{huddleId:'plan',revision:1,state:'Planning',participants:[{agentId:'codex'},{agentId:'carbon'}]},events:[]}});assert.equal(writes(waiting).length,0);assert(nodes(waiting).some(node=>node.textContent.includes('Uses your signed-in Codex account')));assert(!nodes(waiting).some(node=>node.textContent.startsWith('Connect a persistent host listener')));await button(waiting,'Connect Carbon for planning').onclick();assert.equal(writes(waiting).length,1);assert(!waiting.calls.some(call=>call.url.endsWith('/decision')&&call.options.method==='POST'));assert(nodes(waiting).some(node=>node.textContent==='No role proposed yet'));
 assert.equal(button(waiting,'Connect Carbon for planning').parentElement.className,'planning-quick-connections');
 assert.equal(button(waiting,'Connect Codex for planning').hidden,true);
 assert.equal(nodes(waiting).find(node=>node.className==='planning-decision-rail').hidden,true);
 assert.equal(button(waiting,'Stop thread').hidden,false);
 const partialData={participantCatalog:fixture.participantCatalog,planningConnections:[
   {agentId:'codex',enabled:true,ready:true,hostAlive:true},
   {agentId:'carbon',enabled:true,ready:false,hostAlive:false}
 ],planning:{huddle:{huddleId:'plan',revision:1,state:'Planning',allRolesProposed:false,participants:[
   {agentId:'codex',role:'Author',contribution:'Compare the sources.',acceptedRevision:1},
   {agentId:'carbon'}
 ]},events:[]}};
 const partial=await scenario('#project/one/huddle/plan',true,partialData);
 const status=nodes(partial).find(node=>node.className==='plan-decision-summary');
 const bridge=nodes(partial).find(node=>node.tagName==='a'&&node.textContent==='Carbon is waiting for Antigravity');
 assert.equal(status.textContent,'Codex agreed. Waiting for Carbon’s proposal.');
 assert.equal(bridge.parentElement.className,'planning-quick-connections');
 assert.equal(bridge.hidden,false);
 assert(bridge.href.endsWith('#configure-the-antigravity-bridge-once'));
 const pollPartial=()=>partial.timers.filter(fn=>fn.toString().includes('!stillCurrent()')).at(-1)();
 partialData.planningConnections[1].hostAlive=true;
 await pollPartial();
 assert.equal(bridge.hidden,true);
 assert.equal(status.textContent,'Codex agreed. Waiting for Carbon’s proposal.');
 partialData.planningConnections[1].hostAlive=false;
 partialData.planning.planningRoutes=[{agentId:'carbon',projectId:'other',huddleId:'plan',ready:true}];
 await pollPartial();
 assert.equal(bridge.hidden,false);
 partialData.planning.planningRoutes[0].projectId='one';
 await pollPartial();
 assert.equal(bridge.hidden,true);
 delete partialData.planning.huddle.participants[0].acceptedRevision;
 await pollPartial();
 assert.equal(status.textContent,'Waiting for Carbon’s proposal.');
 const eligible={items:[{agentId:'codex',displayName:'Codex',registered:true,nativeHost:'codex',canConnectPlanning:true},{agentId:'carbon',displayName:'Carbon',registered:true,nativeHost:'antigravity',canConnectPlanning:true}]};
 const start=async data=>{
   const app=await scenario('#project/one/start-huddle',true,{participantCatalog:eligible,...data});
   const form=nodes(app).find(node=>node.tagName==='form'),goal=form.descendants().find(node=>node.tagName==='textarea');
   const [codex,carbon]=form.descendants().filter(node=>node.type==='checkbox');
   codex.checked=carbon.checked=true;codex.onchange();goal.value='Compare sources';
   const label=nodes(app).find(node=>node.tagName==='span'&&node.textContent.includes('when I create this thread'))?.parentElement;
   return {app,goal,label,submit:()=>form.onsubmit({preventDefault(){}})};
 };
 const automatic=await start({planningConnections:[{agentId:'carbon',enabled:false}],failConnectionOnce:true});
 assert(automatic.label.children[1].textContent.startsWith('Connect Codex for planning'));
 assert(automatic.label.children[0].checked);
 assert.equal(writes(automatic.app).length,0);
 await automatic.submit();
 assert.equal(automatic.goal.value,'Compare sources');
 assert(!automatic.app.calls.some(call=>call.options.method==='POST'));
 await automatic.submit();
 const mutations=automatic.app.calls.filter(call=>['PUT','POST'].includes(call.options.method));
 assert.deepEqual(mutations.map(call=>call.url.split('/').at(-1)),['codex','codex','huddles']);
 assert(mutations.slice(0,2).every(call=>JSON.parse(call.options.body).enabled===true));
 const manual=await start({planningConnections:[{agentId:'carbon',enabled:true}]});
 manual.label.children[0].checked=false;
 await manual.submit();
 assert.equal(writes(manual.app).length,0);
 assert(manual.app.calls.some(call=>call.options.method==='POST'&&call.url.endsWith('/huddles')));
 console.log('Passed planning connection UI: manual controls, direct connect on an idle thread, connect-on-create and retry, explicit opt-out, preserved prior disconnect and draft.');})().catch(error=>{console.error(error);process.exitCode=1});
