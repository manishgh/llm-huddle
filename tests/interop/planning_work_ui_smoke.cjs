// Work-thread frontend regression. Disposable DOM/API fixture only.
const assert=require('node:assert/strict'),{scenario}=require('./dashboard_ui_smoke.cjs');
const nodes=result=>result.elements.get('view').descendants();
const summary={approvedBy:'owner',goal:'Approved goal',threadId:'work-plan-2',revision:2,approvedAtUtc:'2026-11-23T12:00:00Z',progressCount:0,active:true};
const huddle={title:'Plan the publishing milestone',huddleId:'plan',projectId:'one',goal:'Approved goal',revision:2,state:'Approved',allRolesProposed:true,allAccepted:true,workAuthorized:true,participants:[{agentId:'codex',role:'Current changed role',contribution:'Current plan text',acceptedRevision:2}]};
const fixture={participantCatalog:{items:[{agentId:'codex',displayName:'Codex'},{agentId:'carbon',displayName:'Carbon'}]},planning:{huddle,events:[],workThreads:[summary]},huddles:[huddle],destinations:[{agentId:'carbon',dispatchedRevision:2,status:'failed',detail:'User cancelled after receiving the handoff.'},{agentId:'codex',dispatchedRevision:1,status:'completed',detail:'Wrong historical receipt must not appear'}],work:{...summary,huddleId:'plan',projectId:'one',currentRevision:2,goal:'Approved goal',state:'Approved',workAuthorized:true,participants:[{agentId:'codex',role:'Approved author',contribution:'Immutable approved assignment'},{agentId:'carbon',role:'Approved reviewer',contribution:'Check the actual work.'}],events:[{sequence:1,kind:'work.approved',actorKind:'Owner',actorId:'owner',createdAtUtc:summary.approvedAtUtc}]}};
(async()=>{
 const has=(root,text)=>root.descendants().some(n=>n.textContent===text);
 const opened=page=>nodes(page).find(n=>n.className==='thread-work-record');
 const project=await scenario('#project/one',true,fixture);
 assert(!nodes(project).some(n=>n.textContent==='Open work thread'));
 const planning=await scenario('#project/one/huddle/plan',true,fixture);
 const record=opened(planning),log=record.parentElement.parentElement;
 assert.equal(log.children[0].textContent,'Approval history');
 assert(!log.open&&!record.open);
 assert.match(record.children[0].textContent,/^Approved by owner · .+ · 0 progress updates$/);
 assert(!record.children[0].textContent.includes(huddle.title));
 
 assert(!planning.calls.some(c=>c.url.endsWith('/work/2')));
 log.open=true;await log.ontoggle();
 assert(!planning.calls.some(c=>c.url.endsWith('/work/2')));
 record.open=true;await record.ontoggle();
 assert(has(record,'Approved author · Immutable approved assignment'));
 assert(!has(record,'Current plan text'));
 assert(!has(record,'Jump to first update'));
 assert(has(record,'Carbon · Native destination: failed · User cancelled after receiving the handoff.'));
 assert(!record.descendants().some(n=>n.textContent.includes('Wrong historical receipt')));
 fixture.work.events.push({sequence:2,kind:'work.progress',actorKind:'Agent',actorId:'codex',message:'First actual update <script>literal</script>',createdAtUtc:'2026-11-23T12:05:00Z'});
 fixture.deliveries=[{agentId:'carbon',revision:2,status:'completed'},{agentId:'codex',revision:1,status:'failed'}];
 await record.refreshRecord();
 assert(!has(record,'First actual update <script>literal</script>'));
 assert(has(record,'Jump to first update'));
 assert(has(record,'Carbon · Native delivery: completed'));
 assert(!has(record,'Codex · Native delivery: failed'));
 
 const before=planning.calls.length;
 log.open=false;await record.refreshRecord();
 assert.equal(planning.calls.length,before);
 const bookmarked=await scenario('#project/one/huddle/plan/work/2',true,fixture);
 assert(opened(bookmarked).open&&opened(bookmarked).parentElement.parentElement.open);
 assert(has(opened(bookmarked),'Approved reviewer · Check the actual work.'));
 assert(!bookmarked.calls.some(c=>c.options.method==='POST'));
 console.log('Passed inline approval history, lazy reads, approved assignments, scoped progress and receipts, and bookmarked records.');
})().catch(error=>{console.error(error);process.exitCode=1});
