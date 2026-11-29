// Disposable project disclosures: no live host or writes.
const {scenario}=require('./dashboard_ui_smoke.cjs'),assert=require('node:assert/strict'),vm=require('node:vm');
(async()=>{
 const fixture={projects:[{projectId:'one',name:'Influence'},{projectId:'two',name:'News'}],huddles:[{huddleId:'first',goal:'Design a readable plan'}]};
 const app=await scenario('',true,fixture),run=code=>vm.runInContext(code,app.context),rows=app.elements.get('projects').children;
 const list=id=>app.calls.filter(c=>c.url==='/api/operator/projects/'+id+'/huddles').length;
 assert.equal(list('one')+list('two'),0,'Project list loads lazily');
 assert.equal(rows[0].children[0].children[1].href,'#project/one');
 const first=rows[0],toggle=first.children[0].children[0];await toggle.onclick();
 assert.equal(toggle['aria-expanded'],'true');assert.equal(rows[1].children[1].hidden,true);assert.equal(list('one'),1);assert.equal(list('two'),0);
 assert.equal(first.children[1].children[1].href,'#project/one/start-huddle');
 assert.equal(first.children[1].children[2].children[0].textContent,'Design a readable plan');
 assert.equal(run("workspaceThreadHeading({goal:'Design a note taker that turns a pasted meeting transcript into a summary, decisions, and action items. Carbon, propose the user flow.'})"),'Design a note taker');
 assert.equal(run("workspaceThreadHeading({title:'Release review',goal:'A lengthy assignment'})"),'Release review');
 assert.equal(run("workspaceThreadHeading({goal:'## Review search results\\nMore instructions'})"),'Review search results');
 assert(run("workspaceThreadHeading({goal:'A'.repeat(200)}).length")<=52);
 await rows[1].children[0].children[0].onclick();assert.equal(list('two'),1);
 const focused=first.children[1].children[2].children[0];app.context.document.activeElement=focused;
 fixture.huddles.unshift({huddleId:'remote',goal:'New remote goal'});await run('workspaceProjectLastAttempt=0;workspaceRefreshTick()');
 assert(first.children[1].children[2].children.some(c=>c.textContent==='New remote goal'));assert(first.children[1].children[2].children.includes(focused));assert.equal(app.context.document.activeElement,focused);
 app.location.hash='#project/one/start-huddle';await run('renderRoute()');assert.equal(toggle['aria-expanded'],'true');assert.equal(first.children[1].children[1]['aria-current'],'page');
 await toggle.onclick();await run('workspaceLoadProjects(30)');assert.equal(first.children[1].hidden,true);assert.equal(rows[1].children[1].hidden,false);
 assert(!app.calls.some(c=>c.options.method&&c.options.method!=='GET'));assert(!app.calls.some(c=>c.url.includes('/workspace-chats')));
 await run('showSignedOut()');assert.equal(run('workspaceThreadLists.size+workspaceExpandedProjects.size'),0);
 console.log('Verified two independent project disclosures, lazy reads, scoped new thread, live goals, retained focus/expansion, and read-only navigation.');
})().catch(error=>{console.error(error);process.exitCode=1});
