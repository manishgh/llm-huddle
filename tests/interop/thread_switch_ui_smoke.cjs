// Isolated DOM/control-flow smoke test for switching threads and projects. No browser, process launch, model call or real credentials.
const assert=require('node:assert/strict');
const {threadPage}=require('./thread_page.cjs');
(async()=>{
 const {context,document,view,find,text,run,go,settle}=await threadPage();

 const thread=(projectId,huddleId,name,more={})=>({projectId,huddleId,name,kind:'chat',state:'Open',agentIds:['codex'],questions:[],lastEventSequence:1,updatedAtUtc:'1',...more});
 const threads=[thread('p','general','General',{isDefault:true}),thread('p','second','Second'),thread('q','other','General',{isDefault:true})],held=[];let hold=false;
 context.fetch=async url=>{
  const route=url.replace('/api/operator','');let body={items:[]};
  if(route==='/studio')body={projects:[{projectId:'p',name:'Shop'},{projectId:'q',name:'Bakery'},{projectId:'r',name:'Library'}],plugins:[],threads};
  if(route==='/trash')body={items:[{projectId:'q',threadId:null,title:'Bakery',deletedAt:'2026-12-23T00:00:00Z'}]};
  const room=/^\/projects\/(\w+)\/huddles\/(\w+)$/.exec(route);
  if(room){
   if(hold)await new Promise(resolve=>held.push(resolve));
   body={huddle:{projectId:room[1],huddleId:room[2],kind:'chat',title:'Room '+room[2],state:'Open',revision:1,lastEventSequence:1,isDefault:true,participants:[{agentId:'codex'}]},
    events:[{eventId:'e-'+room[2],sequence:1,kind:'huddle.message',actorId:'codex',actorKind:'Agent',message:'Hello from '+room[2],revision:1,createdAtUtc:'2026-12-23T00:00:00Z'}],budget:{limitUsd:0,calls:0,attempts:[]},blackboard:[],planningRoutes:[]};
  }
  return{ok:true,status:200,json:async()=>JSON.parse(JSON.stringify(body))}};
 await go('#studio/p');
 const page=view.children[0],pane=find(page,'.bodypane')[0],rail=find(page,'.selection')[0],title=find(page,'h1')[0];
 assert.equal(context.location.hash,'#project/p/huddle/general','A project opens in its General thread');
 assert(text(pane).includes('Hello from general'));
 const same=()=>{const now=view.children[0];assert.equal(now,page,'The page itself stays');assert.equal(find(now,'.selection')[0],rail,'The sidebar stays')};

 // Choosing the open project again changes nothing on the page.
 const message=pane.children.at(-1);find(page,'textarea')[0].value='half a sentence';
 await go('#studio/p');same();assert.equal(pane.children.at(-1),message,'The messages are not drawn again');
 assert.equal(find(page,'textarea')[0].value,'half a sentence','A started message is kept');assert.equal(context.location.hash,'#project/p/huddle/general');

 // Another project replaces only the content.
 await go('#studio/q');same();
 assert.equal(context.location.hash,'#project/q/huddle/other');assert(text(pane).includes('Hello from other'));assert(!text(pane).includes('Hello from general'));
 assert.equal(title.textContent,'Room other');assert.equal(find(page,'textarea')[0].value,'');

 // A slow answer for a thread that was left never replaces the open one.
 hold=true;await go('#project/p/huddle/second');hold=false;same();
 await go('#project/p/huddle/general');assert(text(pane).includes('Hello from general'));
 held.forEach(resolve=>resolve());await settle();
 assert(text(pane).includes('Hello from general')&&!text(pane).includes('Hello from second'));assert.equal(title.textContent,'Room general');
 // A project without threads shows General as well, and choosing it twice keeps the page.
 const rows=()=>find(page,'.thread').map(a=>[a.children[1].textContent,a.getAttribute?.('aria-current')??a['aria-current']]);
 await go('#studio/r');same();assert.equal(title.textContent,'General');assert.equal(rows().length,1);assert.equal(rows()[0][0],'General');
 const start=pane.children.at(-1);await go('#studio/r/general');same();assert.equal(pane.children.at(-1),start,'The question page is not drawn again');
 await go('#studio/p/general');assert.equal(context.location.hash,'#project/p/huddle/general');
 // Moving to Trash takes a second click on the page itself, not a browser dialog.
 const moved=[],plain=context.fetch;context.fetch=async(url,options={})=>{if(options.method==='POST')moved.push(url);return plain(url,options)};
 const trash=run("trashButton('q',null,'Bakery')");await trash.onclick();assert.equal(moved.length,0);assert.equal(trash.textContent,'Click again to move to Trash');
 trash.onblur();assert.equal(trash.textContent,'Move project to Trash');await trash.onclick();assert.equal(moved.length,0,'Leaving the button cancels');
 await trash.onclick();await settle();assert.deepEqual(moved,['/api/operator/trash/move/q']);
 assert.equal(document.getElementById('notice').textContent,'','Moving to Trash reports no error');
 // So does deleting for good, which only the Trash page offers.
 await go('#trash');const remove=view.descendants().find(el=>el.textContent==='Delete forever');moved.length=0;
 await remove.onclick();assert.equal(moved.length,0);assert.equal(remove.textContent,'Click again. This cannot be undone.');
 await remove.onclick();await settle();assert.deepEqual(moved,['/api/operator/trash/delete/q']);
 run('workspaceProjectItems=[]');await go('');assert.equal(context.location.hash,'#new-project','Without a project the bare address asks for the first one');
 run("workspaceProjectItems=[{projectId:'p',name:'Shop'}]");await go('');assert.equal(context.location.hash,'#home','The bare address opens no project by itself');
 run('studioEnabled=false');await go('#trash');assert(!view.descendants().some(el=>el.textContent==='Delete forever'),'A server without the studio cannot delete');
 console.log('Passed switching: the page and sidebar stay, drafts survive a repeated click, late answers are ignored, Trash and deleting take two clicks.');
})().catch(error=>{console.error(error);process.exit(1)});
