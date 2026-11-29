// Real desktop sidebar + distinct transcript fixture. No live node data or writes.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require(process.env.HUDDLE_PLAYWRIGHT_PATH||'playwright-core');
const root=path.resolve(__dirname,'../..'),assets=path.join(root,'src/LlmHuddle.Cli/Server/DashboardAssets'),html=fs.readFileSync(path.join(root,'src/LlmHuddle.Cli/Server/CollaborationDashboard.cs'),'utf8').match(/private const string Html = """\r?\n([\s\S]*?)\r?\n""";/)[1];
const id='12345678123442348234123456789abc',project={projectId:id,name:'News',kind:'Implementation'},other={projectId:'second-project',name:'Influence',kind:'Implementation'};let writes=0;
const server=http.createServer((request,response)=>{if(request.method!=='GET')writes++;const url=new URL(request.url,'http://fixture'),json=body=>{response.writeHead(200,{'Content-Type':'application/json'});response.end(JSON.stringify(body))};
 if(url.pathname==='/'){response.writeHead(200,{'Content-Type':'text/html'});return response.end(html)}
 if(url.pathname.startsWith('/assets/')){const file=path.join(assets,path.basename(url.pathname));if(fs.existsSync(file)){response.writeHead(200,{'Content-Type':file.endsWith('.css')?'text/css':'application/javascript'});return fs.createReadStream(file).pipe(response)}}
 if(url.pathname==='/api/dashboard/status')return json({authenticated:true});if(url.pathname==='/api/operator/status')return json({operatorUserId:'fixture'});
 if(url.pathname==='/api/operator/projects')return json({items:[project,other],nextOffset:null});if(url.pathname==='/api/operator/projects/'+id)return json(project);
 if(url.pathname.endsWith('/huddles'))return json({items:[{huddleId:'planning',goal:'News project planning request. Ask everyone to identify who should check the calendar before approving the plan.',revision:1,state:'Planning',participants:[]}]});if(url.pathname.endsWith('/huddles/planning'))return json({workThreads:[]});return json({items:[]});
});
(async()=>{await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));const browser=await chromium.launch({executablePath:process.env.HUDDLE_BROWSER_PATH||'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});try{const page=await browser.newPage({viewport:{width:1280,height:720}}),errors=[];page.on('pageerror',e=>errors.push(e.message));await page.goto('http://127.0.0.1:'+server.address().port);await page.getByRole('heading',{name:'Workspace overview',exact:true}).waitFor();
 const sidebar=page.getByRole('complementary',{name:'Workspace navigation'});for(const label of ['Home','CLI sessions · WIP'])assert.equal(await sidebar.getByRole('link',{name:label,exact:true}).count(),1);assert.equal(await sidebar.getByRole('link',{name:'Approvals',exact:true}).count(),0);assert.equal(await sidebar.getByRole('link',{name:'New thread',exact:true}).count(),0);assert.equal(await sidebar.locator('.nav-link small').count(),0);assert.equal(await sidebar.locator('#chats').count(),0);
 for(const width of [1024,1440]){
  await page.setViewportSize({width,height:820});
  const group=sidebar.getByRole('region',{name:'Projects',exact:true});
  const title=group.getByRole('heading',{name:'Projects',exact:true});
  const projectName=group.locator('#projects a strong').first();
  const typography=locator=>locator.evaluate(element=>({size:parseFloat(getComputedStyle(element).fontSize),weight:Number(getComputedStyle(element).fontWeight),wrap:getComputedStyle(element).whiteSpace}));
  const parent=await typography(title),child=await typography(projectName);
  assert(parent.size>child.size&&parent.weight>child.weight);
  assert.equal(child.wrap,'normal');
  assert(await group.getByRole('link',{name:'New project',exact:true}).isVisible());
  assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
 }
 const disclosure=sidebar.locator('.project-disclosure').first();await disclosure.focus();await page.keyboard.press('Enter');assert.equal(await disclosure.getAttribute('aria-expanded'),'true');assert.equal(await sidebar.getByRole('button',{name:'Expand threads for Influence',exact:true}).getAttribute('aria-expanded'),'false');await sidebar.getByRole('link',{name:'New thread in News',exact:true}).waitFor();await sidebar.getByRole('link',{name:'News project planning request.',exact:true}).waitFor();const start=sidebar.getByRole('link',{name:'New thread in News',exact:true});assert.equal(await start.getAttribute('href'),'#project/'+id+'/start-huddle');await sidebar.getByRole('button',{name:'Expand threads for Influence',exact:true}).click();assert.equal(await sidebar.getByRole('button',{name:'Collapse threads for News',exact:true}).getAttribute('aria-expanded'),'true');await sidebar.locator('#projects .project-nav-head a').first().click();await page.getByRole('heading',{name:'News project planning request.',exact:true}).waitFor();assert.equal(await sidebar.locator('[aria-current=page]').count(),1);
 await page.goto('http://127.0.0.1:'+server.address().port+'/#workspace/first-huddle');await page.waitForURL('**/#home');await page.getByRole('heading',{name:'Workspace overview',exact:true}).waitFor();assert.equal(writes,0);assert.deepEqual(errors,[]);console.log('Verified project navigation hierarchy and legacy bookmark redirect.');
 }finally{await browser.close();await new Promise(resolve=>server.close(resolve))}})().catch(e=>{console.error(e);server.close();process.exitCode=1});
