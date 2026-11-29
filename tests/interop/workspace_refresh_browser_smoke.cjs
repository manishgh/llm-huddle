// Real desktop browser against disposable in-memory data. No live node or host actions.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require(process.env.HUDDLE_PLAYWRIGHT_PATH||'playwright-core');
const root=path.resolve(__dirname,'../..'),assets=path.join(root,'src/LlmHuddle.Cli/Server/DashboardAssets');
const html=fs.readFileSync(path.join(root,'src/LlmHuddle.Cli/Server/CollaborationDashboard.cs'),'utf8').match(/private const string Html = """\r?\n([\s\S]*?)\r?\n""";/)[1];
const projects=Array.from({length:65},(_,n)=>({projectId:'p'+n,name:'Project '+n,kind:'Implementation'}));let huddles=[],writes=0;
const server=http.createServer((request,response)=>{
 const url=new URL(request.url,'http://fixture');if(request.method!=='GET')writes++;
 const json=body=>{response.writeHead(200,{'Content-Type':'application/json','Cache-Control':'no-store'});response.end(JSON.stringify(body))};
 if(url.pathname==='/'){response.writeHead(200,{'Content-Type':'text/html'});return response.end(html)}
 if(url.pathname.startsWith('/assets/')){const file=path.join(assets,path.basename(url.pathname));if(fs.existsSync(file)){response.writeHead(200,{'Content-Type':file.endsWith('.css')?'text/css':'application/javascript'});return fs.createReadStream(file).pipe(response)}}
 if(url.pathname==='/api/dashboard/status')return json({authenticated:true});
 if(url.pathname==='/api/operator/status')return json({operatorUserId:'fixture'});
 if(url.pathname==='/api/operator/projects'){const offset=Number(url.searchParams.get('offset')||0),limit=Number(url.searchParams.get('limit')||30);return json({items:projects.slice(offset,offset+limit),nextOffset:offset+limit<projects.length?offset+limit:null})}
 if(/^\/api\/operator\/projects\/[^/]+$/.test(url.pathname))return json(projects.find(p=>p.projectId===url.pathname.split('/').at(-1)));
 if(url.pathname.endsWith('/huddles'))return json({items:huddles});
 if(url.pathname.includes('/huddles/'))return json({huddle:huddles[0],events:[],workThreads:[]});
 return json({items:[]});
});
(async()=>{await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));const browser=await chromium.launch({executablePath:process.env.HUDDLE_BROWSER_PATH||'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});
 try{const page=await browser.newPage({viewport:{width:1440,height:1000}}),errors=[];page.on('pageerror',error=>errors.push(error.message));await page.goto('http://127.0.0.1:'+server.address().port);await page.getByRole('heading',{name:'Workspace overview',exact:true}).waitFor();
 await page.locator('#more-projects').click();await page.locator('#projects .project-nav-head a').filter({hasText:'Project 59'}).waitFor();const focused=page.locator('#projects .project-nav-head a').filter({hasText:'Project 20'});await focused.focus();
 projects.unshift({projectId:'news',name:'News',kind:'Implementation'});await page.locator('#projects .project-nav-head a').filter({hasText:'News'}).waitFor({timeout:12000});assert(await focused.evaluate(element=>element===document.activeElement));assert.equal(await page.locator('#projects .project-nav-head a').count(),60);assert(await page.locator('.project-tile').filter({hasText:'News'}).isVisible());
 await page.goto('http://127.0.0.1:'+server.address().port+'/#project/p0');await page.getByText('No threads yet.',{exact:false}).waitFor();huddles=[{huddleId:'remote',goal:'New remote planning request',revision:1,state:'Planning',participants:[]}];await page.getByRole('heading',{name:'New remote planning request',exact:true}).waitFor({timeout:12000});assert(page.url().endsWith('#project/p0'));assert(await page.getByText('Invitations awaiting your decision',{exact:true}).isHidden());assert(await page.getByText('Invitation history',{exact:true}).isHidden());
 assert.equal(writes,0);assert.deepEqual(errors,[]);console.log('Passed real browser workspace refresh: remote project + overview, 60-row pagination, retained keyboard focus, remote huddle on open project, no writes or page errors.');
 }finally{await browser.close();await new Promise(resolve=>server.close(resolve))}
})().catch(error=>{console.error(error);server.close();process.exitCode=1});
