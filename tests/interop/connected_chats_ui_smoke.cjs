// Tests real frontend handlers with an isolated DOM/API double. Creates no live chat connection.
const assert=require('node:assert/strict');
const {scenario}=require('./dashboard_ui_smoke.cjs');
const nodes=result=>result.elements.get('view').descendants();
const submit=form=>form.onsubmit({preventDefault(){}});
const posts=result=>result.calls.filter(call=>call.options.method==='POST');
const fixtures=()=>({chats:[
 {chatId:'chat-left',agentId:'codex',host:'Codex',title:'Same title',projectHint:'Desktop work',lastActiveUtc:'2026-11-23T09:00:00Z'},
 {chatId:'chat-right',agentId:'codex-review',host:'Codex',title:'Same title',projectHint:'Review work',lastActiveUtc:'2026-11-23T09:05:00Z'}]});
(async()=>{
 const missing=await scenario('#project/one/connect-chats',true);
 assert(nodes(missing).some(node=>node.textContent.includes('No registered chats are available')));
 assert(nodes(missing).some(node=>node.textContent.includes('huddle_chat_register')));assert.equal(posts(missing).length,0);
 const noProjects=await scenario('#connect-chats',true);
 assert(nodes(noProjects).some(node=>node.textContent.includes('Create a project')));assert.equal(posts(noProjects).length,0);
 const projects=Array.from({length:65},(_,n)=>({projectId:'project-'+n,name:'Named project '+n}));
 const picker=await scenario('#connect-chats',true,{projects});
 const more=nodes(picker).find(node=>node.tagName==='button'&&node.textContent==='More projects');
 await more.onclick();await more.onclick();assert.equal(more.hidden,true);
 assert(nodes(picker).some(node=>node.href==='#project/project-64/connect-chats'));
 const emptyProject=await scenario('#project/one',true);
 assert(nodes(emptyProject).some(node=>node.tagName==='a'&&node.textContent==='Connect existing agent chats'&&node.href==='#project/one/connect-chats'));
 assert(nodes(emptyProject).some(node=>node.textContent.includes('No threads yet')));assert.equal(posts(emptyProject).length,0);
 const formView=await scenario('#project/one/connect-chats',true,{...fixtures(),project:{projectId:'one',name:'Exact deep-link project'}});
 const form=nodes(formView).find(node=>node.tagName==='form'),selects=form.descendants().filter(node=>node.tagName==='select');
 assert(selects[0].options.some(option=>option.textContent.includes('ID chat-left')),'Ambiguous chat titles must expose IDs');
 selects[0].value=selects[1].value='chat-left';submit(form);assert.equal(posts(formView).length,0);
 assert(formView.elements.get('notice').textContent.includes('two different'));
 selects[1].value='chat-right';selects[1].onchange();
 const roles=form.descendants().filter(node=>node.tagName==='input');roles[0].value='Author';roles[1].value='Reviewer';
 const assignment=form.descendants().find(node=>node.tagName==='textarea');assignment.value='Inspect <script>literal text</script> safely';submit(form);
 const confirmation=nodes(formView).find(node=>node.className==='connected-chat-confirmation');assert.equal(confirmation.hidden,false);
 assert(confirmation.descendants().some(node=>node.textContent==='Exact deep-link project'));
 assert(formView.calls.some(call=>call.url==='/api/operator/projects/one'));
 const confirm=confirmation.descendants().find(node=>node.textContent==='Confirm & connect these chats');assert.equal(confirm.disabled,true);await confirm.onclick();assert.equal(posts(formView).length,0);
 const consent=confirmation.descendants().find(node=>node.type==='checkbox');consent.checked=true;consent.onchange();
 assignment.value='Changed after review';assignment.oninput();await confirm.onclick();assert.equal(posts(formView).length,0,'Editing reviewed terms must invalidate confirmation');
 submit(form);const finalConfirm=confirmation.descendants().find(node=>node.textContent==='Confirm & connect these chats');const finalConsent=confirmation.descendants().find(node=>node.type==='checkbox');finalConsent.checked=true;finalConsent.onchange();await finalConfirm.onclick();
 assert.equal(posts(formView).length,1);assert.equal(posts(formView)[0].url,'/api/operator/projects/one/chat-connections');
 assert.deepEqual(JSON.parse(posts(formView)[0].options.body),{leftChatId:'chat-left',rightChatId:'chat-right',leftRole:'Author',rightRole:'Reviewer',assignment:'Changed after review'});
 assert.equal(formView.location.hash,'#project/one/chat-connection/new-connection');
 const fixture=fixtures();fixture.connections=[{connectionId:'link',projectId:'one',leftChatId:'chat-left',rightChatId:'chat-right',leftRole:'Author',rightRole:'Reviewer',assignment:'Inspect safely',revokedAtUtc:null}];fixture.messages=[{chatId:'chat-right',agentId:'codex-review',message:'<img src=x onerror=alert(1)>',createdAtUtc:'2026-11-23T09:05:00Z',sequence:1}];
 const transcript=await scenario('#project/one/chat-connection/link',true,fixture);assert(nodes(transcript).some(node=>node.tagName==='p'&&node.textContent==='<img src=x onerror=alert(1)>'));assert.equal(posts(transcript).length,0);
 const revoke=nodes(transcript).find(node=>node.textContent==='Revoke this chat connection');assert.equal(revoke.disabled,true);await revoke.onclick();assert.equal(posts(transcript).length,0);
 const revokeConsent=nodes(transcript).find(node=>node.type==='checkbox');revokeConsent.checked=true;revokeConsent.onchange();await revoke.onclick();assert.equal(posts(transcript).length,1);assert.equal(posts(transcript)[0].url,'/api/operator/projects/one/chat-connections/link/revoke');
 console.log('Passed Connect chats frontend smoke: missing registrations, no projects, ambiguous IDs, distinct-chat validation, review invalidation, explicit scoped confirmation, safe transcript and explicit revocation. No live connection created.');
})().catch(error=>{console.error(error);process.exitCode=1});
