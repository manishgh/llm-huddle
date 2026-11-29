// Standalone message threads must not be requested while opening the project navigation.
const {scenario}=require('./dashboard_ui_smoke.cjs'),assert=require('node:assert/strict');
(async()=>{
  const project={projectId:'project-one',name:'Influence',kind:'Implementation'};
  const app=await scenario('',true,{projects:[project]});
  assert.equal(app.elements.get('projects').children[0].href,'#project/project-one');
  assert.equal(app.calls.some(call=>call.url.includes('/workspace-chats')),false);
  console.log('Verified project sidebar without standalone message requests.');
})().catch(error=>{console.error(error);process.exitCode=1});
