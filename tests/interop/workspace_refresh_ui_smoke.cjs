// Disposable DOM regression; never reads the live node or launches agents.
const {scenario}=require('./dashboard_ui_smoke.cjs'),vm=require('node:vm'),assert=require('node:assert/strict');
const text=element=>[element.textContent,...element.children.map(text)].join(' ');
(async()=>{
 const fixture={projects:Array.from({length:65},(_,n)=>({projectId:'p'+n,name:'Project '+n,kind:'Implementation'})),huddles:[]};
 const app=await scenario('',true,fixture),run=code=>vm.runInContext(code,app.context);
 await run('workspaceLoadProjects(30)');assert.equal(app.elements.get('projects').children.length,60);
 fixture.projects.unshift({projectId:'news',name:'News',kind:'Implementation'});
 const projectReads=()=>app.calls.filter(call=>call.url.startsWith('/api/operator/projects?')).length,readsBefore=projectReads();
 await run('workspaceProjectLastAttempt=0;Promise.all([workspaceRefreshTick(),workspaceRefreshTick()])');
 assert.equal(projectReads()-readsBefore,1,'Concurrent refreshes share one paginated read; overview makes no separate read');
 assert(text(app.elements.get('projects')).includes('News'));assert(text(app.elements.get('view')).includes('News'));assert.equal(app.elements.get('projects').children.length,60);assert.equal(app.location.hash,'');
 const before=app.calls.length;app.context.document.visibilityState='hidden';await run('workspaceRefreshTick()');assert.equal(app.calls.length,before);app.context.document.visibilityState='visible';
 app.location.hash='#project/p0';await run('renderRoute()');
 fixture.huddles.push({huddleId:'remote',goal:'Remotely created huddle',revision:1,state:'Planning',participants:[]});
 await run('workspaceProjectLastAttempt=0;workspaceRefreshTick()');assert(text(app.elements.get('view')).includes('Remotely created huddle'));assert.equal(app.location.hash,'#project/p0');
 assert(!app.calls.some(call=>call.options.method==='POST'));
 await run('showSignedOut()');const signedOutCount=app.calls.length;await run('workspaceRefreshTick()');assert.equal(app.calls.length,signedOutCount);
 console.log('Passed workspace refresh: remote project in sidebar + overview, retained pagination, coalesced reads, visibility/auth gating, remote project huddle without navigation or writes.');
})().catch(error=>{console.error(error);process.exitCode=1});
