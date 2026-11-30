// Isolated real desktop browser + mock API only. Never starts a model, native CLI or paid call.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require(process.env.HUDDLE_PLAYWRIGHT_PATH||'playwright-core');
const root=path.resolve(__dirname,'../..'),assets=path.join(root,'src/LlmHuddle.Cli/Server/DashboardAssets');
const html=fs.readFileSync(path.join(root,'src/LlmHuddle.Cli/Server/CollaborationDashboard.cs'),'utf8').match(/private const string Html = """\r?\n([\s\S]*?)\r?\n""";/)[1];
const project={projectId:'fixture-project',name:'Evidence comparison',description:'Disposable planning fixture',kind:'Research'};
const catalog={items:[{agentId:'codex',displayName:'Codex',registered:true,canLaunch:false,nativeHost:'codex',canConnectPlanning:true},{agentId:'gemini',displayName:'Gemini',registered:true,canLaunch:false,nativeHost:'antigravity',canConnectPlanning:true},{agentId:'claude',displayName:'Claude',registered:false,canLaunch:false},{agentId:'api-review',displayName:'Configured API reviewer',metered:true,maxCallReserveUsd:.01}],maxCalls:12,outputCap:512};
let snapshot=null,posts=[],workspaceProjectAvailable=true,destinations=[],workThreads=[],workData={},workingFolder=null,failFolderOnce=false,planningConnections=[],connectionWrites=[];
const nativeHosts={items:[{host:'codex',label:'Codex CLI',available:true,canCreate:true,canResume:true,canRequestWorkspaceEdits:true,detail:'Local CLI supports verified new or existing native conversations.'},{host:'antigravity',label:'Antigravity desktop',available:true,canCreate:false,canResume:true,detail:'Existing bound sidecar only.'}]};
const json=(response,body,status=200)=>{response.writeHead(status,{'Content-Type':'application/json','Cache-Control':'no-store'});response.end(JSON.stringify(body))};
const server=http.createServer(async(request,response)=>{
 const url=new URL(request.url,'http://fixture');let raw='';for await(const chunk of request)raw+=chunk;const body=JSON.parse(raw||'{}');if(request.method==='POST')posts.push({path:url.pathname,body});
 if(url.pathname==='/'){response.writeHead(200,{'Content-Type':'text/html'});response.end(html);return}
 if(url.pathname==='/favicon.ico'){response.writeHead(204);response.end();return}
 if(url.pathname.startsWith('/assets/')){const name=path.basename(url.pathname),file=path.join(assets,name);if(fs.existsSync(file)){response.writeHead(200,{'Content-Type':name.endsWith('.css')?'text/css':'application/javascript'});fs.createReadStream(file).pipe(response);return}}
 if(url.pathname==='/api/dashboard/status')return json(response,{authenticated:true});
 if(url.pathname==='/api/operator/status')return json(response,{operatorUserId:'fixture-owner'});
 if(url.pathname==='/api/operator/planning-participants')return json(response,catalog);
 if(url.pathname==='/api/operator/native-hosts')return json(response,nativeHosts);
 if(url.pathname.includes('/planning-connections/')){const agentId=url.pathname.split('/').at(-1),connection={agentId,enabled:body.enabled,status:'waiting',ready:false,workspacePath:'C:/fixture/node workspace'};connectionWrites.push(body);planningConnections=planningConnections.filter(item=>item.agentId!==agentId).concat(connection);return json(response,connection)}
 if(url.pathname.endsWith('/planning-connections'))return json(response,{items:planningConnections});
 if(url.pathname.endsWith('/working-folder')){if(request.method==='PUT'){if(failFolderOnce){failFolderOnce=false;return json(response,{error:'Fixture folder validation failed'},400)}workingFolder=body.workspacePath}return json(response,{workspacePath:workingFolder})}
 if(url.pathname.includes('/native-chats/'))return json(response,{items:[{nativeId:'11111111-2222-4333-8444-555555555555',label:'Verified fixture native conversation'}]});
 if(url.pathname.includes('/destinations/')&&request.method==='POST'){const destination={agentId:url.pathname.split('/').at(-1),...body,status:'Selected',detail:'Waiting for approved revision.'};destinations=[destination];return json(response,destination)}
 if(url.pathname.endsWith('/destinations'))return json(response,{items:destinations});
 if(/\/work\/\d+$/.test(url.pathname)){const revision=Number(url.pathname.split('/').at(-1)),active=snapshot.huddle.state==='Approved'&&snapshot.huddle.revision===revision;return json(response,{...workData[revision],currentRevision:snapshot.huddle.revision,state:snapshot.huddle.state,workAuthorized:active,status:active?'active':snapshot.huddle.state==='Stopped'?'stopped':'superseded'})}
 if(url.pathname==='/api/operator/projects')return json(response,{items:workspaceProjectAvailable?[project,{projectId:'second-project',name:'Second project'}]:[]});
 if(url.pathname==='/api/operator/workspace-project'&&request.method==='POST'){workspaceProjectAvailable=true;return json(response,project)}
 if(url.pathname==='/api/operator/projects/fixture-project')return json(response,project);
 if(url.pathname.endsWith('/huddles')&&request.method==='POST'){
  workThreads=[];workData={};destinations=[];
  snapshot={huddle:{huddleId:'fixture-huddle',projectId:project.projectId,goal:body.goal,revision:1,state:'Planning',allRolesProposed:false,allAccepted:false,workAuthorized:false,planningBudgetUsd:body.planningBudgetUsd||0,participants:body.agentIds.map(agentId=>({agentId,discussionCount:0,proposalCount:0,remainingContributions:20}))},events:[],budget:{limitUsd:body.planningBudgetUsd||0,reservedUsd:0,calls:0,maxCalls:12,outputCap:512,attempts:[]}};return json(response,snapshot.huddle)
 }
 if(url.pathname.endsWith('/huddles'))return json(response,{items:snapshot?[snapshot.huddle]:[]});
 if(url.pathname.endsWith('/decision')){if(body.expectedRevision!==snapshot.huddle.revision)return json(response,{error:'Revision changed'},409);if(body.decision==='Approve'){snapshot.huddle.state='Approved';snapshot.huddle.workAuthorized=true;const revision=snapshot.huddle.revision,approvedAtUtc='2026-11-23T12:00:00Z';workThreads=[{approvedBy:'fixture-owner',threadId:'work-'+revision,revision,approvedAtUtc,progressCount:0,active:true}];workData[revision]={threadId:'work-'+revision,huddleId:'fixture-huddle',projectId:project.projectId,revision,approvedAtUtc,goal:snapshot.huddle.goal,participants:JSON.parse(JSON.stringify(snapshot.huddle.participants)),events:[{kind:'work.approved',actorKind:'Owner',actorId:'fixture-owner',createdAtUtc:approvedAtUtc}]}}if(body.decision==='RequestChanges'){workThreads.forEach(thread=>thread.active=false);snapshot.huddle.revision++;snapshot.huddle.state='ChangesRequested';snapshot.huddle.ownerFeedback=body.reason;snapshot.huddle.allAccepted=false;snapshot.huddle.workAuthorized=false;snapshot.huddle.participants.forEach(p=>p.acceptedRevision=null)}if(body.decision==='Stop')snapshot.huddle.state='Stopped';return json(response,snapshot.huddle)}
 if(url.pathname.includes('/huddles/'))return json(response,{...snapshot,workThreads});
 if(url.pathname.startsWith('/api/operator/'))return json(response,{items:[]});
 json(response,{error:'Fixture route not found'},404);
});
(async()=>{
 await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));const origin='http://127.0.0.1:'+server.address().port;
 const executable=process.env.HUDDLE_BROWSER_PATH||['C:/Program Files/Google/Chrome/Application/chrome.exe','/usr/bin/chromium'].find(file=>fs.existsSync(file));
 const browser=await chromium.launch({headless:true,executablePath:executable,args:['--disable-background-networking','--no-first-run']});
 try{const context=await browser.newContext({viewport:{width:1920,height:1080}}),page=await context.newPage(),errors=[];page.on('pageerror',error=>errors.push(error.message));await page.route('**/*',route=>route.request().url().startsWith(origin)?route.continue():route.abort());
  await page.goto(origin+'/#start-huddle');
  const projectPicker=page.getByLabel('Project',{exact:true}),goalInput=page.getByLabel('What should this thread achieve?');
  await goalInput.fill('Keep this draft across project selection');
  await page.getByRole('checkbox',{name:/^Codex/}).check();
  assert(await page.getByRole('button',{name:'Create thread'}).isDisabled());
  await projectPicker.selectOption('second-project');
  await page.getByLabel('Project folder (optional)',{exact:true}).fill('C:/private-to-second-project');
  await projectPicker.selectOption(project.projectId);
  await page.getByRole('link',{name:'Use an existing chat instead…'}).waitFor();
  assert.equal(await page.getByLabel('Project folder (optional)',{exact:true}).inputValue(),'');
  assert.equal(await goalInput.inputValue(),'Keep this draft across project selection');
  assert(await page.getByRole('checkbox',{name:/^Codex/}).isChecked());
  assert.equal(new URL(page.url()).hash,'#start-huddle');assert.equal(posts.length,0);
  await page.goto(origin+'/#project/fixture-project');await page.locator('.section-top').getByRole('link',{name:'New thread',exact:true}).click();await page.getByRole('heading',{name:'New thread',exact:true}).waitFor();assert.equal(await projectPicker.inputValue(),project.projectId);assert.equal(posts.length,0);await page.getByRole('link',{name:'Use an existing chat instead…'}).waitFor();
  await page.getByLabel('What should this thread achieve?').fill('Compare the evidence and negotiate who checks each source.');await page.getByRole('checkbox',{name:/^Codex/}).check();await page.getByRole('checkbox',{name:/^Gemini/}).check();await page.getByRole('checkbox',{name:/^Claude/}).check();assert(await page.getByRole('checkbox',{name:/^Configured API reviewer/}).isDisabled());await page.getByRole('checkbox',{name:/^Claude/}).uncheck();
  assert.equal(await page.locator('.planning-connections details[open]').count(),0);assert.equal(connectionWrites.length,0);
  if(process.env.HUDDLE_GUIDE_IMAGES)await page.locator('#view').screenshot({path:path.join(process.env.HUDDLE_GUIDE_IMAGES,'start-project-huddle.png')});
  await page.locator('.planning-participant-row[data-agent-id=gemini] > summary').click();await page.getByRole('button',{name:'Connect Gemini for planning',exact:true}).click();await page.getByText('Waiting for host',{exact:true}).waitFor();assert.deepEqual(connectionWrites,[{enabled:true}]);planningConnections[0].ready=true;planningConnections[0].status='idle';await page.getByText('Host ready',{exact:true}).waitFor();assert.equal(await page.getByLabel('What should this thread achieve?').inputValue(),'Compare the evidence and negotiate who checks each source.');assert(await page.getByRole('checkbox',{name:/^Codex/}).isChecked());assert(await page.getByRole('checkbox',{name:/^Gemini/}).isChecked());assert.equal(posts.length,0);await page.getByRole('button',{name:'Disconnect Gemini',exact:true}).click();await page.getByRole('button',{name:'Connect Gemini for planning',exact:true}).waitFor();assert.deepEqual(connectionWrites.at(-1),{enabled:false});
  const projectFolder=page.getByLabel('Project folder (optional)',{exact:true});assert(await projectFolder.isVisible());await projectFolder.fill('C:/fixture/shared folder');failFolderOnce=true;await page.getByRole('button',{name:'Create thread',exact:true}).click();await page.getByText('Fixture folder validation failed',{exact:true}).waitFor();assert.equal(await projectFolder.inputValue(),'C:/fixture/shared folder');assert.equal(await page.getByLabel('What should this thread achieve?').inputValue(),'Compare the evidence and negotiate who checks each source.');assert.equal(posts.length,0);
  assert(await page.getByRole('checkbox',{name:/^Connect Codex for planning when I create this thread/}).isChecked());await page.getByRole('button',{name:'Create thread',exact:true}).click();await page.getByRole('heading',{name:'Plan',exact:true}).waitFor();assert.deepEqual(connectionWrites,[{enabled:true},{enabled:false},{enabled:true,onlyIfMissing:true}]);assert.equal(workingFolder,'C:/fixture/shared folder');assert.equal(posts.length,1);assert(!('planningBudgetUsd' in posts[0].body));assert(await page.getByRole('button',{name:/^Approve revision/}).isHidden());assert(await page.getByText('Waiting for proposals.',{exact:true}).isVisible());assert(await page.getByText('Request changes',{exact:true}).isHidden());assert(await page.getByRole('button',{name:'Connect Gemini for planning',exact:true}).isVisible());assert(await page.getByRole('button',{name:'Stop thread',exact:true}).isVisible());assert.equal(await page.locator('.planning-participant-row').count(),2);assert.equal(await page.getByRole('button',{name:/Launch .* CLI/}).count(),0);
  snapshot.listeningAgentIds=['codex','gemini'];snapshot.planningRoutes=[{agentId:'codex',projectId:'other',huddleId:'fixture-huddle',ready:true},{agentId:'gemini',projectId:project.projectId,huddleId:'fixture-huddle',ready:true}];await page.getByRole('button',{name:'Refresh',exact:true}).click();await page.locator('.planning-participant-row[data-agent-id=gemini] > summary').click();await page.getByText('Host ready',{exact:true}).waitFor();assert.equal(await page.getByText('Host ready',{exact:true}).count(),1);
  const transcript=page.getByRole('region',{name:'Conversation',exact:true});assert.equal(await transcript.getAttribute('tabindex'),'0');
  snapshot.planningRoutes[1].lastDelivery={revision:1,status:'accepted'};snapshot.events=Array.from({length:40},(_,n)=>({eventId:'scroll-'+n,actorId:'gemini',kind:'agent.discuss',revision:1,message:'Historical message '+n+' '+('Recorded discussion. '.repeat(15)),createdAtUtc:'2026-11-27T12:00:00Z'}));await page.getByText(/Host accepted delivery/).waitFor();await transcript.getByText(/Historical message 39/).waitFor();const scroll=await transcript.evaluate(el=>({top:el.scrollTop,height:el.clientHeight,total:el.scrollHeight}));assert(scroll.total>scroll.height&&scroll.total-scroll.top-scroll.height<3,JSON.stringify(scroll));
  await transcript.focus();await transcript.evaluate(el=>el.scrollTop=120);snapshot.events.push({eventId:'scroll-40',actorId:'codex',kind:'agent.discuss',revision:1,message:'New message while reading history',createdAtUtc:'2026-11-27T12:01:00Z'});await transcript.getByText('New message while reading history',{exact:true}).waitFor();assert(Math.abs(await transcript.evaluate(el=>el.scrollTop)-120)<3);assert(await transcript.evaluate(el=>el===document.activeElement));
  const jump=page.getByRole('button',{name:/1 new message/});await jump.click();
  assert(await jump.isHidden());assert(await transcript.evaluate(el=>el===document.activeElement));
  snapshot.events.push({eventId:'scroll-41',actorId:'gemini',kind:'agent.discuss',revision:1,message:'New message at bottom',createdAtUtc:'2026-11-27T12:02:00Z'});await transcript.getByText('New message at bottom',{exact:true}).waitFor();
  assert(await transcript.evaluate(el=>el.scrollHeight-el.scrollTop-el.clientHeight<3));
  assert.match(await transcript.locator('.planning-transcript-line').first().innerText(),/Historical message 0 /);
  assert.match(await transcript.locator('.planning-transcript-line').last().innerText(),/New message at bottom/);
  assert(await transcript.evaluate(el=>getComputedStyle(el).backgroundColor==='rgb(255, 255, 255)'&&el.clientHeight>=128));
  assert.equal(await transcript.locator('textarea,input,[contenteditable=true],details').count(),0);
  const workSettings=page.locator('details.planning-native-destinations');assert.equal(await workSettings.getAttribute('open'),null);await workSettings.locator(':scope > summary').click();const nativeEditor=page.locator('.planning-native-destinations details').filter({has:page.getByText('Work chat for Codex',{exact:true})});await nativeEditor.locator('summary').click();assert.equal(await nativeEditor.getByLabel('Work host for Codex').inputValue(),'');await nativeEditor.getByLabel('Work host for Codex').selectOption('codex');await nativeEditor.getByLabel('Conversation choice for Codex').selectOption('existing');await nativeEditor.getByLabel('Existing native conversation ID for Codex').fill('11111111-2222-4333-8444-555555555555');assert.equal(await nativeEditor.getByLabel('Folder scope for Codex').inputValue(),'C:/fixture/shared folder');await nativeEditor.getByRole('checkbox',{name:'Use a different folder for Codex',exact:true}).check();await nativeEditor.getByLabel('Folder scope for Codex').fill('C:/fixture/project scope');await nativeEditor.getByRole('button',{name:'Find native conversations in this folder'}).click();await nativeEditor.getByLabel('Matching native conversations for Codex').selectOption('11111111-2222-4333-8444-555555555555');assert(!(await nativeEditor.getByRole('checkbox',{name:/Allow edits/}).isChecked()));assert(await nativeEditor.getByRole('checkbox',{name:'Use this destination for future huddles in this project',exact:true}).isHidden());await nativeEditor.getByRole('checkbox',{name:/Allow handoff/}).check();await nativeEditor.getByRole('button',{name:'Save work chat',exact:true}).click();await page.getByText('Status: Selected',{exact:true}).waitFor();assert(!posts.some(post=>post.path.includes('/input')));
  snapshot.huddle.revision=2;snapshot.huddle.allRolesProposed=true;snapshot.huddle.participants[0]={...snapshot.huddle.participants[0],role:'Evidence author',contribution:'Summarize the primary sources.',acceptedRevision:2};snapshot.huddle.participants[1]={...snapshot.huddle.participants[1],role:'Source reviewer',contribution:'Verify the citations.',acceptedRevision:1};snapshot.events=[{actorId:'gemini',kind:'agent.discuss',revision:2,message:'<img src=x onerror=alert(1)> Recorded reply only.',createdAtUtc:'2026-11-23T12:00:00Z'}];
  await page.getByRole('button',{name:'Refresh',exact:true}).click();await page.getByRole('heading',{name:'Plan',exact:true}).waitFor();assert(await page.getByRole('button',{name:/^Approve revision/}).isHidden());await page.getByText('Verify the citations.',{exact:true}).waitFor();assert(await page.getByText('Accepted an earlier revision; current revision 2 still needs acceptance.').isVisible());assert.equal(await page.locator('.timeline img').count(),0);
  snapshot.huddle.participants[1].acceptedRevision=2;snapshot.huddle.allAccepted=true;await page.getByRole('button',{name:'Refresh',exact:true}).click();const approve=page.getByRole('button',{name:'Approve revision 2',exact:true});await page.getByRole('button',{name:'I reviewed revision 2'}).click();await approve.waitFor();assert(!(await approve.isDisabled()));await approve.click();await page.locator('.plan-decision-summary').filter({hasText:/approved/i}).waitFor();assert.equal(posts.at(-1).body.expectedRevision,2);assert.equal(posts.at(-1).body.decision,'Approve');assert(!posts.some(post=>post.path.includes('/input')));
  snapshot.planningDeliveries=[{agentId:'gemini',revision:2,mode:'antigravity-approved',status:'accepted'},{agentId:'codex',revision:1,mode:'antigravity-approved',status:'failed'}];
  const threadUrl=page.url();
  const approval=page.locator('.thread-work-record > summary').filter({hasText:'Approved by fixture-owner'});
  assert(await approval.isHidden());
  await page.getByText('Approval history',{exact:true}).click();
  await approval.click();
  const record=page.locator('details.thread-work-record[open]');
  await record.getByText('Approved plan · version 2',{exact:true}).waitFor();
  assert.doesNotMatch(await record.locator(':scope > summary').innerText(),/plan (?:version )?2/i);
  assert.equal(await record.getByRole('link',{name:'Jump to first update'}).count(),0);
  await record.getByText('Delivery details',{exact:true}).click();
  await record.getByText(/Approval handoff: accepted/).waitFor();
  assert.equal(await record.getByText(/Approval handoff: failed/).count(),0);
  workData[2].events.push({kind:'work.progress',actorKind:'Agent',actorId:'codex',message:'Codex first recorded progress.',createdAtUtc:'2026-11-23T12:05:00Z'});
  snapshot.events.push({eventId:'old',revision:1,actorKind:'Agent',actorId:'gemini',kind:'work.progress',message:'Earlier plan update'}, {eventId:'reply',revision:2,actorKind:'Agent',actorId:'codex',kind:'work.native_reply',message:'Earlier chat reply'}, {...workData[2].events.at(-1),eventId:'first',revision:2}, {eventId:'second',revision:2,actorKind:'Agent',actorId:'codex',kind:'work.progress',message:'Second progress update'});
  workThreads[0].progressCount=2;
  await page.getByRole('button',{name:'Refresh',exact:true}).click();
  await record.getByRole('link',{name:'Jump to first update'}).click();
  assert.equal(await page.getByText('Codex first recorded progress.',{exact:true}).count(),1);
  assert.match(await page.locator(':focus').innerText(),/Codex first recorded progress/);
  assert.equal(page.url(),threadUrl);
  if(process.env.HUDDLE_GUIDE_IMAGES)await transcript.screenshot({path:path.join(process.env.HUDDLE_GUIDE_IMAGES,'huddle-progress-reports.png')});
  await approval.click();
  assert.equal(await page.locator('details.thread-work-record[open]').count(),0);
  await page.getByText('Approval history',{exact:true}).click();
  await page.getByText('Request changes',{exact:true}).click();await page.getByLabel('What should change?').fill('Recheck the source dates.');await page.getByRole('button',{name:'Send change request',exact:true}).click();await page.getByRole('heading',{name:'Plan',exact:true}).waitFor();assert(await page.getByRole('button',{name:'Approve revision 3'}).isHidden());
  await page.goto(origin+'/#project/fixture-project/start-huddle');await page.getByLabel('What should this thread achieve?').fill('Budgeted API planning fixture');await page.getByRole('checkbox',{name:/^Codex/}).check();await page.getByRole('checkbox',{name:/^Configured API reviewer/}).check();assert(await page.getByText(/At most 12 planning calls; output cap 512/).isVisible());await page.getByLabel('Huddle metered planning limit (USD)').fill('0.50');const before=posts.length;await page.getByRole('button',{name:'Create thread',exact:true}).click();assert.equal(posts.length,before);await page.getByLabel('I authorize metered planning API calls within this explicit Huddle reservation limit.').check();await page.getByRole('button',{name:'Create thread',exact:true}).click();await page.getByRole('heading',{name:'Plan',exact:true}).waitFor();assert.equal(posts.at(-1).body.planningBudgetUsd,.5);
  if(process.env.HUDDLE_UI_ARTIFACTS){fs.mkdirSync(process.env.HUDDLE_UI_ARTIFACTS,{recursive:true});await page.screenshot({path:path.join(process.env.HUDDLE_UI_ARTIFACTS,'planning-huddle.png'),fullPage:true})}
  snapshot.budget.notices=['Context too large for the configured API planning limit.'];await page.getByRole('button',{name:'Refresh',exact:true}).click();await page.locator('.thread-tools summary').filter({hasText:/API budget|Planning alerts/}).click();await page.getByText('Context too large for the configured API planning limit.',{exact:true}).waitFor();
  workspaceProjectAvailable=false;await page.goto(origin+'/#start-huddle');await page.getByRole('button',{name:'Use this workspace as the project',exact:true}).click();await page.getByLabel('Project folder (optional)',{exact:true}).waitFor();assert.equal(await page.getByLabel('Project',{exact:true}).inputValue(),'fixture-project');assert.equal(new URL(page.url()).hash,'#start-huddle');await page.getByLabel('What should this thread achieve?').waitFor();assert.equal(posts.at(-1).path,'/api/operator/workspace-project');
  let trash=[];
  await page.route('**/api/operator/trash**',route=>{
    const [,action,projectId,threadId]=new URL(route.request().url()).pathname.split('/trash').at(-1).split('/');
    if(action==='move')trash=[{projectId,threadId,title:threadId?snapshot.huddle.goal:project.name,deletedAt:new Date().toISOString()}];
    if(action==='restore')trash=[];
    return route.fulfill({json:{items:trash}});
  });
  await page.goto(origin+'/#project/fixture-project/huddle/fixture-huddle');
  await page.getByText('Full request',{exact:true}).click();
  const removeThread=page.getByRole('button',{name:'Move thread to Trash'});
  page.once('dialog',d=>d.dismiss());await removeThread.click();assert.equal(trash.length,0);
  page.once('dialog',d=>d.accept());await removeThread.click();await page.waitForURL('**/#project/fixture-project');
  await page.getByRole('link',{name:'Trash',exact:true}).click();
  await page.getByRole('button',{name:'Restore thread'}).click();await page.getByText('Trash is empty.').waitFor();
  await page.goto(origin+'/#project/fixture-project');
  page.once('dialog',d=>d.accept());await page.getByRole('button',{name:'Move project to Trash'}).click();
  await page.getByRole('button',{name:'Restore project'}).click();await page.getByText('Trash is empty.').waitFor();
  assert.deepEqual(errors,[]);await context.close();console.log('Passed isolated desktop planning, approval history, budget limits, and thread and project Trash controls.');
 }finally{await browser.close();await new Promise(resolve=>server.close(resolve))}
})().catch(error=>{console.error(error);server.close();process.exitCode=1});


