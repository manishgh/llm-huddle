// Isolated DOM/control-flow smoke test for plans inside a thread and the approval control. No browser, process launch, model call or real credentials.
const assert=require('node:assert/strict');
const {threadPage}=require('./thread_page.cjs');
(async()=>{
 const {context,view,find,text,run,go,settle}=await threadPage();
 const at='2026-12-23T00:00:00Z',agents=['codex','claude'].map(agentId=>({agentId}));
 const chat={projectId:'p',huddleId:'general',kind:'chat',title:'General',state:'Open',revision:1,isDefault:true,participants:agents};
 let plans=[],events=[{eventId:'e1',sequence:1,kind:'owner.message',actorId:'me',actorKind:'Owner',message:'Hello',revision:1,createdAtUtc:at}],mode={approval:'ask',allowEdits:false,folder:'C:/shop',agentIds:['codex','claude'],since:null},fail=null;
 const sent=[];
 const plan=(more,work={})=>({huddle:{projectId:'p',huddleId:'plan',parentId:'general',goal:'Add a test',state:'Planning',revision:2,allAccepted:false,createdAtUtc:at,participants:agents.map(a=>({...a,role:'Role of '+a.agentId,contribution:'Part of '+a.agentId})),...more},
  events:[{eventId:'x',sequence:3,kind:'planning.discussion',actorId:'codex',actorKind:'Agent',message:'I take the test',revision:1,createdAtUtc:at}],
  work:agents.map(a=>({agentId:a.agentId,status:'project-default',detail:'',workspacePath:'C:/shop',allowWorkspaceEdits:mode.allowEdits,started:false,...work})),notConnected:[]});
 context.fetch=async(url,options={})=>{
  const route=url.replace('/api/operator','');let body={items:[]};
  if(options.method&&options.method!=='GET'){
   sent.push([options.method,route,JSON.parse(options.body)]);
   if(fail){const error=fail;fail=null;return {ok:false,status:409,json:async()=>({error}),text:async()=>JSON.stringify({error})}}
   if(route.endsWith('/work-mode'))mode={...mode,...JSON.parse(options.body),since:at};
  }
  const waits=plans.some(p=>p.huddle.allAccepted&&p.huddle.state==='Planning'),row={projectId:'p',questions:[],agentIds:['codex','claude'],lastEventSequence:sent.length,updatedAtUtc:String(sent.length)};
  if(route==='/studio')body={projects:[{projectId:'p',name:'Shop'}],plugins:[],threads:[{...row,huddleId:'general',name:'General',kind:'chat',state:'Open',isDefault:true,needsApproval:waits,plan:plans[0]&&{huddleId:'plan',state:plans[0].huddle.state}}],
   plans:plans.map(p=>({...row,huddleId:'plan',parentId:'general',name:'Add a test',kind:'work',state:p.huddle.state,revision:2,needsApproval:waits}))};
  if(route==='/projects/p/work-mode')body=mode;
  if(route==='/projects/p/huddles/general')body={huddle:chat,events,plans,budget:{limitUsd:0,calls:0,attempts:[]},blackboard:[],planningRoutes:[]};
  if(route==='/projects/p/huddles/plan')body={huddle:plans[0].huddle,events:plans[0].events,plans:[],budget:{limitUsd:0,calls:0,attempts:[]},blackboard:[],planningRoutes:[]};
  return {ok:true,status:200,json:async()=>JSON.parse(JSON.stringify(body))};
 };
 await go('#studio/p');
 const page=view.children[0],pane=find(page,'.bodypane')[0],control=find(page,'.workmode')[0],face=find(control,'.mode')[0],panel=find(control,'.modepanel')[0],make=find(page,'.makeplan')[0],input=find(page,'textarea')[0];
 const button=(root,title)=>root.descendants().find(el=>el.tagName==='button'&&el.textContent===title),press=async(root,title)=>{const b=button(root,title);assert(b,'Button '+title);await b.onclick();await settle()};

 // The approval choice is in the header as soon as a project is open.
 assert.equal(control.hidden,false);assert(text(face).includes('Asks before work · Read only'));assert.equal(panel.hidden,true);
 face.onclick();assert.equal(panel.hidden,false);
 const [ask,auto,edits]=find(panel,'input'),choose=(input,others=[])=>{input.checked=true;others.forEach(o=>o.checked=false);input.onchange()};
 assert(ask.checked&&!auto.checked&&!edits.checked);assert.equal(find(panel,'.primary')[0].disabled,true,'Nothing to save yet');
 choose(auto,[ask]);choose(edits);assert(text(panel).includes('without asking you first'));assert.equal(sent.length,0,'Choosing alone changes nothing');
 await panel.onsubmit({preventDefault(){}});await settle();
 assert.deepEqual([sent[0][1],sent[0][2].approval,sent[0][2].allowEdits],['/projects/p/work-mode','auto',true]);
 assert(text(face).includes('Approves automatically · Can edit files'));assert.equal(panel.hidden,true);
 mode={approval:'ask',allowEdits:false,folder:'C:/shop',agentIds:[],since:null};sent.length=0;

 // "Make a plan" uses the text of the message field, or the conversation when it is empty.
 assert.equal(make.hidden,false);assert.equal(make.disabled,false);
 input.value='Add a test';input.oninput();plans=[plan({})];
 events=[...events,{eventId:'e2',sequence:2,kind:'plan.started',actorId:'me',actorKind:'Owner',message:'Add a test',revision:1,dataJson:JSON.stringify({planId:'plan'}),createdAtUtc:at}];
 await make.onclick();await settle();
 assert.deepEqual([sent[0][1],sent[0][2].goal,sent[0][2].agentIds],['/projects/p/chats/general/plans','Add a test',null]);assert.equal(input.value,'');
 assert(text(pane).includes('Agents are planning')&&text(pane).includes('I take the test'));assert(!button(pane,'Approve'),'Nothing to approve before the agents agree');
 assert.equal(make.disabled,true,'One open plan at a time');

 // The agreed plan is approved, or sent back, on its card.
 plans=[plan({allAccepted:true})];await run('studioOpen("p","general")');await settle();
 assert(text(pane).includes('Waiting for your approval')&&text(pane).includes('Part of claude'));assert(text(find(page,'.questions')[0]).includes('Approve the plan?'));
 assert(text(find(page,'.selection')[0]).includes('Waiting for you'));
 const card=find(pane,'.plancard')[0];sent.length=0;
 await press(card,'Request changes');const note=find(card,'textarea')[0];note.value='Smaller steps';
 fail='The plan changed.';await press(card,'Send to the agents');assert(text(card).includes('The plan changed.'));assert.equal(note.value,'Smaller steps','A failed request keeps the text');
 await press(card,'Send to the agents');
 assert.deepEqual([sent[1][1],sent[1][2].decision,sent[1][2].reason,sent[1][2].expectedRevision],['/projects/p/huddles/plan/decision','RequestChanges','Smaller steps',2]);
 const allow=card.descendants().find(el=>el.tagName==='input');allow.checked=true;allow.onchange();sent.length=0;
 plans=[plan({state:'Approved',allAccepted:true},{status:'dispatching',started:true})];
 await press(card,'Approve');
 assert.deepEqual([sent[0][1],sent[0][2].allowEdits,sent[0][2].expectedRevision],['/projects/p/chats/general/plans/plan/approve',true,2]);
 assert(text(pane).includes('Working…'));assert.equal(find(pane,'.plancard')[0],card,'The card stays the same element');

 // The full view of a plan leads back to its thread.
 await go('#project/p/huddle/plan');
 assert(text(pane).includes('Back to the thread'));assert.equal(make.hidden,true);assert.equal(context.location.hash,'#project/p/huddle/plan');
 console.log('Passed plans: approval control in the header, make, change, approve and follow a plan inside its thread.');
})().catch(error=>{console.error(error);process.exit(1)});
