// Real desktop browser, isolated host/project/chat metadata fixture. No native process or live account.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require(process.env.HUDDLE_PLAYWRIGHT_PATH||'playwright-core');
const root=path.resolve(__dirname,'../..'),assets=path.join(root,'src/LlmHuddle.Cli/Server/DashboardAssets'),html=fs.readFileSync(path.join(root,'src/LlmHuddle.Cli/Server/DashboardAssets/index.html'),'utf8');
const hosts={items:['codex','claude','antigravity'].map(host=>({host,label:{codex:'Codex',claude:'Claude',antigravity:'Antigravity'}[host],available:true,canBindFolder:true,canCreateNativeProject:host!=='claude',nativeActionLabel:host==='codex'?'Open folder in Codex':'Create Antigravity project',detail:'Folder-backed context; no native desktop project object is created.'}))};
const first='11111111-2222-4333-8444-555555555555',second='22222222-2222-4333-8444-555555555555';let projects=[],bindings=[],writes=[],failBinding=true;
const folders=new Map();let failFolder=true;
const participants=[{agentId:'desktop-codex',displayName:'Codex · desktop',nativeHost:'codex',registered:true,canConnectPlanning:true},{agentId:'carbon',displayName:'Carbon',nativeHost:'antigravity',registered:true,canConnectPlanning:true}];
let sharedSetup=false,sharedThread=null,loseThreadResponse=true;
const server=http.createServer(async(request,response)=>{const url=new URL(request.url,'http://fixture');let raw='';for await(const chunk of request)raw+=chunk;const body=JSON.parse(raw||'{}'),json=(value,status=200)=>{response.writeHead(status,{'Content-Type':'application/json','Cache-Control':'no-store'});response.end(JSON.stringify(value))};if(request.method!=='GET')writes.push({path:url.pathname,body});
 if(url.pathname==='/'){response.writeHead(200,{'Content-Type':'text/html'});return response.end(html)}if(url.pathname.startsWith('/assets/')){const file=path.join(assets,path.basename(url.pathname));if(fs.existsSync(file)){response.writeHead(200,{'Content-Type':file.endsWith('.css')?'text/css':'application/javascript'});return fs.createReadStream(file).pipe(response)}}
 if(url.pathname==='/api/dashboard/status')return json({authenticated:true});if(url.pathname==='/api/operator/status')return json({operatorUserId:'fixture'});if(url.pathname==='/api/operator/native-project-hosts')return json(hosts);
 if(url.pathname==='/api/operator/planning-participants')return json({items:sharedSetup?participants:[]});
 if(url.pathname==='/api/operator/projects'){if(request.method==='POST'){const project={projectId:['created','standalone','shared'][projects.length],name:body.name,description:body.description,kind:'Implementation'};projects.push(project);return json(project)}return json({items:projects,nextOffset:null})}
 if(url.pathname==='/api/operator/local-directories'){const selected=url.searchParams.get('path');return json({path:selected,parent:null,items:selected?[]:['C:/fixture/standalone']})}
 if(/^\/api\/operator\/projects\/[^/]+$/.test(url.pathname))return json(projects.find(project=>project.projectId===url.pathname.split('/').at(-1)));
 if(url.pathname.endsWith('/working-folder')){const id=url.pathname.split('/').at(-2);if(request.method==='PUT'){if(failFolder){failFolder=false;return json({error:'Fixture folder is unavailable'},400)}folders.set(id,body.workspacePath)}return json({workspacePath:folders.get(id)||null})}
 if(/\/host-projects\/[^/]+\/chats$/.test(url.pathname)){if(request.method==='POST'){
   return json({workflow:'interactive-chat',sessionId:body.mode==='new'?'new-chat':'existing-chat'});
 }const unsupported=url.pathname.includes('/antigravity/');return json({host:unsupported?'antigravity':'codex',canStartNew:!unsupported,canOpenExisting:!unsupported,detail:unsupported?'Planning-only metadata; interactive Antigravity opening unsupported.':'Verified folder-scoped native metadata.',items:unsupported?[]:[{nativeId:first,title:'Evidence review',summary:'First source notes',provenance:'native metadata'},{nativeId:second,title:'Evidence review',summary:'Second source notes <img src=x>',provenance:'native metadata'}]})}
 if(/\/host-projects\/[^/]+$/.test(url.pathname)&&request.method==='POST'){
  if(failBinding){failBinding=false;return json({error:'Host binding temporarily unavailable'},503)}
  const host=url.pathname.split('/').at(-1),projectId=url.pathname.split('/').at(-3);
  const binding={bindingId:'binding-'+host,projectId,host,kind:body.mode,status:projectId==='shared'&&body.mode==='native'?'opened':'folder-bound',workspacePath:body.workspacePath,detail:'Project context configured.'};
  if(projectId==='shared'&&host==='codex')binding.defaultThreadId=first;
  if(projectId==='shared'&&host==='antigravity')binding.managedSessionId='startup-antigravity';
  bindings=bindings.filter(item=>item.projectId!==projectId||item.host!==host).concat(binding);
  return json(binding);
 }
 if(url.pathname.endsWith('/host-projects'))return json({items:bindings.filter(item=>item.projectId===url.pathname.split('/').at(-2))});
 if(url.pathname.includes('/shared/planning-connections/')&&request.method==='PUT')return json({enabled:body.enabled});
 if(url.pathname.endsWith('/shared/huddles')&&request.method==='POST'){
  if(!sharedThread)sharedThread={huddleId:'shared-thread',projectId:'shared',goal:body.goal,revision:1,state:'Planning',participants:body.agentIds.map(agentId=>({agentId})),requireManualApproval:body.requireManualApproval};
  if(loseThreadResponse){loseThreadResponse=false;return json({error:'Thread response lost'},503)}
  return json(sharedThread);
 }
 if(url.pathname.endsWith('/shared/huddles/shared-thread'))return json({huddle:sharedThread,events:[]});
 if(url.pathname.startsWith('/api/operator/sessions')){if(url.pathname.endsWith('/providers'))return json({items:[]});if(url.pathname.includes('/output'))return json({text:'',nextCursor:0,state:'Exited',hasMore:false,truncated:false});return json({sessionId:'existing-chat',name:'Fixture chat',providerName:'Fixture',state:'Exited',columns:100,rows:30,items:[]})}return json({items:[]});
});
(async()=>{await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));const origin='http://127.0.0.1:'+server.address().port,browser=await chromium.launch({executablePath:process.env.HUDDLE_BROWSER_PATH||'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});try{const page=await browser.newPage({viewport:{width:1440,height:900}}),errors=[];page.on('pageerror',error=>errors.push(error.message));await page.goto(origin);await page.locator('aside').getByRole('link',{name:'New project',exact:true}).click();await page.getByRole('heading',{name:'New project',exact:true}).waitFor();assert.equal(writes.length,0);await page.getByLabel('Project name',{exact:true}).fill('Evidence');await page.getByRole('checkbox',{name:'Codex',exact:true}).check();await page.getByRole('checkbox',{name:'Antigravity',exact:true}).check();assert(await page.getByLabel('Project context for Codex',{exact:true}).locator('option',{hasText:'Open folder in Codex'}).count());await page.getByLabel('Project folder (optional)',{exact:true}).fill('C:/fixture/evidence');await page.getByRole('button',{name:'Create project',exact:true}).click();await page.getByText('Project created. Save its folder to finish setup. Fixture folder is unavailable',{exact:true}).waitFor();assert.equal(writes.filter(item=>item.path.includes('/host-projects/')).length,0);await page.getByRole('button',{name:'Finish project setup',exact:true}).click();await page.getByText('The project already exists. Retry only the host setups that failed.',{exact:true}).waitFor();assert.equal(writes.filter(item=>item.path.endsWith('/host-projects/antigravity')).length,1);assert.equal(await page.getByLabel('Project name',{exact:true}).inputValue(),'Evidence');await page.getByRole('button',{name:'Retry Codex setup',exact:true}).click();await page.getByRole('heading',{name:'Evidence',exact:true}).waitFor();assert.equal(writes.filter(item=>item.path==='/api/operator/projects').length,1);assert.equal(writes.filter(item=>item.path.endsWith('/created/working-folder')).length,2);assert.equal(writes.filter(item=>item.path.endsWith('/chats')).length,0);
 await page.getByText('Agent chats',{exact:true}).click();
 await page.locator('.project-app[data-host=codex] > summary').click();const chats=page.getByLabel('Existing host chat',{exact:true});await chats.waitFor();assert.equal(await chats.locator('option').count(),3);await chats.selectOption(second);await page.getByText('Host summary: Second source notes <img src=x>',{exact:true}).waitFor();assert.equal(await page.locator('.native-chat-choice img').count(),0);await page.getByRole('button',{name:'Open selected Codex chat',exact:true}).click();await page.waitForURL('**/#sessions/existing-chat');assert.equal(writes.filter(item=>item.path.endsWith('/chats')).at(-1).body.nativeId,second);
 await page.goto(origin+'/#project/created');await page.getByText('Agent chats',{exact:true}).click();await page.locator('.project-app[data-host=antigravity] > summary').click();assert(await page.getByLabel('Antigravity project folder').isHidden());await page.getByText('Planning-only metadata; interactive Antigravity opening unsupported.',{exact:true}).waitFor();assert(await page.getByRole('button',{name:'Start new Antigravity chat',exact:true}).isHidden());assert(await page.getByRole('button',{name:'Open selected Antigravity chat',exact:true}).isHidden());await page.locator('aside').getByRole('link',{name:'New project',exact:true}).click();await page.getByLabel('Project name',{exact:true}).fill('Standalone');await page.getByRole('button',{name:'Browse local folders',exact:true}).click();await page.getByRole('button',{name:'C:/fixture/standalone',exact:true}).click();await page.getByRole('button',{name:'Use C:/fixture/standalone',exact:true}).click();const hostWrites=writes.filter(item=>item.path.includes('/host-projects/')).length;await page.getByRole('button',{name:'Create project',exact:true}).click();await page.getByRole('heading',{name:'Standalone',exact:true}).waitFor();await page.locator('.settings-value').filter({hasText:'C:/fixture/standalone'}).waitFor();assert.equal(writes.filter(item=>item.path.includes('/host-projects/')).length,hostWrites);assert.deepEqual(errors,[]);console.log('Passed real host project browser: New project folder browsing and persistence with or without hosts, folder and host retries without duplicates, duplicate-title summary selection drives exact interactive session, safe metadata and unsupported-host limits.');
 await page.getByText('Agent chats',{exact:true}).click();
 const codexApp=page.locator('.project-app[data-host=codex]'),gravityApp=page.locator('.project-app[data-host=antigravity]');
 await codexApp.locator(':scope > summary').click();await gravityApp.locator(':scope > summary').click();
 const gravityFolder=gravityApp.getByLabel('Antigravity project folder');
 await gravityFolder.fill('C:/fixture/standalone');
 await codexApp.getByRole('button',{name:'Link folder',exact:true}).click();
 await codexApp.getByRole('button',{name:'Start new Codex chat'}).waitFor();
 assert(await gravityFolder.isVisible());assert.equal(await gravityFolder.inputValue(),'C:/fixture/standalone');
 await gravityApp.getByRole('button',{name:'Link folder',exact:true}).click();
 await gravityApp.getByText('Planning-only metadata; interactive Antigravity opening unsupported.').waitFor();
 assert(await codexApp.getByRole('button',{name:'Start new Codex chat'}).isEnabled());
 assert.deepEqual(bindings.filter(b=>b.projectId==='standalone').map(b=>b.host).sort(),['antigravity','codex']);
 sharedSetup=true;
 await page.locator('aside').getByRole('link',{name:'New project',exact:true}).click();
 await page.getByLabel('Project name',{exact:true}).fill('Shared project');
 await page.getByLabel('Project folder (optional)',{exact:true}).fill('C:/fixture/shared');
 await page.getByRole('checkbox',{name:'Codex',exact:true}).check();
 await page.getByRole('checkbox',{name:'Antigravity',exact:true}).check();
 await page.getByLabel('Initial planning goal',{exact:true}).fill('Plan a joint evidence review');
 await page.getByRole('button',{name:'Create project and start planning',exact:true}).click();
 await page.getByText(/Retry to finish the shared planning thread/).waitFor();
 await page.getByRole('button',{name:'Finish project setup',exact:true}).click();
 await page.waitForURL('**/#project/shared/huddle/shared-thread');
 await page.getByRole('heading',{name:'Plan a joint evidence review',exact:true}).waitFor();
 assert.equal(await page.getByRole('link',{name:'Open Codex chat',exact:true}).getAttribute('href'),'codex://threads/'+first);
 await page.getByText('Antigravity default chat · Awaiting confirmation',{exact:true}).first().click();
 assert.equal(await page.getByRole('link',{name:'Open Antigravity CLI',exact:true}).getAttribute('href'),'#sessions/startup-antigravity');

 const antigravityUrl=new URL(await page.getByRole('link',{name:'Open in Antigravity Desktop',exact:true}).first().getAttribute('href'));
 assert.equal(antigravityUrl.protocol,'antigravity:');assert.equal(antigravityUrl.hostname,'open');
 assert.match(antigravityUrl.searchParams.get('prompt'),/^Huddle setup binding-antigravity\./);
 const checksBefore=writes.length;
 await page.getByRole('button',{name:'Check for default chat'}).click();
 await page.getByRole('status').filter({hasText:'Still waiting for the default chat in this project.'}).waitFor();
 assert.equal(writes.length,checksBefore);
 const sharedWrites=writes.filter(item=>item.path.includes('/shared/'));
 assert.deepEqual(sharedWrites.filter(item=>item.path.endsWith('/huddles')).map(item=>item.body),Array(2).fill(sharedWrites.at(-1).body));
 assert.equal(sharedThread.requireManualApproval,true);
 assert.deepEqual(sharedWrites.filter(item=>item.path.includes('/planning-connections/')).map(item=>item.path.split('/').at(-1)),['desktop-codex','carbon']);
 assert.deepEqual(sharedWrites.filter(item=>item.path.endsWith('/chats')).map(item=>item.path),[]);
 const pending={projectId:'shared',bindingId:'desktop-setup',host:'codex',kind:'desktop',status:'awaiting-chat',workspacePath:'C:/fixture/QA & design'};
 bindings=bindings.filter(b=>b.projectId!=='shared'||b.host!=='codex').concat(pending);
 await page.reload();
 const access=page.getByRole('link',{name:'Review folder in Codex',exact:true});
 await access.waitFor();
 const desktopUrl=new URL(await access.getAttribute('href'));
 assert.equal(desktopUrl.protocol,'codex:');
 assert.equal(desktopUrl.searchParams.get('path'),pending.workspacePath);
 assert.match(desktopUrl.searchParams.get('prompt'),/^Huddle setup desktop-setup\./);
 await page.getByText(pending.workspacePath,{exact:true}).first().waitFor();
 await page.route('**/host-projects/codex/default-thread',route=>route.fulfill({json:{...pending,status:'confirmed',defaultThreadId:first}}));
 await page.getByRole('button',{name:'Link default chat',exact:true}).click();
 await page.getByRole('link',{name:'Open Codex chat',exact:true}).waitFor();
 assert.equal(await access.count(),0);
 assert.deepEqual(errors,[]);
 console.log('Passed shared-project browser setup, folder permission handoff and durable native chat links.');
 }finally{await browser.close();await new Promise(resolve=>server.close(resolve))}})().catch(error=>{console.error(error);server.close();process.exitCode=1});
