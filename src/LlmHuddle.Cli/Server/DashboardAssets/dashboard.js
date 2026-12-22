'use strict';
const desktopHeaders={"X-Huddle-Desktop":"1"};
let localDesktop=false, signedIn=false, projectOffset=0, routeVersion=0;
const $=id=>document.getElementById(id), view=$('view');
const node=(tag,text,cls)=>{const n=document.createElement(tag);if(text!==undefined&&text!==null)n.textContent=String(text);if(cls)n.className=cls;return n};
const append=(parent,...children)=>{children.filter(Boolean).forEach(c=>parent.append(c));return parent};
const date=value=>value?new Date(value).toLocaleString():'';
const fragment=(...parts)=>'#'+parts.map(encodeURIComponent).join('/');
// Opening a project shows its conversations. Its settings have their own page.
const projectHome=id=>studioEnabled?fragment('studio',id):fragment('project',id);
$('skip').onclick=event=>{event.preventDefault();$('main').focus()};
const notice=message=>{$('notice').textContent=message||''};
function empty(parent,text){parent.append(node('div',text,'empty'))}
async function api(path,options={}){const response=await fetch('/api/operator'+path,{...options,cache:'no-store',credentials:'same-origin',headers:{...desktopHeaders,'Content-Type':'application/json',...(options.headers||{})}});if(!response.ok){let message='Request failed ('+response.status+').';try{const body=await response.json();message=body.error||message}catch{}if(response.status===401){showSignedOut();throw new Error('Your sign-in session has ended. Sign in again with your Dashboard password.')}if(response.status===409&&path.endsWith('/decision'))message+=' Refresh the conversation and review its current terms before deciding.';throw new Error(message)}return response.json()}
function showSignedOut(){if(studioEnabled)frameClose();workspaceStopRefresh();planningRefreshCleanup();managedPaneCleanup();signedIn=false;routeVersion++;$('dashboard-password').value='';$('remember-browser').checked=false;$('workspace').hidden=true;$('unlock').hidden=false;$('unlock-form').hidden=false;$('password-setup').hidden=true;$('setup-status').textContent='Sign in to continue.';$('lock').hidden=true;$('projects').replaceChildren();view.replaceChildren();$('operator-identity').textContent='';$('operator-identity').hidden=true;$('dashboard-password').focus()}
let studioEnabled=false, studioOwner="";
async function enterWorkspace(){signedIn=true;const status=await api('/status');studioEnabled=Boolean(status.studio)&&typeof studioPage==='function';studioOwner=status.operatorUserId;$('operator-identity').hidden=localDesktop;$('operator-identity').textContent=localDesktop?'':'Password session: '+status.operatorUserId;$('unlock').hidden=true;$('workspace').hidden=false;$('lock').hidden=localDesktop;notice('');await loadProjects(0);await renderRoute();workspaceStartRefresh()}
async function checkSetup(){try{const session=await fetch('/api/dashboard/status',{headers:desktopHeaders,cache:'no-store',credentials:'same-origin'});if(!session.ok)throw new Error('Could not open the dashboard. Refresh to try again.');const state=await session.json();localDesktop=state.localDesktop===true;if(state.authenticated){await enterWorkspace();return}$('unlock').hidden=false;const response=await fetch('/api/dashboard/setup',{cache:'no-store',credentials:'same-origin'});if(!response.ok)throw new Error('Dashboard setup could not be checked. Refresh or check that the local server is running.');const setup=await response.json();$('setup-status').textContent=setup.configured?'Your Dashboard password is ready. Sign in below.':'Choose or generate a password to get started.';$('unlock-form').hidden=!setup.configured;$('password-setup').hidden=setup.configured;if(setup.configured)$('dashboard-password').focus()}catch(error){notice(error.message)}}
$('check-setup').onclick=()=>checkSetup();
$('open-setup').onclick=async()=>{const button=$('open-setup');button.disabled=true;try{const response=await fetch('/api/dashboard/setup/open',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:'{}'});if(response.status===409){await checkSetup();return}if(!response.ok)throw new Error(response.status===503?'A desktop browser could not be opened on the server. Use the headless setup commands below.':response.status===429?'Setup was opened recently. Check the browser window on this computer, then try again shortly.':'Private setup could not be opened. Open this page on the server computer or use the headless commands.');$('pairing-status').textContent='A private setup window has opened on this computer. Finish there, then return here and choose “I finished setup · check again”. Your current conversation link stays in this tab.'}catch(error){$('pairing-status').textContent=error.message}finally{button.disabled=false}};
function showOwnerSetup(){$('unlock').hidden=false;$('unlock-form').hidden=true;$('password-setup').hidden=true;$('setup-status').textContent='Private setup window';$('owner-password-setup').hidden=false;$('new-password').focus()}
$('setup-mode').onchange=()=>{const generate=$('setup-mode').value==='generate';$('chosen-password-fields').hidden=generate;$('new-password').required=$('confirm-password').required=!generate};
$('owner-setup-form').onsubmit=async event=>{event.preventDefault();const generate=$('setup-mode').value==='generate';if(!generate&&$('new-password').value!==$('confirm-password').value){notice('The passwords do not match. Please enter the same password twice.');return}const button=event.currentTarget.querySelector('button');button.disabled=true;try{const response=await fetch('/api/dashboard/setup/complete',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:JSON.stringify({ticket:dashboardSetupTicket,password:generate?null:$('new-password').value,generate,rememberMe:$('setup-remember').checked})});$('new-password').value=$('confirm-password').value='';if(!response.ok)throw new Error('Setup could not be completed. The private setup link may have expired or already been used. Reopen setup from the original dashboard tab.');const result=await response.json();dashboardSetupTicket='';$('owner-password-setup').hidden=true;if(generate&&result.generatedPassword){$('generated-password').value=result.generatedPassword;$('generated-password-panel').hidden=false;notice('Save your generated password before continuing.')}else if(result.authenticated)await enterWorkspace();else await checkSetup()}catch(error){notice(error.message)}finally{$('new-password').value=$('confirm-password').value='';button.disabled=false}};
$('reveal-generated').onclick=()=>{const input=$('generated-password');input.type=input.type==='password'?'text':'password';$('reveal-generated').textContent=input.type==='password'?'Reveal password':'Hide password'};
$('copy-generated').onclick=async()=>{try{await navigator.clipboard.writeText($('generated-password').value);notice('Password copied. Save it in your password manager before continuing.')}catch{notice('Clipboard access is unavailable. Reveal the password and copy it manually.')}};
$('continue-generated').onclick=async()=>{$('generated-password').value='';$('generated-password').type='password';$('generated-password-panel').hidden=true;await checkSetup()};
$('lock').addEventListener('click',async()=>{try{const response=await fetch('/api/dashboard/logout',{method:'POST',credentials:'same-origin',cache:'no-store'});if(!response.ok)throw new Error('Sign out did not complete. Please try again to end this browser session.');showSignedOut();notice('Signed out.');await checkSetup()}catch(error){notice(error.message)}});
$('unlock-form').addEventListener('submit',async event=>{event.preventDefault();const button=event.currentTarget.querySelector('button');button.disabled=true;try{const loginRequest=fetch('/api/dashboard/login',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:JSON.stringify({password:$('dashboard-password').value,rememberMe:$('remember-browser').checked})});$('dashboard-password').value='';const response=await loginRequest;if(!response.ok){if(response.status===429)throw new Error('Too many sign-in attempts. Wait a moment and try again.');throw new Error('The Dashboard password was not accepted. Try again.')}if(!(await response.json()).authenticated)throw new Error('Sign in was not completed. Please try again.');await enterWorkspace()}catch(error){notice(error.message)}finally{$('dashboard-password').value='';button.disabled=false}});
async function loadProjects(offset){await workspaceLoadProjects(offset)}
$('more-projects').onclick=()=>loadProjects(projectOffset).catch(e=>notice(e.message));
function field(label,value){return append(node('div'),node('span',label,'field-label'),node('div',value||'Not specified','value'))}
function infoTip(text){
  const tip=node('span','?','info-tip');
  tip.tabIndex=0;
  tip.title=text;
  tip.dataset.tip=text;
  tip.setAttribute('role','note');
  tip.setAttribute('aria-label',text);
  return tip;
}
async function overviewPage(version) {
  const [projects,inbox]=await Promise.all([
    Promise.resolve(workspaceOverviewProjects()),
    api('/approval-inbox?offset=0&limit=5&pendingOnly=true')
  ]);
  if(version!==routeVersion)return;
  view.append(heading('Workspace overview','Create or open a project below — multi-model threads live inside each project.'));
  const actions=node('div',undefined,'page-actions'),newProject=node('a','+ New project','button-link primary-link');
  newProject.href='#new-project';newProject.title='Create a project for a local codebase folder and connect Claude, Gemini / Antigravity, or Codex.';
  append(actions,newProject);view.append(actions);
  const columns=node('div',undefined,'overview-columns');
  const projectSection=node('section'), projectList=node('div',undefined,'project-list');
  append(projectSection,append(node('div',undefined,'field-heading-row'),node('h3','Projects'),infoTip('Open any project to view its multi-model threads, start a new thread, or configure folder & approval settings.')),projectList);
  const moreProjectsHint=node('p','Find more projects in the sidebar.','help');projectSection.append(moreProjectsHint);
  const updateProjects=snapshot=>{if(version!==routeVersion||!projectList.isConnected)return false;workspaceReconcileRows(projectList,snapshot.items,project=>project.projectId,
    ()=>{const link=node('a',undefined,'project-tile');append(link,node('small',undefined,'field-label'),node('strong'),node('p',undefined,'muted'));return link},
    (link,project)=>{link.href=projectHome(project.projectId);link.children[0].textContent=project.kind+(project.branch?' · '+project.branch:'');link.children[1].textContent=project.name;link.children[2].textContent=project.description||'Open project to view or start multi-model threads →'},
    'No projects yet. Choose "+ New project" above, or projects appear here when a connected agent creates one.');moreProjectsHint.hidden=snapshot.nextOffset==null;return true};
  const attention=node('section',undefined,'inbox-preview'), pending=node('div');
  append(attention,node('h3','Invitations awaiting your decision'),pending);
  for(const item of inbox.items) {
    const link=node('a',undefined,'pending-link');
    link.href=fragment('project',item.project.projectId,'conversation',item.invitation.invitationId);
    append(link,node('strong',item.project.name),node('span',agentName(item.invitation.inviterAgentId)+' + '+agentName(item.invitation.inviteeAgentId),'meta'));
    pending.append(link);
  }
  if(inbox.nextOffset!=null){const more=node('a','More pending invitations');more.href='#inbox';attention.append(more)}
  if(inbox.items.length)append(view,append(columns,projectSection,attention));
  else view.append(projectSection);
  updateProjects(projects);workspaceSubscribeProjects(updateProjects);
}
function gettingAround(){const guide=node('section',undefined,'grid');append(guide,append(node('div',undefined,'card guide'),node('h3','Read a shared transcript'),node('p','Choose a project in the sidebar, then open its conversation. The timeline records terms, comments, participant acceptance and human decisions.')),append(node('div',undefined,'card guide'),node('h3','Choose how agents may collaborate'),node('p','Approve once for the displayed revision, approve the pair for this project, or allow the pair across this workspace until revoked.'),node('p','Deny applies to one invitation. Revoke withdraws permission in the scope you select. Both participants must agree on the terms before work starts.','help')));return guide}
async function inboxPage(version){append(view,heading('Project invitations','Review invitations from your agents. Open a project thread to approve its plan.'));const filterLabel=node('label','Show'),filter=node('select');[['pending','Needs my approval'],['all','All invitations and permission history']].forEach(([value,text])=>{const option=node('option',text);option.value=value;filter.append(option)});filterLabel.append(filter);const list=node('div');append(view,filterLabel,list);let generation=0;async function load(offset,reset){const currentGeneration=reset?++generation:generation;if(reset)list.replaceChildren();const result=await api('/approval-inbox?offset='+offset+'&limit=20&pendingOnly='+(filter.value==='pending'));if(version!==routeVersion||currentGeneration!==generation)return;result.items.forEach(item=>{const i=item.invitation,p=item.project,card=node('section',undefined,'card');append(card,node('h3',i.inviterAgentId+' → '+i.inviteeAgentId),node('span',item.statusLabel,'tag'),node('p',i.terms.work),append(node('div',undefined,'grid'),field('Project',p.name+(p.branch?' · '+p.branch:'')),field('Human authorization',item.humanAuthorization),field('Participant agreement',item.participantAgreement),field('Requesting user (claimed)',i.requestedByUserId),field('Created by agent',p.creatorAgentId),field('Current terms','Revision '+i.revision+' · '+p.kind)));if(!item.requesterMatchesOperator)card.append(node('p','This invitation names another requesting user. You can read it here; only its matching local user can decide.','help'));const reference=hostReference(item.reportedHostChat);if(reference)card.append(reference);const action=node('a',item.needsHumanApproval&&item.requesterMatchesOperator?'Review terms & decide':'Read conversation & permissions');action.href=fragment('project',p.projectId,'conversation',i.invitationId);card.append(action);list.append(card)});if(!result.items.length&&offset===0)empty(list,filter.value==='pending'?'No invitations need your approval. Choose All invitations to see approved, waiting, denied or revoked conversations. Agents can send a new invitation when you ask them to collaborate.':'No shared invitations yet.');if(result.nextOffset!=null){const more=node('button','More invitations');more.onclick=()=>{more.remove();load(result.nextOffset,false).catch(e=>notice(e.message))};list.append(more)}}filter.onchange=()=>load(0,true).catch(e=>notice(e.message));await load(0,true);if(version===routeVersion)view.append(gettingAround())}
function heading(title,subtitle,refreshPage=renderRoute){const top=node('div',undefined,'section-top');const titles=node('div');if(studioEnabled&&title)titles.append(pageCrumb());titles.append(node('h2',title));if(subtitle)titles.append(node('p',subtitle,'muted'));top.append(titles);if(refreshPage){const refresh=node('button','Refresh');refresh.onclick=async()=>{try{await workspaceRefreshProjects(true);await refreshPage()}catch(error){notice(error.message)}};refresh.hidden=studioEnabled;top.append(refresh)}return top}
// Where a page belongs: its project, or the workspace.
function pageCrumb(){
  const [area,projectId,part]=location.hash.slice(1).split('/').map(decodeURIComponent),project=area==='project'&&(workspaceProjectItems.find(p=>p.projectId===projectId)||frameData.index?.projects.find(p=>p.projectId===projectId));
  const crumb=node('p',project?undefined:'Workspace','page-crumb');
  if(project){const link=node('a',project.name);link.href=projectHome(projectId);crumb.append(link)}
  return crumb;
}
const agentPicture=item=>studioEnabled?frameAvatar(item.agentId||item.host,item,true):null;
function hostReference(reference){if(!reference)return null;const n=node('div',undefined,'host');append(n,node('strong','Reported host reference (unverified)'),node('div',(reference.host||'Host')+' · '+(reference.chatId||'No chat ID')));if(reference.url){let url;try{url=new URL(reference.url)}catch{}if(url&&['https:','http:'].includes(url.protocol)){const a=node('a',reference.url);a.href=url.href;a.target='_blank';a.rel='noopener noreferrer';n.append(a)}else n.append(node('code',reference.url))}return n}
function agentName(id) {
  if (!id) return '';
  const raw = String(id), lower = raw.toLowerCase();
  const elsewhere = frameData.catalog.find(a => a.agentId === raw && a.computer);
  if (elsewhere) return elsewhere.displayName;
  const known = {
    codex: 'Codex',
    carbon: 'Carbon',
    claude: 'Claude',
    gemini: 'Gemini',
    neon: 'Neon',
    astra: 'Astra',
    opus: 'Opus',
    sonnet: 'Sonnet',
    haiku: 'Haiku',
    antigravity: 'Antigravity',
    agy: 'AGY',
    chatgpt: 'ChatGPT',
    'gpt-5': 'GPT-5',
    o3: 'o3'
  };
  if (known[lower]) return known[lower];
  if (/^[a-z][a-z0-9]*$/.test(raw)) return raw[0].toUpperCase() + raw.slice(1);
  return raw;
}
function humanWords(value) {
  return String(value || '').replace(/([a-z])([A-Z])/g,'$1 $2').replace(/[._-]/g,' ');
}
function stateTag(invitation) {
  const labels = {Ready:'Ready to start',Started:'In progress',Pending:invitation.consentScope?'Waiting for agreement':'Pending approval'};
  const tag = node('span',labels[invitation.state] || humanWords(invitation.state),'tag');
  tag.dataset.tone = ({Ready:'positive',Started:'positive',Pending:'attention',Declined:'negative',Denied:'negative',Revoked:'negative'})[invitation.state] || 'neutral';
  return tag;
}
function eventCard(event,projectId,invitationId) {
  const article=node('article',undefined,'event');
  article.id='event-'+event.eventId;
  const actor=agentName(event.actorId)||event.actorKind;
  const title=humanWords(event.kind);
  const top=node('div',undefined,'event-head');
  const link=node('a','Link','permalink');
  link.href=fragment('project',projectId,'conversation',invitationId,'event',event.eventId);
  link.setAttribute('aria-label','Link to '+title+' by '+actor);
  append(top,node('strong',actor),link);
  append(article,top,node('div',title+' · '+date(event.createdAtUtc)+' · Revision '+event.revision,'meta'));
  if(event.message) article.append(node('p',event.message));
  if(event.dataJson) {
    const details=node('details');
    let data=event.dataJson;
    try { data=JSON.stringify(JSON.parse(data),null,2); } catch {}
    append(details,node('summary','Recorded details'),node('pre',data));
    article.append(details);
  }
  const reference=hostReference(event.hostChat);
  if(reference) article.append(reference);
  return article;
}
async function projectSettingsPage(project,version) {
  const top=heading('Project settings',project.description||'',null),actions=node('div',undefined,'page-actions');
  const start=node('a','+ New thread','button-link'),open=node('a','Open conversations','button-link primary-link');
  start.href=fragment('project',project.projectId,'start-huddle');open.href=projectHome(project.projectId);
  top.append(append(actions,start,open));
  const team=node('div'),left=node('div'),right=node('div'),computers=node('div',undefined,'hu'),threads=node('div'),settings=node('div'),hostLinks=node('div');
  append(view,top,team,append(node('div',undefined,'settings-columns'),append(left,threads,settings,hostLinks),append(right,computers)));
  const chats=append(node('div',undefined,'hu'),append(node('section',undefined,'info'),node('h2','Existing chats'),node('p','Continue chats from Codex, Claude or Gemini in this project. The originals stay as they are.')));
  const linkChats=node('a','Link chats','log');linkChats.href=fragment('project',project.projectId,'link-sessions');chats.children[0].append(linkChats);
  const trash=append(node('div',undefined,'hu'),append(node('section',undefined,'info'),node('h2','Trash'),node('p','Moves the project and its threads to Trash. Your files and original chats stay where they are.')));
  const remove=trashButton(project.projectId,null,project.name);remove.className='log';trash.children[0].append(remove);
  append(right,chats,trash);
  function refreshProjectLinks(){const links=node('div');hostLinks.replaceChildren(links);nativeProjectStartupLinks(project.projectId,version,links)}
  refreshProjectLinks();
  renderProjectAccess(project,version,settings,refreshProjectLinks).catch(error=>notice(error.message));
  renderProjectPlanningHuddles(project.projectId,version,threads).catch(error=>notice(error.message));
  await teamCards(project,version,team,computers);
}
async function projectPage(projectId,version) {
  const base='/projects/'+encodeURIComponent(projectId);
  const project=await api(base);
  if(version!==routeVersion)return;
  if(studioEnabled)return projectSettingsPage(project,version);
  const top=heading(project.name,project.description||'');
  const actions=node('div',undefined,'page-actions');
  const start=node('a','New thread','button-link primary-link');
  start.href=fragment('project',projectId,'start-huddle');
  append(actions,start,top.children[1],trashButton(projectId,null,project.name));top.append(actions);
  const pending=node('section'),history=node('details'),settings=node('div'),huddles=node('div'),team=node('div');
  pending.hidden=history.hidden=true;
  append(view,node('p','Project','page-kind'),top,pending,team,huddles,settings,history);
  const hostLinks=node('div');top.append(hostLinks);
  function refreshProjectLinks(){
    const links=node('div');hostLinks.replaceChildren(links);
    nativeProjectStartupLinks(projectId,version,links);
  }
  refreshProjectLinks();
  renderProjectAccess(project,version,settings,refreshProjectLinks).catch(error=>notice(error.message));
  renderProjectTeam(project,version,team).catch(error=>notice(error.message));
  renderProjectPlanningHuddles(projectId,version,huddles).catch(error=>notice(error.message));

  async function loadInvitations(section,needsDecision,offset=0) {
    const result=await api(base+'/conversations?offset='+offset+'&limit=20&needsDecision='+needsDecision);
    if(version!==routeVersion)return;
    if(!result.items.length)return;
    if(offset===0){
      section.hidden=false;
      section.append(needsDecision?node('h3','Invitations awaiting your decision'):node('summary','Invitation history'));
      section.append(node('div',undefined,'list-section'));
    }
    const list=section.children[1];
    for(const conversation of result.items) {
      const i=conversation.invitation, a=node('a',undefined,'conversation-row');
      a.href=fragment('project',projectId,'conversation',i.invitationId);
      append(a,append(node('div'),node('h3',agentName(i.inviterAgentId)+' + '+agentName(i.inviteeAgentId)),node('p',i.terms.work),node('small','Revision '+i.revision+' · '+conversation.eventCount+' events','meta')),stateTag(i));
      list.append(a);
    }
    if(result.nextOffset!=null) {
      const more=node('button','More invitations');
      more.onclick=async()=>{more.disabled=true;try{await loadInvitations(section,needsDecision,result.nextOffset);more.remove()}catch(error){more.disabled=false;notice(error.message)}};
      list.append(more);
    }
  }
  await Promise.all([loadInvitations(pending,true),loadInvitations(history,false)]);
}
function approvalPanel(project,invitation,approval){
 const panel=node('section',undefined,'card approval');append(panel,node('h3','Your collaboration decision'),node('p','A matching permission is shown above. Other standing permissions may also exist; the timeline records approval and revocation history.','help'),node('p','Review the current terms for revision '+invitation.revision+' before applying a decision. Your approval and the agents’ acceptance are separate.','help'));
 if(approval&&!approval.requesterMatchesOperator){panel.append(node('p','This invitation names a different requesting user. Ask the sender to correct the requester; you cannot authorize it here.'));return panel}
 const terminal=['Completed','Denied','Revoked','Declined'].includes(invitation.state),started=invitation.state==='Started';
 const form=node('form'),grid=node('div',undefined,'form-grid'),decisionLabel=node('label','Decision'),decision=node('select');decision.required=true;
 [['','Choose a decision'],['Approve','Approve collaboration'],['Deny','Deny this invitation'],['Revoke','Revoke existing permission']].forEach(([v,t])=>{const option=node('option',t);option.value=v;option.disabled=(terminal||started)&&['Approve','Deny'].includes(v);decision.append(option)});decisionLabel.append(decision);
 const scopeLabel=node('label','Permission scope'),scope=node('select');scope.required=true;
 [['','Choose an explicit scope'],['Once','Once · this invitation and revision only'],['Project','Project · this pair in this project'],['PairAlways','Pair always · this pair across this workspace']].forEach(([v,t])=>{const option=node('option',t);option.value=v;scope.append(option)});scopeLabel.append(scope);append(grid,decisionLabel,scopeLabel);
 const help=node('p','No scope selected.','scope-help'),button=node('button','Apply selected decision','primary');button.type='submit';
 const scopes={Once:'Only invitation '+invitation.invitationId+', revision '+invitation.revision+'. This approval does not cover another invitation or revision, and does not remove an existing standing permission.',Project:'This project ('+project.name+') and only '+invitation.inviterAgentId+' + '+invitation.inviteeAgentId+' for the requesting user. Other pairs and projects are outside this scope.',PairAlways:'Only '+invitation.inviterAgentId+' + '+invitation.inviteeAgentId+' for the requesting user across this workspace, until revoked. It does not authorize either agent with a third agent.'};
 const explain=()=>{help.textContent=(scopes[scope.value]||'No scope selected.')+(decision.value==='Revoke'?' Revocation withdraws existing permission in this scope.':decision.value==='Deny'?' Denial declines this invitation.':'');button.textContent=decision.value==='Approve'&&scope.value==='Once'?'Approve only this invitation · revision '+invitation.revision:decision.value==='Revoke'?'Revoke selected permission':decision.value==='Deny'?'Deny this invitation':'Apply selected decision'};
 decision.onchange=()=>{for(const option of scope.options)if(option.value==='Project'||option.value==='PairAlways')option.disabled=decision.value==='Deny';if(decision.value==='Deny'&&scope.value!=='Once')scope.value='';explain()};scope.onchange=explain;
 if(!terminal&&!started){const once=node('button','Choose one-time approval for this invitation · revision '+invitation.revision);once.type='button';once.onclick=()=>{decision.value='Approve';decision.onchange();scope.value='Once';explain();button.focus()};append(form,once,node('p','This selects a one-time scope. Nothing is approved until you press the approval button.','help'))}else form.append(node('p','This conversation cannot receive a new approval here. Existing standing permissions can still be revoked.','help'));
 const reasonLabel=node('label','Reason or note (optional)'),reason=node('textarea');reason.maxLength=4000;reasonLabel.append(reason);append(form,grid,help,reasonLabel,button);
 form.onsubmit=async event=>{event.preventDefault();if(!decision.value||!scope.value)return;button.disabled=true;try{await api('/conversations/'+encodeURIComponent(invitation.invitationId)+'/decision',{method:'POST',body:JSON.stringify({decision:decision.value,scope:scope.value,expectedRevision:invitation.revision,requestId:crypto.randomUUID(),reason:reason.value||null})});notice('Decision recorded for revision '+invitation.revision+'.');await renderRoute(false)}catch(error){notice(error.message);button.disabled=false}};panel.append(form);return panel
}
function participant(id,role,accepted) {
  const name=agentName(id), avatar=node('span',String(name).slice(0,1).toUpperCase(),'avatar');
  avatar.setAttribute('aria-hidden','true');
  return append(node('div',undefined,'person'),avatar,append(node('div'),node('strong',name),node('div',role,'role'),node('div',accepted?'Accepted terms':'Awaiting acceptance','meta')));
}
async function conversationPage(projectId,invitationId,eventId,version) {
  const c=await api('/conversations/'+encodeURIComponent(invitationId));
  if(version!==routeVersion)return;
  const p=c.project,i=c.invitation,approval=c.approval;
  if(p.projectId!==projectId)throw new Error('This conversation belongs to a different project.');
  const back=node('a','← Project conversations','breadcrumb');
  back.href=fragment('project',projectId);
  const pair=agentName(i.inviterAgentId)+' + '+agentName(i.inviteeAgentId);
  const title=heading(p.name,pair+' · '+p.kind+(p.branch?' · '+p.branch:'')+' · Revision '+i.revision);
  const main=node('div',undefined,'conversation-main');
  const assignment=node('section',undefined,'assignment-zone');
  append(assignment,node('h3','Assignment'),node('p',i.terms.work,'assignment-text'));
  if(i.terms.constraints) assignment.append(field('Constraints',i.terms.constraints));
  append(assignment,append(node('div',undefined,'people-row'),participant(i.inviterAgentId,i.terms.inviterRole,i.inviterAccepted),participant(i.inviteeAgentId,i.terms.inviteeRole,i.inviteeAccepted)));
  const timeline=node('div',undefined,'timeline');
  append(main,assignment,node('h3','Conversation timeline'),timeline);
  const rail=node('div',undefined,'conversation-rail'), permission=node('section',undefined,'permission-summary');
  const scopes={Once:'This invitation, revision '+i.revision,Project:'This pair in this project',PairAlways:'This pair across the workspace'};
  append(permission,node('h3','Collaboration status'),stateTag(i),field('Requested by',i.requestedByUserId||p.requestedByUserId),field('Permission',scopes[i.consentScope]||approval.humanAuthorization),field('Participant agreement',approval.participantAgreement));
  const manage=node('details');
  manage.open=Boolean(approval.needsHumanApproval&&approval.requesterMatchesOperator);
  append(manage,node('summary',manage.open?'Review permission':'Manage permission'),approvalPanel(p,i,approval));
  append(permission,manage);rail.append(permission);
  append(view,back,title,append(node('div',undefined,'conversation-layout'),main,rail));
let after=0,found=false;async function load(){const result=await api('/conversations/'+encodeURIComponent(invitationId)+'/events?afterSequence='+after+'&limit=40');if(version!==routeVersion)return;result.items.forEach(e=>{timeline.append(eventCard(e,projectId,invitationId));if(e.eventId===eventId)found=true});if(!result.items.length&&after===0)empty(timeline,'No events recorded yet.');after=result.nextAfter??null;if(eventId&&!found&&after!==null){await load();return}if(eventId&&found)document.getElementById('event-'+eventId)?.scrollIntoView();if(after!==null){const more=node('button','More events');more.onclick=()=>{more.remove();load().catch(e=>notice(e.message))};timeline.append(more)}}await load()}
function trashPath(action,project,thread){return '/trash/'+action+'/'+encodeURIComponent(project)+(thread?'/'+encodeURIComponent(thread):'')}
async function refreshAfterTrash(project){
  workspaceProjectEpoch++;workspaceThreadLists.delete(project);
  await workspaceRefreshProjects(true);
  if(workspaceProjectItems.some(p=>p.projectId===project))await workspaceRefreshThreads(project);
}
function trashButton(project,thread,title){
  const kind=thread?'thread':'project',button=node('button','Move '+kind+' to Trash');button.type='button';
  button.onclick=async()=>{
    const scope=thread?'this thread':'this project and its threads';
    if(!window.confirm('Move '+scope+' to Trash?\n\n'+title+'\n\nFuture work stops. You can restore the history later. Project files and native chats stay in place.'))return;
    button.disabled=true;
    try{await api(trashPath('move',project,thread),{method:'POST'});location.hash=thread?fragment('project',project):'#trash';await refreshAfterTrash(project)}
    catch(error){notice(error.message);button.disabled=false}
  };return button;
}
async function trashPage(version){
  const result=await api('/trash');if(version!==routeVersion)return;
  view.append(heading('Trash','Projects and threads you moved here. Your files, Git branches and original chats are never deleted.'));
  view.append(node('p','Restore a project to get all its threads back. Stopped work stays stopped until you start a new thread.','help'));
  if(!result.items.length){empty(view,'Trash is empty.');return}
  for(const item of result.items){
    const row=node('section',undefined,'conversation-row'),label=node('div'),restore=node('button','Restore '+(item.threadId?'thread':'project'));
    append(label,node('strong',item.title),node('p',(item.threadId?'Thread':'Project and its threads')+' · '+new Date(item.deletedAt).toLocaleString(),'muted'));
    restore.onclick=async()=>{restore.disabled=true;try{
      await api(trashPath('restore',item.projectId,item.threadId),{method:'POST'});
      await refreshAfterTrash(item.projectId);await renderRoute(false);notice(item.threadId?'Thread restored.':'Project restored.')
    }catch(error){notice(error.message);restore.disabled=false}};
    append(row,label,restore);view.append(row);
  }
}
async function renderRoute(clearNotice=true){if(!signedIn)return;workspaceClearProjectListUpdater();planningRefreshCleanup();managedPaneCleanup();const version=++routeVersion;if(clearNotice)notice('');view.replaceChildren();try{const parts=location.hash.slice(1).split('/').map(decodeURIComponent);
$('studio-link').hidden=!(studioEnabled&&parts[0]==='project'&&parts[2]==='huddle'&&parts[3]);if(!$('studio-link').hidden)$('studio-link').href=fragment('project',parts[1],'huddle',parts[3]);
$('nav-start-huddle').href=parts[0]==='project'&&parts[1]?fragment('project',parts[1],'start-huddle'):'#start-huddle';
const selected=parts[0]==='project'&&parts[1]?fragment('project',parts[1]):parts[0]==='new-project'?'#new-project':parts[0]==='start-huddle'?'#start-huddle':parts[0]==='connect-chats'?'#connect-chats':parts[0]==='sessions'?'#sessions':parts[0]==='inbox'?'#inbox':parts[0]==='trash'?'#trash':'#home';
for(const link of $('workspace').querySelectorAll('aside a.nav-link')){
  if(link.getAttribute('href')===selected)link.setAttribute('aria-current','page');else link.removeAttribute('aria-current');
}workspaceUpdateSidebar();if(studioEnabled)frameOpen(!parts[0]||parts[0]==='studio'||parts[0]==='project'&&parts[2]==='huddle'&&parts[3]&&!parts[4]);if(studioEnabled && (!parts[0] || parts[0]==='studio'))await studioPage(version,parts[1],parts[2]);else if(parts[0]==='project'&&parts[1]){if(parts[2]==='start-huddle')await startPlanningHuddlePage(parts[1],version);else if(parts[2]==='huddle'&&parts[3]&&['work','update'].includes(parts[4])&&parts[5])await planningHuddlePage(parts[1],parts[3],version,parts[5],parts[4]==='update');else if(parts[2]==='huddle'&&parts[3]&&studioEnabled&&!parts[4])await studioPage(version,parts[1],parts[3]);else if(parts[2]==='huddle'&&parts[3])await planningHuddlePage(parts[1],parts[3],version);else if(parts[2]==='connect-chats')await connectChatsPage(parts[1],version);else if(parts[2]==='link-sessions')await linkSessionsPage(parts[1],version);else if(parts[2]==='chat-connection'&&parts[3])await chatConnectionPage(parts[1],parts[3],version);else if(parts[2]==='conversation'&&parts[3])await conversationPage(parts[1],parts[3],parts[4]==='event'?parts[5]:null,version);else await projectPage(parts[1],version)}else if(parts[0]==='trash')await trashPage(version);else if(parts[0]==='new-project')await newNativeProjectPage(version);else if(parts[0]==='start-huddle')await startPlanningHuddlePage(null,version);else if(parts[0]==='connect-chats')await connectedChatsProjectPickerPage(version);else if(parts[0]==='link-sessions')await linkSessionsPage(null,version);else if(parts[0]==='sessions'&&studioEnabled)await terminalsPage(version,parts[1]);else if(parts[0]==='sessions')await managedSessionsPage(version,parts[1],parts[2]==='compare'?parts[3]:null);else if(parts[0]==='workspace'){location.replace('#home');return}else if(parts[0]==='inbox')await inboxPage(version);else if(studioEnabled)await homePage(version);else await overviewPage(version)}catch(error){if(version===routeVersion)notice(error.message)}}
window.addEventListener('hashchange',()=>renderRoute());
if(dashboardSetupTicket)showOwnerSetup();else checkSetup();
