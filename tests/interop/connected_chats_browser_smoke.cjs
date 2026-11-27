// Real isolated headless browser + disposable in-memory HTTP fixture. Never contacts the live Huddle node.
// Requires playwright-core and an installed Chromium browser. Set HUDDLE_PLAYWRIGHT_PATH / HUDDLE_BROWSER_PATH if needed.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require(process.env.HUDDLE_PLAYWRIGHT_PATH||'playwright-core');
const root=path.resolve(__dirname,'../..'),assets=path.join(root,'src/LlmHuddle.Cli/Server/DashboardAssets');
const html=fs.readFileSync(path.join(root,'src/LlmHuddle.Cli/Server/CollaborationDashboard.cs'),'utf8').match(/private const string Html = """\r?\n([\s\S]*?)\r?\n""";/)[1];
const projects=Array.from({length:65},(_,n)=>({projectId:'p'+n,name:'Project '+n,description:'Disposable project '+n,kind:'Implementation'}));
let chats=Array.from({length:15},(_,n)=>({chatId:'chat-'+(n+1),agentId:n%2?'codex':'carbon',host:n>11?'Codex':n%2?'Codex':'Gemini',title:n>11?'Same title':'Chat '+(n+1),projectHint:n===13?'Project 64':'Other project '+n,lastActiveUtc:'2026-11-23T09:'+String(n).padStart(2,'0')+':00Z'}));
let connections=[],messages=[],posts=[];
const json=(response,body,status=200)=>{response.writeHead(status,{'Content-Type':'application/json','Cache-Control':'no-store'});response.end(JSON.stringify(body))};
const server=http.createServer(async(request,response)=>{
 const url=new URL(request.url,'http://fixture');let body='';for await(const chunk of request)body+=chunk;
 if(request.method==='POST')posts.push({path:url.pathname,body:JSON.parse(body||'{}')});
 if(url.pathname==='/'){response.writeHead(200,{'Content-Type':'text/html'});response.end(html);return}
 if(url.pathname==='/favicon.ico'){response.writeHead(204);response.end();return}
 if(url.pathname.startsWith('/assets/')){const name=path.basename(url.pathname),file=path.join(assets,name);if(fs.existsSync(file)){response.writeHead(200,{'Content-Type':name.endsWith('.css')?'text/css':'application/javascript'});fs.createReadStream(file).pipe(response);return}}
 if(url.pathname==='/api/dashboard/status')return json(response,{authenticated:true});
 if(url.pathname==='/api/operator/status')return json(response,{operatorUserId:'fixture-owner'});
 if(url.pathname==='/api/operator/projects'){const offset=Number(url.searchParams.get('offset')||0),limit=Number(url.searchParams.get('limit')||30);return json(response,{items:projects.slice(offset,offset+limit),nextOffset:offset+limit<projects.length?offset+limit:null})}
 if(/^\/api\/operator\/projects\/p\d+$/.test(url.pathname))return json(response,projects.find(project=>project.projectId===url.pathname.split('/').at(-1)));
 if(url.pathname==='/api/operator/connected-chats')return json(response,{items:chats});
 if(url.pathname.endsWith('/chat-connections')&&request.method==='POST'){const connection={connectionId:'fixture-link',projectId:'p64',...JSON.parse(body),revokedAtUtc:null};connections=[connection];return json(response,connection)}
 if(url.pathname.endsWith('/revoke')){connections[0].revokedAtUtc='2026-11-23T10:00:00Z';return json(response,connections[0])}
 if(url.pathname.endsWith('/chat-connections'))return json(response,{items:connections});
 if(url.pathname.endsWith('/messages'))return json(response,{items:messages});
 if(url.pathname.startsWith('/api/operator/'))return json(response,{items:[]});
 json(response,{error:'Fixture route not found'},404);
});
(async()=>{
 await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));const origin='http://127.0.0.1:'+server.address().port;
 const executable=process.env.HUDDLE_BROWSER_PATH||['C:/Program Files/Google/Chrome/Application/chrome.exe','/usr/bin/chromium','/usr/bin/chromium-browser','/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'].find(file=>fs.existsSync(file));
 const browser=await chromium.launch({headless:true,executablePath:executable,args:['--disable-background-networking','--no-first-run']});
 try{
  const context=await browser.newContext({viewport:{width:1920,height:1080}}),page=await context.newPage(),errors=[];
  page.on('pageerror',error=>errors.push(error.message));await page.route('**/*',route=>route.request().url().startsWith(origin)?route.continue():route.abort());
  await page.goto(origin+'/#project/p64/connect-chats');await page.getByRole('heading',{name:'Connect chats',exact:true}).waitFor();
  assert.equal(await page.getByRole('link',{name:'Home',exact:true}).count(),1);
  const sidebar=await page.locator('aside').evaluate(element=>({height:element.clientHeight,scrollHeight:element.scrollHeight,overflow:getComputedStyle(element).overflowY}));
  assert(sidebar.height<=1014&&sidebar.scrollHeight>sidebar.height&&sidebar.overflow==='auto','Desktop sidebar must scroll independently');
  await page.locator('#skip').focus();await page.locator('#skip').click();assert.equal(await page.evaluate(()=>document.activeElement.id),'main');assert.equal(new URL(page.url()).hash,'#project/p64/connect-chats');
  assert((await page.locator('.section-top').innerText()).includes('Project 64'));
  await page.locator('.connected-chat-form select').first().waitFor();
  assert.equal(await page.locator('.connected-chat-form select').first().locator('option').count(),16);
  assert.equal(await page.evaluate(()=>connectedProjectName('p1')),'Project 1','Live DOM href normalization must not lose linked project names');
  assert(!(await page.locator('#projects').innerText()).includes('Project 64'),'Deep-link fixture must lie beyond sidebar page one');
  await page.getByLabel('First chat',{exact:true}).selectOption('chat-14');await page.getByLabel('Second chat',{exact:true}).selectOption('chat-15');
  assert((await page.getByLabel('First chat',{exact:true}).locator('option:checked').innerText()).includes('ID chat-14'));
  assert((await page.locator('.connected-chat-source').first().innerText()).includes('Project 64'));
  assert((await page.locator('.connected-chat-source').last().innerText()).includes('Other project 14'));
  await page.getByLabel('First chat’s role').fill('Author');await page.getByLabel('Second chat’s role').fill('Reviewer');await page.getByLabel('Assignment for this project').fill('Inspect <script>literal text</script> in this project only.');
  await page.getByRole('button',{name:'Review connection',exact:true}).click();
  await page.getByRole('heading',{name:'Confirm connection for Project 64'}).waitFor();assert.equal(posts.length,0);
  const confirm=page.getByRole('button',{name:'Confirm & connect these chats',exact:true});assert(await confirm.isDisabled());
  const output=process.env.HUDDLE_UI_ARTIFACTS;if(output){fs.mkdirSync(output,{recursive:true});await page.screenshot({path:path.join(output,'connect-chats-review.png'),fullPage:true})}
  await page.getByLabel('I authorize only these two chats for this project and assignment.').check();await confirm.click();await page.getByRole('heading',{name:'Connected chat transcript'}).waitFor();
  assert.equal(posts.length,1);assert.equal(posts[0].body.leftChatId,'chat-14');assert.equal(posts[0].body.rightChatId,'chat-15');
  assert((await page.locator('.empty').last().innerText()).includes('No messages have been shared'));
  messages=[{chatId:'chat-15',agentId:'codex',message:'<img src=x onerror=alert(1)>',createdAtUtc:'2026-11-23T10:00:00Z',sequence:1}];await page.getByRole('button',{name:'Refresh',exact:true}).click();await page.locator('.timeline p').filter({hasText:'<img src=x onerror=alert(1)>'}).waitFor();assert.equal(await page.locator('.timeline img').count(),0);
  await page.getByText('Manage connection',{exact:true}).click();await page.getByLabel('Revoke only this project’s connection between these two chats.').check();await page.getByRole('button',{name:'Revoke this chat connection',exact:true}).click();await page.getByText('This connection is revoked. Its recorded shared transcript remains available.',{exact:true}).waitFor();assert.equal(posts.length,2);
  await page.goto(origin+'/#connect-chats');await page.getByRole('heading',{name:'Connect chats',exact:true}).waitFor();await page.getByRole('button',{name:'More projects',exact:true}).last().click();await page.getByRole('link',{name:/Project 59/}).waitFor();await page.getByRole('button',{name:'More projects',exact:true}).last().click();await page.getByRole('link',{name:/Project 64/}).waitFor();
  chats=[];await page.goto(origin+'/#project/p64/connect-chats');await page.getByText('No registered chats are available yet.',{exact:false}).waitFor();assert.equal(posts.length,2);
  assert.deepEqual(errors,[]);await context.close();console.log('Passed real headless desktop walkthrough: 15 chats, duplicate titles, other-project hints, deep project name, 65-project pagination, explicit confirm/revoke, safe transcript and empty states. Mock API only; no active workspace mutated.');
 }finally{await browser.close();await new Promise(resolve=>server.close(resolve))}
})().catch(error=>{console.error(error);server.close();process.exitCode=1});
