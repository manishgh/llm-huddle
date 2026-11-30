// Scoped decision-rail regression. Real handlers, disposable DOM/API fixture, no native host calls.
const assert=require('node:assert/strict'),{scenario}=require('./dashboard_ui_smoke.cjs');
const all=result=>result.elements.get('view').descendants();
const rail=result=>all(result).find(n=>n.className==='planning-decision-rail');
const inside=result=>rail(result).descendants();
const posts=result=>result.calls.filter(c=>c.options.method==='POST'&&c.url.endsWith('/decision'));
const snapshot=()=>({huddle:{huddleId:'plan',projectId:'one',goal:'Review the evidence',revision:2,state:'Planning',allRolesProposed:true,allAccepted:false,workAuthorized:false,participants:[{agentId:'codex',role:'Author',contribution:'Compare evidence',acceptedRevision:2},{agentId:'carbon',role:'Reviewer',contribution:'Check claims',acceptedRevision:1}]},events:[],workThreads:[],budget:{limitUsd:0,reservedUsd:0,calls:0,maxCalls:12,outputCap:512}});
const fixture=()=>({participantCatalog:{items:[{agentId:'codex',displayName:'Codex'},{agentId:'carbon',displayName:'Carbon'}]},planning:snapshot()});
const named=(result,text)=>all(result).find(n=>n.textContent===text);
const poll=result=>result.timers.filter(fn=>fn.toString().includes('!stillCurrent()')).at(-1)();
(async()=>{
 const data=fixture(),result=await scenario('#project/one/huddle/plan',true,data),panel=rail(result);
 const summary=page=>all(page).find(n=>n.className==='plan-decision-summary').textContent;
 assert.equal(summary(result),'Waiting for Carbon to agree.');
 assert(all(result).some(n=>n.tagName==='h3'&&n.textContent==='Conversation'));
 const approvalHistory=all(result).find(n=>n.tagName==='summary'&&n.textContent==='Approval history').parentElement;
 assert(!approvalHistory.open);
 data.planning.events.push({kind:'planning.discussion',actorKind:'Agent',actorId:'codex',revision:2,message:'Still planning.'});
 await poll(result);
 assert(approvalHistory.hidden);
 const expired=fixture();expired.planning.huddle.state='Expired';
 expired.planning.huddle.participants.forEach(p=>p.acceptedRevision=2);
 expired.planning.events=[
   {kind:'work.approved',revision:1,actorKind:'Owner'},
   {kind:'work.progress',revision:1,actorKind:'Agent',actorId:'codex',message:'Checked the preview.'},
   {kind:'planning.expired',revision:2,actorKind:'System',message:'Internal timer fired'}
 ];
 const expiredPage=await scenario('#project/one/huddle/plan',true,expired);
 assert.equal(summary(expiredPage),'Planning expired.');
 const chat=all(expiredPage).find(n=>n.getAttribute('aria-label')==='Conversation');
 assert(chat.descendants().some(n=>n.textContent==='Checked the preview.'));
 assert(chat.descendants().some(n=>n.textContent==='Progress · version 1'));
 assert(!chat.descendants().some(n=>n.textContent==='Internal timer fired'));
 assert(rail(expiredPage).hidden);
 assert(all(expiredPage).find(n=>n.className==='planning-native-destinations').hidden);
 assert.equal(posts(expiredPage).length,0);
 for(const [source,expected] of [['manual-owner','You approved this plan.'],['project-standing-policy','Automatically approved by project settings.']]){
   const approved=fixture();Object.assign(approved.planning.huddle,{state:'Approved',workAuthorized:true});
   approved.planning.huddle.participants.forEach(p=>p.acceptedRevision=2);
   approved.planning.events=[{kind:'work.approved',revision:2,actorKind:'Owner',dataJson:JSON.stringify({approvalSource:source})}];
   assert.equal(summary(await scenario('#project/one/huddle/plan',true,approved)),expected);
 }
 assert(all(result).some(n=>n.tagName==='h3'&&n.textContent==='Plan'));
 const approve=named(result,'Approve revision 2'),review=named(result,'I reviewed revision 2');
 assert.equal(approve.hidden,true);assert.equal(approve.disabled,true);
 const feedback=named(result,'Request changes').parentElement,tools=named(result,'Stop thread').parentElement,budget=named(result,'Planning alerts').parentElement;
 assert.equal(Boolean(feedback.open),false);assert.equal(Boolean(tools.open),false);assert.equal(budget.hidden,true);
 assert.equal(named(result,'Stop thread').parentElement,tools);assert.equal(named(result,'What should change?').parentElement,feedback);
 assert.equal(tools.className,'thread-tools');assert(!all(result).some(n=>['More options','Thread options'].includes(n.textContent)));
 const reason=inside(result).find(n=>n.tagName==='textarea');feedback.open=true;reason.value='Keep this feedback while the plan changes.';
 for(const n of [approve,review,reason,...inside(result).filter(n=>n.tagName==='a'||n.tagName==='h3')])n.focus=()=>{result.context.document.activeElement=n};
 reason.focus();data.planning.huddle.allAccepted=true;data.planning.huddle.participants[1].acceptedRevision=2;await poll(result);
 assert.equal(summary(result),'Ready for your approval.');
 assert(!approvalHistory.open);
 assert.equal(named(result,'Approve revision 2'),approve);assert.equal(approve.hidden,false);assert.equal(approve.disabled,false);
 assert.equal(reason.value,'Keep this feedback while the plan changes.');assert.equal(feedback.open,true);assert.equal(result.context.document.activeElement,reason);assert.equal(posts(result).length,0);
 data.planning.huddle.revision=3;data.planning.huddle.participants.forEach(p=>p.acceptedRevision=3);await poll(result);
 assert.equal(approve.hidden,true);assert.equal(review.hidden,false);assert.equal(review.textContent,'I reviewed revision 3');assert.equal(result.context.document.activeElement,reason);assert.equal(reason.value,'Keep this feedback while the plan changes.');
 await approve.onclick();assert.equal(posts(result).length,0,'A hidden stale approval handler cannot approve an unreviewed revision');
 review.focus();await review.onclick();assert.equal(approve.hidden,false);assert.equal(result.context.document.activeElement,approve);
 data.planning.workThreads=[{revision:3,active:true,approvedAtUtc:'2026-11-27T12:00:00Z',progressCount:0}];
 await Promise.all([approve.onclick(),approve.onclick()]);assert.equal(posts(result).length,1);assert.equal(JSON.parse(posts(result)[0].options.body).expectedRevision,3);assert.equal(JSON.parse(posts(result)[0].options.body).decision,'Approve');
 assert(summary(result).includes('approved'));assert.equal(approve.hidden,true);assert.equal(feedback.open,false);assert.equal(Boolean(tools.open),false);
 assert.equal(all(result).filter(n=>n.tagName==='summary'&&n.textContent.endsWith(' · 0 progress updates')).length,1,'The prominent work link is not repeated in the rail');
 assert(!approvalHistory.hidden);
 assert.equal(panel.getAttribute('aria-busy'),'false');assert.equal(all(result).find(n=>n.className==='plan-decision-summary').getAttribute('role'),'status');
 const closedData=fixture();closedData.planning.huddle.state='Stopped';const closed=await scenario('#project/one/huddle/plan',true,closedData);
 assert(summary(closed).includes('Thread stopped.'));assert.equal(rail(closed).hidden,true);assert.equal(named(closed,'Stop thread').hidden,true);assert.equal(named(closed,'Request changes').parentElement.hidden,true);
 await named(closed,'Stop thread').onclick();assert.equal(posts(closed).length,0);
 const paidData=fixture();paidData.planning.budget={limitUsd:1,reservedUsd:.25,calls:2,maxCalls:12,outputCap:512,notices:['The configured planner needs attention.']};const paid=await scenario('#project/one/huddle/plan',true,paidData);
 const paidBudget=named(paid,'API budget · 1 alert').parentElement;assert.equal(paidBudget.hidden,false);assert.equal(Boolean(paidBudget.open),false);assert(named(paid,'The configured planner needs attention.'));
 console.log('Passed scoped decision rail: state-first actions, stable feedback/focus, exact changed-revision review, no duplicate work link, disclosed stop and meaningful API alerts. No live decision or host call.');
})().catch(error=>{console.error(error);process.exitCode=1});
