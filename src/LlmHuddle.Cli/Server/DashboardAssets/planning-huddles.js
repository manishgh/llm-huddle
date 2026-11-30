'use strict';
let planningRefreshCleanup=()=>{};
const planningPendingDestinations=new Map();
function planningScopedRoute(value,projectId,huddleId,agentId){return(value.planningRoutes||[]).find(route=>route.agentId===agentId&&route.projectId===projectId&&route.huddleId===huddleId)}
function planningDeliveryLabel(receipt){return({attempted:'Delivery attempted · awaiting receipt',accepted:'Host accepted delivery · awaiting agent reply',failed:'Delivery failed',uncertain:'Delivery uncertain · no reply confirmed'})[String(receipt?.status||'').toLowerCase()]||'Delivery status unavailable'}

function planningNativeHostId(participant) {
  if(participant.nativeHost)return participant.nativeHost;
  const id=(participant.managedProviderId||participant.agentId||'').toLowerCase();
  return id.includes('codex')?'codex':id.includes('gemini')||id.includes('carbon')||id.includes('antigravity')?'antigravity':id.includes('claude')?'claude':null;
}
function threadName(id, label) {
  return id === 'carbon' && (!label || /^(?:gemini · )?carbon$/i.test(label)) ? 'Carbon' : label || id;
}

function threadExcerpt(text, limit) {
  const line = (text || '').trim().split(/\r?\n/, 1)[0].replace(/^#{1,6}\s+/, '');
  const sentence = line.split(/(?<=[.!?])\s+/, 1)[0];
  if (sentence.length <= limit) return sentence;
  const prefix = sentence.slice(0, limit - 1);
  return (prefix.replace(/\s+\S*$/, '') || prefix) + '…';
}

function planningConnectionsPanel(projectId,participants,version,autoPoll=false,huddleId=null,onChange=()=>{}) {
  const element=node('section',undefined,'planning-connections'+(huddleId?' planning-participants-unified':'')),list=node('div'),note=node('p',undefined,'help'),emptyNote=node('p','Select a native participant above to connect its planning host.','help'),rows=new Map();let flight=null,timer=null,mutation=0,pendingWrites=0,snapshot=null,project=null;
  const quickConnections=node('div',undefined,'planning-quick-connections');
  let connectionsLoaded=false;
  append(element,node('h3',huddleId?'Participants':'Connect for planning'),note,list,emptyNote);
  if(huddleId)element.append(quickConnections);
  const current=()=>signedIn&&version===routeVersion&&element.isConnected;
  const candidates=huddleId?participants:participants.filter(item=>!item.metered&&['codex','antigravity'].includes(planningNativeHostId(item)));
  for(const info of candidates){const name=huddleId?threadName(info.agentId,info.displayName):info.displayName||info.agentId,managed=!info.metered&&['codex','antigravity'].includes(planningNativeHostId(info)),row=node('details',undefined,'planning-participant-row'),summary=node('summary'),status=node('span','Checking connection…','planning-readiness'),agreement=node('span',undefined,'planning-agreement'),content=node('div',undefined,'planning-participant-detail'),role=node('p',undefined,'help'),detail=node('p',undefined,'help'),scope=node('p',undefined,'meta'),heartbeat=node('p',undefined,'meta'),receiptText=node('p',undefined,'help'),history=node('p',undefined,'meta'),earlier=node('p',undefined,'help'),remaining=node('p',undefined,'meta'),error=node('p',undefined,'help'),actions=node('div',undefined,'planning-participant-actions'),connect=node('button','Connect '+name+' for planning'),disconnect=node('button','Disconnect '+name),manual=node('details'),invitation=node('pre'),copy=node('button','Copy invitation'),metadata=node('details'),nativeId=node('code');let record=null,busy=false;
    const setupLink=managed&&planningNativeHostId(info)==='antigravity'?node('a','Set up the Antigravity planning bridge','help'):null;
    const waitingLink=setupLink&&huddleId?node('a',name+' is waiting for Antigravity','help'):null;
    for(const link of [setupLink,waitingLink].filter(Boolean)){
      link.href='https://github.com/manishgh/llm-huddle/blob/main/docs/automatic-replies.md#configure-the-antigravity-bridge-once';
      link.target='_blank';link.rel='noopener noreferrer';link.hidden=true;
    }
    if(setupLink)content.append(setupLink);
    if(waitingLink){waitingLink.title='Antigravity planning bridge setup';quickConnections.append(waitingLink)}
    row.dataset.agentId=info.agentId;status.setAttribute('role','status');agreement.hidden=!huddleId;connect.type=disconnect.type=copy.type='button';connect.disabled=true;disconnect.hidden=true;append(summary,append(node('span',undefined,'planning-participant-summary'),node('strong',name),...(huddleId?[]:[status,agreement])));append(metadata,node('summary','Connection ID'),nativeId);metadata.hidden=true;append(manual,node('summary','Invitation text'),invitation);manual.hidden=true;
    if(huddleId)append(content,node('strong',info.displayName||name),status,agreement);
    append(content,role,detail,receiptText,history,earlier,remaining);if(managed){content.append(node('p','Uses your signed-in '+name+' account for this project’s planning. Host billing applies. Work needs your approval.','help'));append(content,scope,heartbeat);if(huddleId)append(quickConnections,connect,error);else{content.append(error);actions.append(connect)}actions.append(disconnect)}else content.append(node('p',info.metered?'API planning uses your approved budget.':'Manual host: copy the invitation into its chat.','help'));
    if(huddleId&&!info.metered)actions.append(copy);append(content,actions,metadata,manual);append(row,summary,content);list.append(row);
    const render=value=>{record=value||null;const enabled=Boolean(record?.enabled),h=snapshot?.huddle,participant=h?.participants.find(item=>item.agentId===info.agentId),terminal=h&&['Stopped','Expired','Revoked'].includes(h.state),route=h?planningScopedRoute(snapshot,projectId,huddleId,info.agentId):null,ready=!terminal&&(record?.ready===true||route?.ready===true);actions.hidden=Boolean(terminal);connect.hidden=enabled||info.canConnectPlanning===false||Boolean(terminal)||Boolean(huddleId&&(ready||!connectionsLoaded));if(connect.hidden&&document.activeElement===connect)summary.focus();disconnect.hidden=!enabled||Boolean(terminal);connect.disabled=disconnect.disabled=busy;
      const needsBridge=enabled&&!ready&&!terminal;
      const missingProposal=participant&&!(participant.role&&participant.contribution);
      if(waitingLink){
        waitingLink.hidden=!(needsBridge&&missingProposal&&record.hostAlive!==true);
        if(waitingLink.hidden&&document.activeElement===waitingLink)summary.focus();
      }
      if(setupLink)setupLink.hidden=!needsBridge||Boolean(waitingLink&&!waitingLink.hidden);
      status.textContent=terminal?(h.state==='Expired'?'Planning expired':'Thread stopped'):info.metered?'Automatic API planning':ready?'Host ready':record?.status==='uncertain'?'Connection uncertain':record?.status==='failed'?'Connection failed':record?.status==='creating'?'Creating chat':enabled&&['idle','connected','offline'].includes(record.status)?'Host offline':enabled?'Waiting for host':managed?'Not connected':'Waiting for host';status.dataset.tone=ready?'ready':terminal||info.metered?'neutral':'waiting';
      detail.textContent=['failed','uncertain'].includes(record?.status)?record.detail||'Check the host before continuing.':'';scope.textContent=record?.workspacePath?'Folder: '+record.workspacePath:'';heartbeat.textContent=record?.lastHeartbeatUtc?'Last seen: '+date(record.lastHeartbeatUtc):'';metadata.hidden=!record?.connectionId&&!record?.nativeId;nativeId.textContent=record?.connectionId||record?.nativeId||'';
      role.hidden=!h;role.textContent=participant?.role?'Proposed role: '+participant.role:'No role proposed yet';const accepted=participant?.acceptedRevision===h?.revision&&Boolean(h),hasReply=Boolean(participant?.role||participant?.contribution||participant?.discussionCount);agreement.textContent=accepted?'Accepted revision '+h.revision:hasReply?'Replied · agreement pending':'Awaiting reply';agreement.dataset.tone=accepted?'accepted':'neutral';const receipt=h&&route?.lastDelivery&&route.lastDelivery.revision===h.revision&&route.lastDelivery.mode!=='antigravity-approved'?route.lastDelivery:null;receiptText.hidden=!receipt;receiptText.textContent=receipt?planningDeliveryLabel(receipt):'';history.textContent=terminal?'This huddle is closed.':participant?.lastActiveUtc?'Last reply: '+date(participant.lastActiveUtc):'';earlier.textContent=participant?.acceptedRevision!=null&&!accepted?'Accepted an earlier revision; current revision '+h.revision+' still needs acceptance.':'';remaining.textContent=Number.isFinite(participant?.remainingContributions)?participant.remainingContributions+' participant contributions remaining':'';manual.hidden=!h||info.metered||terminal;if(h&&project&&participant)invitation.textContent=planningInvitation(project,h,participant);
    };
    async function decide(enabled){if(busy)return;busy=true;pendingWrites++;mutation++;connect.disabled=disconnect.disabled=true;error.textContent='';try{const value=await api('/projects/'+encodeURIComponent(projectId)+'/planning-connections/'+encodeURIComponent(info.agentId),{method:'PUT',body:JSON.stringify({enabled})});if(current()){render(value);onChange()}}catch(failure){if(current())error.textContent=failure.message}finally{busy=false;pendingWrites--;mutation++;if(current())render(record)}}
    connect.onclick=()=>decide(true);disconnect.onclick=()=>decide(false);copy.onclick=async()=>{if(!snapshot||!project)return;try{await navigator.clipboard.writeText(planningInvitation(project,snapshot.huddle,snapshot.huddle.participants.find(item=>item.agentId===info.agentId)));notice('Invitation copied for '+name+'. Copying does not deliver it.')}catch{notice('Open Invitation text and copy it manually.')}};rows.set(info.agentId,{row,render,getRecord:()=>record});render(null);
  }
  function setSelected(ids){let visible=0;for(const [id,entry] of rows){entry.row.hidden=!ids.includes(id);if(!entry.row.hidden)visible++}emptyNote.hidden=visible>0;}
  function updateHuddle(value,projectValue){snapshot=value;project=projectValue;setSelected(value.huddle.participants.map(item=>item.agentId));for(const entry of rows.values())entry.render(entry.getRecord())}
  async function refresh(){if(!current()||!workspaceIsVisible()||pendingWrites)return;if(flight)return flight;const stamp=mutation;flight=(async()=>{try{const result=await api('/projects/'+encodeURIComponent(projectId)+'/planning-connections');if(current()&&stamp===mutation){connectionsLoaded=true;note.textContent='';for(const [id,entry] of rows)entry.render((result.items||[]).find(item=>item.agentId===id));onChange()}}catch(error){if(current())note.textContent='Could not check planning connections. '+error.message}})().finally(()=>flight=null);return flight}
  async function poll(){if(!current())return;await refresh();if(current())timer=setTimeout(poll,3000)}
  const hasRecord=id=>Boolean(rows.get(id)?.getRecord());
  if(autoPoll)setTimeout(poll,3000);refresh();return {element,setSelected,refresh,updateHuddle,hasRecord};
}

function planningProjectFolder(projectId,initial,onChange=()=>{},starting=true) {
  const section=node('section',undefined,'planning-project-folder'),label=node('label','Project folder (optional)'),input=node('input'),actions=node('div',undefined,'planning-participant-actions'),save=node('button','Save project folder'),clear=node('button','Clear saved folder'),status=node('p',undefined,'help');
  input.setAttribute('aria-label','Project folder (optional)');input.placeholder='Absolute folder path';input.value=initial||'';label.append(input);save.type=clear.type='button';let saved=initial||'',flight=null,busy=false;
  append(actions,save,clear);append(section,label,node('p','Default folder for new work chats.'+(starting?' Saved when the huddle starts.':''),'help'),actions,status);
  const update=()=>{save.disabled=busy;clear.disabled=busy||!saved;status.textContent=busy?'Saving project folder…':input.value.trim()===saved?(saved?'Saved project folder.':'No shared folder saved.'):starting?'Unsaved folder · saved when you start the huddle.':'Unsaved folder · choose Save project folder.'};input.oninput=()=>{onChange(input.value.trim());update()};
  async function persist(value=input.value.trim()){if(flight)await flight;if(value===saved)return;const draftBefore=input.value.trim();busy=true;update();flight=(async()=>{const result=await api('/projects/'+encodeURIComponent(projectId)+'/working-folder',{method:'PUT',body:JSON.stringify({workspacePath:value||null})});saved=result.workspacePath||'';if(input.value.trim()!==draftBefore)throw new Error('The folder draft changed while saving. Review it and save or start again.');input.value=saved;onChange(saved)})();try{await flight}finally{flight=null;busy=false;update()}}
  save.onclick=async()=>{if(busy)return;try{await persist();notice('Project folder saved. Existing destinations are unchanged.')}catch(error){notice(error.message)}};
  clear.onclick=async()=>{if(busy)return;try{await persist('');notice('Saved project folder cleared. Existing destinations are unchanged.')}catch(error){notice(error.message)}};update();
  return {element:section,input,persist};
}
function planningDestinationEditor(participant,hosts,project,huddleId,oneOff=false) {
  const box=node('section',undefined,'planning-destination-editor'),name=participant.displayName||participant.agentId,hostLabel=node('label','Work host for '+name),host=node('select');
  const none=node('option','Choose later');none.value='';host.append(none);
  host.setAttribute('aria-label','Work host for '+name);
  const compatible=planningNativeHostId(participant),available=hosts.items.filter(item=>item.host===compatible);
  available.forEach(item=>{const option=node('option',item.label+(item.available?'':' · unavailable'));option.value=item.host;option.disabled=!item.available;host.append(option)});hostLabel.append(host);
  const controls=node('div');controls.hidden=true;const detail=node('p',undefined,'help'),modeLabel=node('label','Conversation choice'),mode=node('select'),placeholder=node('option','Choose new or existing');placeholder.value='';mode.append(placeholder);
  for(const [value,text] of [['new','Start a new chat'],['existing','Use an existing chat']]){const option=node('option',text);option.value=value;mode.append(option)}modeLabel.append(mode);
  const idLabel=node('label','Existing native conversation ID (UUID)'),nativeId=node('input');nativeId.placeholder='xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx';idLabel.append(nativeId);idLabel.hidden=true;
  mode.setAttribute('aria-label','Conversation choice for '+name);nativeId.setAttribute('aria-label','Existing native conversation ID for '+name);
  let sharedFolder=project.workspacePath||'',selectionEpoch=0,clearBrowse=()=>{};
  const pathLabel=node('label','Folder scope (absolute path)'),workspacePath=node('input'),overrideLabel=node('label',undefined,'remember'),override=node('input');override.type='checkbox';append(overrideLabel,override,node('span','Use a different folder for '+name));workspacePath.placeholder='Set the project folder above, or choose a different folder';workspacePath.value=sharedFolder;workspacePath.readOnly=true;pathLabel.append(workspacePath);
  workspacePath.setAttribute('aria-label','Folder scope for '+name);
  const editsLabel=node('label',undefined,'remember'),allowEdits=node('input');allowEdits.type='checkbox';editsLabel.hidden=true;append(editsLabel,allowEdits,node('span','Allow edits in this folder'));
  const futureLabel=node('label',undefined,'remember'),future=node('input');future.type='checkbox';append(futureLabel,future,node('span','Use this destination for future huddles in this project'));const futureHelp=node('p','Applies to future huddles in this project.','help');
  futureLabel.hidden=futureHelp.hidden=oneOff;
  const scope=node('p','','help');const invalidateFolder=()=>{selectionEpoch++;allowEdits.checked=false;clearBrowse();scope.textContent='Folder scope: "'+workspacePath.value+'". Native permissions still apply.';if(typeof Event!=='undefined')box.dispatchEvent?.(new Event('input',{bubbles:true}))};workspacePath.oninput=invalidateFolder;override.onchange=()=>{workspacePath.readOnly=!override.checked;if(!override.checked)workspacePath.value=sharedFolder;invalidateFolder()};nativeId.oninput=()=>allowEdits.checked=false;
  host.onchange=()=>{selectionEpoch++;clearBrowse();controls.hidden=!host.value;mode.value='';idLabel.hidden=true;allowEdits.checked=false;const capability=available.find(item=>item.host===host.value);editsLabel.hidden=!capability?.canRequestWorkspaceEdits;if(capability){detail.textContent=capability.detail||'Review this host’s supported desktop and CLI capabilities before choosing.';for(const option of mode.options){if(option.value==='new')option.disabled=!capability.canCreate;if(option.value==='existing')option.disabled=!capability.canResume}}};mode.onchange=()=>{selectionEpoch++;clearBrowse();allowEdits.checked=false;idLabel.hidden=mode.value!=='existing'};
  {
    const browse=node('button','Find native conversations in this folder'),found=node('select'),browseNote=node('p','Choose a chat by its title or enter its ID.','help');
    browse.type='button';found.hidden=true;found.setAttribute('aria-label','Matching native conversations for '+name);
    let choices=[];
    clearBrowse=()=>{choices=[];found.replaceChildren();found.hidden=true;browseNote.textContent='Choose a chat by its title or enter its ID.'};
    browse.onclick=async()=>{
      if(!host.value||mode.value!=='existing'||!workspacePath.value.trim()){notice('Choose a host and folder first.');return}
      browse.disabled=true;clearBrowse();const epoch=selectionEpoch,base='/projects/'+encodeURIComponent(project.projectId);
      try{
        const result=huddleId
          ?await api(base+'/huddles/'+encodeURIComponent(huddleId)+'/native-chats/'+encodeURIComponent(participant.agentId)+'?host='+encodeURIComponent(host.value)+'&workspacePath='+encodeURIComponent(workspacePath.value.trim()))
          :await api(base+'/host-projects/'+encodeURIComponent(host.value)+'/chats');
        if(epoch!==selectionEpoch)return;
        if(!huddleId&&result.workspacePath!==workspacePath.value.trim()){browseNote.textContent='Save this folder on the project before looking up chats, or enter a verified conversation ID.';return}
        choices=result.items||[];
        const choose=node('option','Choose a conversation');choose.value='';found.append(choose);
        for(const item of choices){
          const title=item.title||item.label||'Untitled chat',summary=item.summary||item.preview;
          const option=node('option',title+(summary?' · '+summary.slice(0,100):'')+' · '+item.nativeId.slice(0,8));option.value=item.nativeId;found.append(option);
        }
        found.hidden=!choices.length;browseNote.textContent=choices.length?'Choose a conversation for the approved handoff.':'No matching chats found in this folder.';
      }catch(error){notice(error.message)}finally{browse.disabled=false}
    };
    found.onchange=()=>{
      const item=choices.find(c=>c.nativeId===found.value);if(!item)return;
      nativeId.value=item.nativeId;browseNote.textContent=item.summary||(item.preview?'Preview: '+item.preview:'Selected '+(item.title||item.label||item.nativeId));
      allowEdits.checked=false;box.dispatchEvent(new Event('input',{bubbles:true}));
    };
    append(idLabel,browse,found,browseNote);
  }
  append(controls,detail,modeLabel,idLabel,overrideLabel,pathLabel,scope,editsLabel,futureLabel,futureHelp);
  append(box,hostLabel,controls);if(!available.length)box.append(node('p','No work host configured.','help'));if(compatible==='antigravity'&&!available.some(item=>item.available))box.append(node('p','To hand off approved work, connect Antigravity to this project folder.','help'));
  let fingerprint='',requestId='';
  return {element:box,setSharedFolder(value){sharedFolder=value||'';if(!override.checked&&workspacePath.value!==sharedFolder){workspacePath.value=sharedFolder;invalidateFolder()}},read(){if(!host.value)return null;const capability=available.find(item=>item.host===host.value);if(!capability?.available||!['new','existing'].includes(mode.value)||(mode.value==='new'&&!capability.canCreate)||(mode.value==='existing'&&!capability.canResume))throw new Error('Choose a supported native destination and conversation mode for '+name+'.');const folder=workspacePath.value.trim();if(!folder||!(/^(?:[A-Za-z]:[\\/]|\/|\\\\)/.test(folder)))throw new Error('Enter an absolute folder scope for '+name+'.');if(mode.value==='existing'&&!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(nativeId.value.trim()))throw new Error('Paste the native conversation UUID for '+name+'.');const value={host:host.value,mode:mode.value,workspacePath:folder,allowWorkspaceEdits:Boolean(capability.canRequestWorkspaceEdits&&allowEdits.checked)};if(future.checked&&!oneOff)value.useForFutureHuddles=true;if(mode.value==='existing')value.nativeId=nativeId.value.trim();const serialized=JSON.stringify(value);if(serialized!==fingerprint){fingerprint=serialized;requestId=crypto.randomUUID()}return {...value,requestId}}}
}

async function planningApplyPendingDestinations(projectId,huddleId) {
  const pending=planningPendingDestinations.get(huddleId);if(!pending)return;
  for(const [agentId,entry] of pending){if(entry.saved)continue;try{entry.result=await api('/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId)+'/destinations/'+encodeURIComponent(agentId),{method:'POST',body:JSON.stringify(entry.payload)});entry.saved=true;entry.error=null}catch(error){entry.error=error.message}}
}

async function renderProjectPlanningHuddles(projectId,version,mount) {
  const section=node('section',undefined,'project-planning-huddles'),top=node('div',undefined,'connected-chat-section-head');
  const title=node('h3','Threads');append(top,title);const existing=node('a','Use an existing chat…','planning-secondary');existing.href=fragment('project',projectId,'connect-chats');
  const list=node('div',undefined,'list-section');append(section,top,list,existing);mount.append(section);let inFlight=null;
  const current=()=>signedIn&&version===routeVersion&&section.isConnected;
  async function refresh(){if(!current()||!workspaceIsVisible())return;if(inFlight)return inFlight;
    inFlight=(async()=>{const result=await api('/projects/'+encodeURIComponent(projectId)+'/huddles');if(!current())return;
      title.textContent=result.items.length===1?'1 thread':result.items.length+' threads';
      workspaceReconcileRows(list,result.items,item=>(item.huddle||item).huddleId,()=>{const row=node('section',undefined,'planning-project-row'),link=node('a',undefined,'conversation-row'),text=node('div');append(text,node('h3'),node('small',undefined,'meta'));append(link,text,node('span',undefined,'tag'));append(row,link);return row},
        (row,item)=>{const h=item.huddle||item,link=row.children[0];link.href=fragment('project',projectId,'huddle',h.huddleId);link.children[0].children[0].textContent=workspaceThreadHeading(h);
          const names=(h.participants||h.agentIds||[]).map(p=>typeof p==='string'?p:p.displayName||p.agentId).filter(Boolean).map(id=>({codex:'Codex',carbon:'Carbon',claude:'Claude',gemini:'Gemini'})[id]||id);
          link.children[0].children[1].textContent=names.join(' · ');link.children[1].textContent=planningStateLabel(h.state);},
        'No threads yet. Create one to bring participants together around a goal.');
    })().finally(()=>inFlight=null);return inFlight;
  }
  workspaceSetProjectListUpdater(refresh);try{await refresh()}catch(error){if(current()&&!list.children.length)empty(list,error.message)}
}

async function startPlanningHuddlePage(initialProjectId,version) {
  const [projects,participants,nativeHosts]=await Promise.all([
    initialProjectId ? api('/projects/'+encodeURIComponent(initialProjectId)).then(project=>({items:[project]})) : api('/projects?offset=0&limit=30'),
    api('/planning-participants'),api('/native-hosts').catch(()=>({items:[]}))
  ]);
  if(version!==routeVersion)return;
  if(initialProjectId){const back=node('a','← '+projects.items[0].name,'breadcrumb');back.href=fragment('project',initialProjectId);view.append(back)}
  view.append(heading('New thread','Give your participants a goal to plan together.',null));
  const projectField=node('div'),projectLabel=node('label','Project'),picker=node('select'),placeholder=node('option','Choose a project');
  picker.id='huddle-project';picker.required=true;projectLabel.setAttribute('for',picker.id);
  placeholder.value='';picker.append(placeholder);append(projectField,projectLabel,picker);
  const choices=new Map();
  function addProject(project){if(choices.has(project.projectId))return;choices.set(project.projectId,project);const option=node('option',project.name);option.value=project.projectId;picker.append(option)}
  projects.items.forEach(addProject);
  let projectId=null,selectionVersion=0,folderSettings=null,planningConnections=null,configured=false,overrideChanged=false,sharedFolderChanged=false,savedDestinations=[],activePolicy=null;
  const changes=node('details',undefined,'planning-start-changes'),setup=node('div'),summary=node('p',undefined,'help');changes.open=true;append(changes,node('summary','Change for this huddle'),setup);
  const scopeKey=item=>JSON.stringify([item.agentId,item.host,item.workspacePath,item.mode,item.nativeId||null,Boolean(item.allowWorkspaceEdits)]);
  const clearName=item=>item.agentId?.toLowerCase()==='carbon'?'Carbon':item.displayName||item.agentId;
  function automaticApprovalApplies(){
    const selected=selectedParticipants();
    return Boolean(activePolicy?.enabled&&!overrideChanged&&selected.length===activePolicy.participants?.length&&
      activePolicy.participants.every(item=>selected.some(p=>p.agentId===item.agentId)&&savedDestinations.some(saved=>scopeKey(saved)===scopeKey(item))));
  }
  function updateSummary(){
    const names=selectedParticipants().map(clearName).sort();
    goalText.textContent=configured?'What should '+(names.length===2?names.join(' and '):names.join(', ')||'this thread')+' work on?':'What should this thread achieve?';
    const scopes=selectedParticipants().map(p=>savedDestinations.find(d=>d.agentId===p.agentId)?.workspacePath).filter(Boolean);
    const folders=overrideChanged?folderSettings?.input.value:[...new Set(scopes)].join(', ')||folderSettings?.input.value;
    const unavailable = selectedParticipants().flatMap(participant => {
      const destination = savedDestinations.find(item => item.agentId === participant.agentId);
      if (!destination || overrideChanged) return [];
      const host = nativeHosts.items.find(item => item.host === destination.host);
      return host?.available && (destination.mode === 'new' ? host.canCreate : host.canResume) ? [] : [nativeHostName(destination.host)];
    });
    const approval = automaticApprovalApplies() ? 'Starts when '+names.join(' and ')+' agree' : 'Your approval required';
    summary.textContent = [folders || 'Choose a folder during setup', approval,
      ...unavailable.map(host => host + ' work handoff unavailable')].join(' · ');
  }
  const form=node('form',undefined,'planning-start-form'),goalLabel=node('label'),goalText=node('span','What should this thread achieve?'),goal=node('textarea');goal.required=true;goal.maxLength=8000;goal.placeholder='For example, design a simpler first-run experience and agree on how to test it.';append(goalLabel,goalText,goal);
  const fieldset=node('fieldset',undefined,'planning-participant-picker');fieldset.append(node('legend','Choose 2 or 3 participants'));
  const checks=[];let requestId=crypto.randomUUID();
  const paidBox=node('section',undefined,'planning-budget-setup'),budgetLabel=node('label','Huddle metered planning limit (USD)'),budget=node('input'),paidConsentLabel=node('label',undefined,'remember'),paidConsent=node('input'),paidPolicy=node('p',undefined,'help');
  budget.type='number';budget.min='0.000001';budget.max='25';budget.step='any';budget.placeholder='Enter a USD limit';budgetLabel.append(budget);paidConsent.type='checkbox';append(paidConsentLabel,paidConsent,node('span','I authorize metered planning API calls within this explicit Huddle reservation limit.'));append(paidBox,node('h3','Metered planning · explicit permission required'),budgetLabel,paidPolicy,paidConsentLabel);paidBox.hidden=true;
  const selectedParticipants=()=>participants.items.filter(participant=>checks.some(input=>input.checked&&input.value===participant.agentId));
  const connectOnCreateLabel=node('label',undefined,'remember'),connectOnCreate=node('input'),connectOnCreateText=node('span');
  connectOnCreate.type='checkbox';connectOnCreate.checked=true;connectOnCreateLabel.hidden=true;
  append(connectOnCreateLabel,connectOnCreate,connectOnCreateText);
  const connectionCandidates=()=>selectedParticipants().filter(participant=>participant.canConnectPlanning===true);
  function updateConnectOnCreate(){
    const candidates=projectId?connectionCandidates().filter(participant=>!planningConnections?.hasRecord(participant.agentId)):[];
    connectOnCreateLabel.hidden=!candidates.length;
    connectOnCreateText.textContent=candidates.length?'Connect '+new Intl.ListFormat('en').format(candidates.map(clearName))+' for planning when I create this thread (uses signed-in host accounts)':'';
  }
  const destinationBox=node('details',undefined,'planning-native-destinations'),editors=new Map();destinationBox.hidden=true;append(destinationBox,node('summary','Work setup · WIP (optional)'),node('p','Choose where agents work after approval. Live testing across hosts and operating systems is incomplete.','help'));
  const folderMount=node('div'),connectionsMount=node('div');
  function updateScopeVisibility(){
    const ids=selectedParticipants().filter(item=>!item.metered).map(item=>item.agentId);
    destinationBox.hidden=!folderSettings||!ids.length;
    for(const [id,editor] of editors)editor.element.hidden=!ids.includes(id);
    planningConnections?.setSelected(ids);
    updateConnectOnCreate();
  }
  const updateBudget=()=>{const metered=selectedParticipants().filter(participant=>participant.metered);paidBox.hidden=!metered.length;budget.required=Boolean(metered.length);paidConsent.checked=false;
    paidPolicy.textContent=metered.length?'At most '+participants.maxCalls+' planning calls; output cap '+participants.outputCap+' tokens per call. Conservative per-call allowances: '+metered.map(participant=>(participant.displayName||participant.agentId)+' USD '+participant.maxCallReserveUsd).join('; ')+'. The limit uses configured reservation rates; the provider invoice may differ.':'';
  };
  for(const participant of participants.items){const label=node('label',undefined,'planning-participant-option'),check=node('input');check.type='checkbox';check.value=participant.agentId;checks.push(check);
    const availability=participant.metered?'Metered API':participant.registered?'Registered':'Manual invitation';
    append(label,check,append(node('span'),node('strong',clearName(participant)),node('span',availability,'meta')));fieldset.append(label);
    check.onchange=()=>{requestId=crypto.randomUUID();const selected=checks.filter(input=>input.checked).length;checks.forEach(input=>input.disabled=!input.checked&&selected>=3);overrideChanged=true;updateBudget();updateScopeVisibility();updateSummary()};
  }
  goal.oninput=()=>requestId=crypto.randomUUID();budget.oninput=()=>{requestId=crypto.randomUUID();paidConsent.checked=false};
  const submit=node('button','Create thread','primary');submit.type='submit';submit.disabled=true;
  setup.addEventListener('input',()=>{overrideChanged=true;requestId=crypto.randomUUID();updateSummary()});setup.addEventListener('change',()=>{overrideChanged=true;requestId=crypto.randomUUID();updateSummary()});append(setup,fieldset,folderMount,connectionsMount,paidBox,destinationBox);append(form,projectField,goalLabel,summary,changes,connectOnCreateLabel,submit);view.append(form);
  if(participants.items.length<2)empty(view,'At least two participants must be configured or registered before a huddle can start.');
  const existing=node('a','Use an existing chat instead…','planning-secondary');existing.hidden=true;view.append(existing);
  async function selectProject(id){
    const stamp=++selectionVersion;
    projectId=null;folderSettings=null;planningConnections=null;submit.disabled=true;existing.hidden=true;
    folderMount.replaceChildren();connectionsMount.replaceChildren();
    for(const editor of editors.values())editor.element.remove();
    editors.clear();updateScopeVisibility();requestId=crypto.randomUUID();
    const project=choices.get(id);if(!project)return;
    try{
      const base='/projects/'+encodeURIComponent(id);const [folder,saved,policyResult]=await Promise.all([api(base+'/working-folder'),api(base+'/work-destinations').catch(()=>({items:[]})),api(base+'/auto-approval-policy').catch(()=>({policy:null}))]);
      if(stamp!==selectionVersion||version!==routeVersion)return;
      projectId=id;savedDestinations=saved.items||[];activePolicy=policyResult.policy||null;overrideChanged=false;sharedFolderChanged=false;
      // The project owns the team selection. Transient host availability controls delivery.
      const usable = item => participants.items.some(p => p.agentId === item.agentId && !p.metered)
        && Boolean(item.workspacePath) && (item.mode === 'new' || item.mode === 'existing' && Boolean(item.nativeId));
      const policyMembers=activePolicy?.enabled?activePolicy.participants||[]:[],defaults=savedDestinations.filter(usable),preferred=policyMembers.length>=2&&policyMembers.length<=3&&policyMembers.every(item=>usable(item)&&savedDestinations.some(saved=>scopeKey(saved)===scopeKey(item)))?policyMembers:defaults.length>=2&&defaults.length<=3?defaults:[];
      const wasConfigured=configured;
      configured=preferred.length>=2;
      checks.forEach(check=>{if(configured||wasConfigured)check.checked=preferred.some(item=>item.agentId===check.value);
      check.disabled=!check.checked&&checks.filter(input=>input.checked).length>=3});
      changes.open=!configured;
      projectField.hidden=Boolean(initialProjectId)&&configured;

      for(const participant of participants.items.filter(item=>!item.metered)){
        const editor=planningDestinationEditor({...participant,displayName:clearName(participant)},nativeHosts,{...project,workspacePath:folder.workspacePath||''},null,true);
        editors.set(participant.agentId,editor);destinationBox.append(editor.element);
      }
      if(configured){const label=node('label','Folder for this huddle'),input=node('input');
      input.value=folder.workspacePath||'';
      input.setAttribute('aria-label','Folder for this huddle');
      label.append(input);
      folderSettings={element:label,input,persist:async()=>{}};
      input.oninput=()=>{overrideChanged=true;
      sharedFolderChanged=true;
      for(const editor of editors.values())editor.setSharedFolder(input.value.trim());
      updateSummary()};
      }else folderSettings=planningProjectFolder(id,folder.workspacePath,value=>{overrideChanged=true;
      for(const editor of editors.values())editor.setSharedFolder(value);
      updateSummary()});

      planningConnections=planningConnectionsPanel(id,participants.items,version,true,null,updateConnectOnCreate);
      folderMount.append(folderSettings.element);connectionsMount.append(planningConnections.element);
      updateBudget();updateScopeVisibility();updateSummary();planningConnections.refresh();submit.disabled=participants.items.length<2;
      existing.href=fragment('project',id,'connect-chats');existing.hidden=false;
    }catch(error){
      if(stamp!==selectionVersion||version!==routeVersion)return;
      const retry=node('button','Retry loading project');retry.type='button';retry.onclick=()=>selectProject(id);
      append(folderMount,node('p',error.message,'help'),retry);
    }
  }
  picker.onchange=()=>{paidConsent.checked=false;return selectProject(picker.value)};
  if(initialProjectId||projects.items.length===1&&projects.nextOffset==null){
    picker.value=initialProjectId||projects.items[0].projectId;picker.disabled=Boolean(initialProjectId);
    await selectProject(picker.value);
  }
  let next=projects.nextOffset;
  if(next!=null){
    const more=node('button','More projects');more.type='button';projectField.append(more);
    more.onclick=async()=>{more.disabled=true;try{
      const page=await api('/projects?offset='+next+'&limit=30');if(version!==routeVersion)return;
      page.items.forEach(addProject);next=page.nextOffset;more.hidden=next==null;
    }catch(error){notice(error.message)}finally{more.disabled=false}};
  }
  if(!projects.items.length){
    const useWorkspace=node('button','Use this workspace as the project');useWorkspace.type='button';projectField.append(useWorkspace);
    useWorkspace.onclick=async()=>{useWorkspace.disabled=true;try{
      const project=await api('/workspace-project',{method:'POST',body:'{}'});if(version!==routeVersion)return;
      addProject(project);picker.value=project.projectId;useWorkspace.remove();await selectProject(project.projectId);
    }catch(error){notice(error.message);useWorkspace.disabled=false}};
  }
  form.onsubmit=async event=>{event.preventDefault();if(!projectId||submit.disabled)return;const agentIds=checks.filter(input=>input.checked).map(input=>input.value);if(!goal.value.trim()||agentIds.length<2||agentIds.length>3){notice('Enter a goal and choose exactly two or three participants.');return}submit.disabled=true;
    const metered=selectedParticipants().some(participant=>participant.metered),planningBudgetUsd=Number(budget.value);if(metered&&(!participants.maxCalls||!participants.outputCap||!Number.isFinite(planningBudgetUsd)||planningBudgetUsd<=0||!paidConsent.checked)){notice('Review the metered call/output caps, enter a positive USD limit and explicitly authorize it.');submit.disabled=false;return}
    picker.disabled=true;
    const base='/projects/'+encodeURIComponent(projectId),connect=connectOnCreate.checked?connectionCandidates().filter(participant=>!planningConnections?.hasRecord(participant.agentId)):[];
    try{if(sharedFolderChanged){const path=folderSettings.input.value.trim();
      if(!path||!(path.startsWith('/')||path.startsWith('\\')||/^[A-Za-z]:[\\/]/.test(path)))throw new Error('Enter an absolute folder for this huddle.');
      }const selectedDestinations=new Map();
      for(const id of agentIds){let destination=editors.get(id)?.read();
      const saved=savedDestinations.find(item=>item.agentId===id);
      if(!destination&&configured&&saved&&sharedFolderChanged&&folderSettings.input.value.trim()!==saved.workspacePath)destination={host:saved.host,mode:saved.mode,nativeId:saved.nativeId||null,workspacePath:folderSettings.input.value.trim(),allowWorkspaceEdits:false,requestId:crypto.randomUUID()};
      if(destination)selectedDestinations.set(id,{payload:destination,saved:false})}await folderSettings.persist();
      for(const [id,entry] of selectedDestinations)entry.payload=editors.get(id).read()||entry.payload;
      const payload={goal:goal.value.trim(),agentIds,requestId};
      if(!automaticApprovalApplies()||selectedDestinations.size)payload.requireManualApproval=true;
      if(metered)payload.planningBudgetUsd=planningBudgetUsd;
      if(connect.length){
        const connections=await api(base+'/planning-connections');
        for(const participant of connect){
          if(version!==routeVersion)return;
          if(connections.items.some(item=>item.agentId===participant.agentId))continue;
          try{await api(base+'/planning-connections/'+encodeURIComponent(participant.agentId),{method:'PUT',body:JSON.stringify({enabled:true,onlyIfMissing:true})})}
          catch(error){throw new Error('Could not connect '+clearName(participant)+' for planning. '+error.message+' Retry or turn off automatic connection to create the thread.')}
        }
      }
      if(version!==routeVersion)return;
      const result=await api(base+'/huddles',{method:'POST',body:JSON.stringify(payload)});
      const h=result.huddle||result;
      if(selectedDestinations.size){planningPendingDestinations.set(h.huddleId,selectedDestinations);
      await planningApplyPendingDestinations(projectId,h.huddleId)}if(version!==routeVersion)return;
      notice('Thread created.');
      location.hash=fragment('project',projectId,'huddle',h.huddleId)}catch(error){notice(error.message);
      planningConnections?.refresh();
      submit.disabled=false;
      picker.disabled=Boolean(initialProjectId)}
  };
}
function planningStateLabel(state){return ({Planning:'Negotiating the plan',Approved:'Plan approved',Stopped:'Thread stopped',Expired:'Planning window expired',Revoked:'Permission revoked',ChangesRequested:'Changes requested'})[state]||state||'Planning'}

function planningHandoffNotice(nameFor) {
  const element = node('div', undefined, 'planning-handoff-notice');
  element.setAttribute('role', 'status');
  element.setAttribute('aria-live', 'polite');
  element.hidden = true;
  const labels = {
    'starting-host': 'Starting Antigravity',
    'waiting-for-bridge': 'Waiting for the Antigravity work bridge',
    'blocked-host-install': 'Antigravity installation needed',
    'waiting-for-host': 'Waiting for Antigravity',
    'waiting-for-binding': 'Waiting for the selected chat'
  };
  let previous = '';
  function render(destinations, revision) {
    const rows = destinations.filter(item => revision && item.host === 'antigravity' &&
      item.recoveryRevision === revision && labels[item.status]);
    const signature = JSON.stringify(rows.map(item => [item.agentId, item.status, item.detail]));
    if (signature === previous) return;
    previous = signature;
    element.replaceChildren();
    element.hidden = !rows.length;
    for (const item of rows) {
      const row = node('div');
      append(row, node('strong', nameFor(item.agentId) + ' · ' + labels[item.status]));
      if (item.detail) row.append(node('p', item.detail, 'help'));
      element.append(row);
    }
  }
  return {element, render};
}

function planningApprovalRecord(revision,base,names,context,transcript,updateUrl) {
  const row=node('details',undefined,'thread-work-record'),content=node('div');
  const approval=node('summary');
  append(row,approval,content);
  row.updateSummary=record=>{
    const by=record.approvedBy?' by '+record.approvedBy:'';
    const policy=record.approvalSource==='project-standing-policy'?' through project settings':'';
    const count=record.progressCount;
    approval.textContent='Approved'+by+policy+' · '+date(record.approvedAtUtc)+' · '+count+' progress update'+(count===1?'':'s');
  };
  const name=id=>threadName(id,names.get(id)?.displayName);
  let flight=null,last='',showReceipts=false;
  async function refresh(){
    if(!row.open||!row.parentElement?.parentElement?.open||!context().current)return;
    if(flight)return flight;
    flight=(async()=>{
      try{
        if(!content.children.length)content.append(node('p','Loading approval and progress…','meta'));
        const [record,receipts]=await Promise.all([api(base+'/work/'+revision),api(base+'/deliveries').catch(()=>null)]);
        if(!row.open||!context().current||!row.isConnected)return;
        const {snapshot,destinations}=context();
        const deliveries=(receipts?.items||[]).filter(r=>r.revision===revision);
        const wakes=(snapshot.planningDeliveries||[]).filter(r=>r.mode==='antigravity-approved'&&r.revision===revision);
        const routes=destinations.filter(r=>r.dispatchedRevision===revision);
        const key=JSON.stringify([record,deliveries,wakes,routes,Boolean(receipts)]);
        if(key===last)return;
        content.replaceChildren(node('p','Approved plan · version '+revision,'meta'),node('strong',record.goal));
        if(record.ownerFeedback)content.append(field('Requested changes',record.ownerFeedback));
        for(const p of record.participants)
          content.append(append(node('p',undefined,'thread-assignment'),node('strong',name(p.agentId)),node('span',[p.role,p.contribution].filter(Boolean).join(' · '))));
        if(record.events.some(e=>e.kind==='work.progress')){
          const jump=node('a','Jump to first update');jump.href=updateUrl;
          jump.onclick=event=>{
            if(event.ctrlKey||event.metaKey||event.shiftKey||event.altKey)return;
            if(transcript.jumpToUpdate(revision))event.preventDefault();
          };
          content.append(jump);
        }
        if(deliveries.length||wakes.length||routes.length||!receipts){
          const host=node('details');host.open=showReceipts;
          host.ontoggle=()=>{if(host.isConnected)showReceipts=host.open};
          host.append(node('summary','Delivery details'));
          for(const r of deliveries)host.append(node('p',name(r.agentId)+' · Native delivery: '+r.status+(r.detail?' · '+r.detail:'')));
          for(const r of wakes)host.append(node('p',name(r.agentId)+' · Approval handoff: '+r.status));
          for(const r of routes)host.append(node('p',name(r.agentId)+' · Native destination: '+r.status+(r.detail?' · '+r.detail:'')));
          if(!receipts)host.append(node('p','Delivery history is unavailable.','meta'));
          content.append(host);
        }
        last=key;
      }catch(error){
        last='';
        const retry=node('button','Retry');retry.type='button';retry.onclick=refresh;
        content.replaceChildren(node('p',error.message,'help'),retry);
      }
    })().finally(()=>flight=null);
    return flight;
  }
  row.ontoggle=refresh;
  row.refreshRecord=refresh;
  return row;
}

function planningInvitation(project,huddle,participant) {
  return 'Join this Huddle planning thread using huddle_plan_read with the Huddle ID below. Read the current shared plan and discussion before replying. Use huddle_plan_discuss to discuss, huddle_plan_role to propose your role and contribution against the current expectedRevision, and huddle_plan_accept to accept that exact revision. Re-read after every revision change. Discuss with the other participants, propose your own role and contribution, and explicitly accept the exact current revision only when you agree. Do not claim a reply was delivered until it is recorded, and do not begin work before the owner approves the joint plan.\n\nProject: '+project.name+'\nProject ID: '+project.projectId+'\nHuddle ID: '+huddle.huddleId+'\nYour agent ID: '+participant.agentId+'\nCurrent revision: '+huddle.revision+'\nGoal: '+huddle.goal;
}
function planningEventData(event) {
  try { return JSON.parse(event.dataJson || 'null'); } catch { return null; }
}
function planDecisionSummary(huddle, events, names) {
  const approval = events.find(e => e.kind === 'work.approved' && e.revision === huddle.revision);
  let decision;
  if (approval) {
    const source = planningEventData(approval)?.approvalSource;
    decision = source === 'project-standing-policy' ? 'Automatically approved by project settings.'
      : approval.actorKind === 'Owner' ? 'You approved this plan.' : 'Plan approved.';
    if (!huddle.workAuthorized) decision += ' Work authorization ended.';
  } else if (huddle.state === 'Expired') decision = 'Planning expired.';
  else if (huddle.state === 'Stopped') decision = 'Thread stopped.';
  else if (huddle.state === 'Revoked') decision = 'Approval revoked.';
  else if (huddle.workAuthorized) decision = 'Plan approved.';
  else if (huddle.allAccepted && huddle.allRolesProposed) decision = 'Ready for your approval.';
  else if (huddle.state === 'ChangesRequested') decision = 'Waiting for a revised plan.';
  else if (!huddle.allRolesProposed) {
    const hasProposal = p => Boolean(p.role && p.contribution);
    const name = p => threadName(p.agentId, names.get(p.agentId)?.displayName);
    const missing = huddle.participants.filter(p => !hasProposal(p)).map(name);
    if (!missing.length || missing.length === huddle.participants.length) return 'Waiting for proposals.';
    const format = new Intl.ListFormat('en');
    const agreed = huddle.participants.filter(p => hasProposal(p) && p.acceptedRevision === huddle.revision).map(name);
    const waiting = missing.length === 1 ? 'Waiting for ' + missing[0] + '’s proposal.' : 'Waiting for ' + format.format(missing) + ' to propose.';
    decision = agreed.length ? format.format(agreed) + ' agreed. ' + waiting : waiting;
  }
  else {
    const pending = huddle.participants.filter(p => p.acceptedRevision !== huddle.revision)
      .map(p => threadName(p.agentId, names.get(p.agentId)?.displayName));
    decision = pending.length ? 'Waiting for ' + new Intl.ListFormat('en').format(pending) + ' to agree.' : 'Waiting for agreement.';
  }
  return decision;
}
function planningTranscript(names) {
  const box=node('div',undefined,'planning-shared-transcript');
  box.tabIndex=0;box.setAttribute('role','region');box.setAttribute('aria-label','Conversation');
  const jump=node('button','New messages ↓','planning-transcript-jump');
  jump.type='button';jump.hidden=true;
  const details=node('details',undefined,'planning-transcript-details'),raw=node('pre');
  const technical=node('details');append(technical,node('summary','Technical events'),raw);
  append(details,node('summary','Approval history'),technical);
  const clock=new Intl.DateTimeFormat(undefined,{hour:'2-digit',minute:'2-digit'});
  const atBottom=()=>box.scrollHeight-box.clientHeight-box.scrollTop<=4;
  const records=node('div');details.insertBefore(records,technical);
  let shown=[],history=[],unread=0,followLatest=true;
  const isWork=e=>e.kind==='work.progress'||e.kind==='work.native_reply';
  function messageText(event){
    if(event.kind==='plan.role_proposed')return event.message||planningEventData(event)?.roles?.find(p=>p.agentId===event.actorId)?.contribution;
    if(event.actorKind==='Agent'||isWork(event)||['agent.discuss','planning.discussion','plan.changes_requested'].includes(event.kind))return event.message;
  }
  function clearUnread(){unread=0;jump.hidden=true}
  function showLatest(){clearUnread();box.scrollTop=box.scrollHeight;followLatest=true}
  jump.onclick=()=>{showLatest();box.focus()};
  box.onscroll=()=>{followLatest=atBottom();if(followLatest)clearUnread()};
  const resize=typeof ResizeObserver==='undefined'?null:new ResizeObserver(()=>{
    if(followLatest)showLatest();
  });
  resize?.observe(box);
  function activity(){raw.textContent=details.open&&technical.open?history.map(e=>[date(e.createdAtUtc),e.actorId,e.kind,'version '+e.revision].join('  ')).join('\n'):''}
  technical.ontoggle=activity;
  details.ontoggle=()=>{activity();if(details.open)for(const record of records.children)record.refreshRecord()};
  function row(e){
    const stamp=new Date(e.createdAtUtc),valid=Number.isFinite(stamp.getTime());
    const time=node('time',valid?clock.format(stamp):'');
    if(valid){time.dateTime=stamp.toISOString();time.title=date(e.createdAtUtc)}
    const message=node('span',messageText(e));
    if(isWork(e)){
      const label=node('small',(e.kind==='work.progress'?'Progress':'Work reply')+' · version '+e.revision,'thread-event-version');
      message.replaceChildren(label,node('span',e.message));
    }
    return append(node('div',undefined,'planning-transcript-line'),time,node('strong',threadName(e.actorId,names.get(e.actorId)?.displayName)),message);
  }
  function render(events){
    history=events;
    events=events.filter(messageText);
    // The server returns immutable events in sequence order. Append to preserve text selections and scroll position.
    const key=e=>e.eventId??e.sequence??JSON.stringify(e);
    let offset=shown.length;
    const following=!offset||atBottom(),previousTop=box.scrollTop;
    details.hidden=records.children.length===0;
    if(details.open)activity();
    if(!offset||events.length<offset||shown.some((e,i)=>key(e)!==key(events[i]))){
      box.replaceChildren();offset=0;clearUnread();
    }
    if(!events.length){box.append(node('span','Waiting for the first message.','meta'))}
    for(const e of events.slice(offset))box.append(row(e));
    const added=events.length-offset;
    if(following)showLatest();
    else if(added){box.scrollTop=previousTop;unread+=added;jump.textContent=unread+' new message'+(unread===1?'':'s')+' ↓';jump.hidden=false}
    shown=events;
  }
  const header=node('h3','Conversation');
  function jumpToUpdate(revision){
    const index=shown.findIndex(e=>e.kind==='work.progress'&&e.revision===revision);
    if(index<0)return false;
    followLatest=false;
    const target=box.children[index];target.tabIndex=-1;
    target.focus({preventScroll:true});
    target.scrollIntoView({block:'start'});
    return true;
  }
  return {element:append(node('section',undefined,'planning-transcript-panel'),header,box,jump,details),records,log:details,render,jumpToUpdate,disconnect:()=>resize?.disconnect()};
}
async function planningHuddlePage(projectId,huddleId,version,openedRevision=null,openUpdate=false) {
  planningRefreshCleanup();planningRefreshCleanup=()=>{};
  const [project,catalog,snapshot,nativeHosts,destinations,workingFolder]=await Promise.all([api('/projects/'+encodeURIComponent(projectId)),api('/planning-participants'),api('/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId)),api('/native-hosts').catch(()=>({items:[]})),api('/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId)+'/destinations').catch(()=>({items:[]})),api('/projects/'+encodeURIComponent(projectId)+'/working-folder')]);if(version!==routeVersion)return;
  const planningConnections=planningConnectionsPanel(projectId,snapshot.huddle.participants.map(participant=>catalog.items.find(item=>item.agentId===participant.agentId)||{agentId:participant.agentId}),version,false,huddleId);planningConnections.setSelected(snapshot.huddle.participants.map(item=>item.agentId));
  const names=new Map(catalog.items.map(item=>[item.agentId,{...item,displayName:threadName(item.agentId,item.displayName)}])),back=node('a','← '+project.name,'breadcrumb');back.href=fragment('project',projectId);
  const parent=node('nav',undefined,'project-trail');parent.setAttribute('aria-label','Parent project');
  back.textContent=project.name;append(parent,node('span','Project'),back);
  const threadHeading=heading('','',refresh);const goalBox=node('section',undefined,'thread-goal');append(goalBox,node('strong','Goal','field-label'),threadHeading);append(view,parent,goalBox);
  nativeProjectStartupLinks(projectId,version,goalBox);
  const main=node('div',undefined,'conversation-main'),rail=node('aside',undefined,'planning-decision-rail'),layout=node('div',undefined,'planning-huddle-layout');
  const assignment=node('p',snapshot.huddle.goal,'assignment-text'),fullGoal=node('details');append(fullGoal,node('summary','Full request'),assignment);goalBox.append(fullGoal);
  const titleLabel=node('label','Thread title'),titleInput=node('input'),saveTitle=node('button','Save title');
  titleInput.maxLength=120;titleLabel.append(titleInput);saveTitle.type='button';
  append(fullGoal,titleLabel,saveTitle,trashButton(projectId,huddleId,snapshot.huddle.title||snapshot.huddle.goal));
  saveTitle.onclick=async()=>{
    const title=titleInput.value.trim();
    if(!title)return;
    saveTitle.disabled=true;
    try {
      await api('/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId)+'/title',{
        method:'PUT',body:JSON.stringify({title,expectedRevision:current.huddle.revision})});
      if(stillCurrent()){await refresh();fullGoal.open=false}
    }catch(error){notice(error.message)}finally{saveTitle.disabled=false}
  };
  const handoff=planningHandoffNotice(id=>names.get(id)?.displayName||id);
  const planBox=node('section',undefined,'planning-joint-plan'),transcript=planningTranscript(names);
  const planTitle=node('h3'),planStatus=node('p',undefined,'plan-decision-summary'),roles=node('div');
  append(planBox,planTitle,roles,planStatus,handoff.element);
  const destinationBox=node('details',undefined,'planning-native-destinations'),destinationStatuses=node('div'),workStatus=node('span',undefined,'work-setup-status');
  append(destinationBox,append(node('summary'),node('strong','Work handoff'),workStatus),node('p','Choose a chat to receive the approved plan.','help'),destinationStatuses);
  append(main,planningConnections.element,planBox,transcript.element);append(layout,main);planBox.append(rail);view.append(layout);planningConnections.refresh();
  const budgetBox=node('section',undefined,'planning-budget-status'),reviewNote=node('p',undefined,'help'),reviewRevision=node('button','Review latest revision'),reasonLabel=node('label','What should change?'),reason=node('textarea');reason.maxLength=4000;reasonLabel.append(reason);
  planTitle.id='thread-plan-title';planTitle.tabIndex=-1;rail.setAttribute('aria-labelledby',planTitle.id);planStatus.setAttribute('role','status');
  const approve=node('button','Approve joint plan','primary'),changes=node('button','Send change request'),stop=node('button','Stop thread','danger');for(const button of [approve,changes,stop,reviewRevision])button.type='button';
  stop.title='End planning and revoke work permission';
  const feedbackDetails=node('details',undefined,'planning-decision-disclosure'),feedbackSummary=node('summary','Request changes'),budgetDetails=node('details',undefined,'planning-decision-disclosure'),budgetSummary=node('summary','API budget');
  append(feedbackDetails,feedbackSummary,reasonLabel,changes);append(budgetDetails,budgetSummary,budgetBox);
  const approvalRoutes=node('div',undefined,'help');
  const tools=node('div',undefined,'thread-tools');
  append(rail,approvalRoutes,reviewNote,reviewRevision,approve,feedbackDetails);append(tools,destinationBox,budgetDetails,stop);planBox.append(tools);
  let decisionBusy=false;
  let current=snapshot,reviewedRevision=snapshot.huddle.revision,stopped=false,timer=null,lastRendered='';
  const stillCurrent=()=>!stopped&&signedIn&&version===routeVersion&&layout.isConnected;
  let destinationSignature='',currentDestinations=destinations.items;
  const recordContext=()=>({current:stillCurrent(),snapshot:current,destinations:currentDestinations});
  function showDestinations(items){
    currentDestinations=items;
    handoff.render(items,current.huddle.workAuthorized ? current.huddle.revision : null);
    const pendingEntries=Array.from(planningPendingDestinations.get(huddleId)||[]);
    const signature=JSON.stringify([items,pendingEntries]);
    if(signature===destinationSignature)return;
    destinationSignature=signature;
    const pending=pendingEntries.some(([,entry])=>!entry.saved);
    approvalRoutes.replaceChildren();
    for(const choice of items){
      const name=names.get(choice.agentId)?.displayName||choice.agentId;
      approvalRoutes.append(node('p',name+' · '+(choice.mode==='new'&&!choice.nativeId?'new chat':'selected chat')+' · '+(choice.allowWorkspaceEdits?'can edit ':'read only · ')+choice.workspacePath));
    }
    const trouble=items.some(item=>['failed','uncertain','blocked'].includes(String(item.status).toLowerCase()));
    workStatus.textContent=pending||trouble?'Needs attention':items.length?items.length+' work chat'+(items.length===1?'':'s'):'';
    destinationStatuses.replaceChildren();for(const destination of items){const row=node('section',undefined,'planning-destination-status');append(row,node('strong',(names.get(destination.agentId)?.displayName||destination.agentId)+' · '+(nativeHosts.items.find(item=>item.host===destination.host)?.label||destination.host)),node('p','Status: '+destination.status,'help'),node('p',destination.detail||'Selection is recorded; delivery is not inferred.','help'),node('code','Folder scope: "'+destination.workspacePath+'"'));row.append(node('p',destination.allowWorkspaceEdits?'Workspace edits requested; native permissions still apply.':'No workspace edit permission requested.','meta'));if(destination.nativeId)row.append(node('code','Native conversation ID: '+destination.nativeId));if(destination.openUrl){try{const url=new URL(destination.openUrl);if(['http:','https:','codex:','claude:','antigravity:','vscode:'].includes(url.protocol)&&!url.username&&!url.password){const open=node('a','Open native destination');open.href=url.href;open.target='_blank';open.rel='noopener noreferrer';row.append(open)}}catch{}}destinationStatuses.append(row)}
    for(const [agentId,entry] of planningPendingDestinations.get(huddleId)||[]){if(entry.saved)continue;const row=node('section',undefined,'planning-destination-status');append(row,node('strong',names.get(agentId)?.displayName||agentId),node('p','Selection not confirmed to the server. The huddle already exists; retry this selection without creating another huddle.','help'),node('code','Requested folder: "'+entry.payload.workspacePath+'"'),node('p',entry.error||'Waiting to save the selected destination.','help'));const retry=node('button','Retry selected destination');retry.type='button';retry.onclick=async()=>{retry.disabled=true;await planningApplyPendingDestinations(projectId,huddleId);if(stillCurrent())await refreshDestinations();retry.disabled=false};row.append(retry);destinationStatuses.append(row)}
    if(!items.length&&![...(planningPendingDestinations.get(huddleId)?.values()||[])].some(entry=>!entry.saved))destinationStatuses.append(node('p','No automatic handoff configured.','help'));
  }
  async function refreshDestinations(){try{const result=await api('/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId)+'/destinations');if(stillCurrent())showDestinations(result.items)}catch(error){if(stillCurrent())notice(error.message)}}
  showDestinations(destinations.items);
  for(const participant of snapshot.huddle.participants){const info=names.get(participant.agentId)||{agentId:participant.agentId};if(info.metered)continue;const details=node('details'),editor=planningDestinationEditor(info,nativeHosts,{...project,workspacePath:workingFolder.workspacePath||''},huddleId,true),consentLabel=node('label',undefined,'remember'),consent=node('input'),save=node('button','Save work chat');consent.type='checkbox';save.type='button';save.disabled=true;append(consentLabel,consent,node('span','Allow handoff to this chat for approved work.'));const invalidate=()=>{consent.checked=false;save.disabled=true};editor.element.addEventListener('input',invalidate);editor.element.addEventListener('change',invalidate);consent.onchange=()=>save.disabled=!consent.checked;
    save.onclick=async()=>{if(!consent.checked)return;if(['Stopped','Expired','Revoked'].includes(current.huddle.state)){notice('This huddle is no longer active. No destination was changed.');return}try{const payload=editor.read();if(!payload){notice('Choose a work host first.');return}save.disabled=true;let pending=planningPendingDestinations.get(huddleId);if(!pending){pending=new Map();planningPendingDestinations.set(huddleId,pending)}pending.set(participant.agentId,{payload,saved:false});await planningApplyPendingDestinations(projectId,huddleId);await refreshDestinations()}catch(error){notice(error.message)}finally{save.disabled=!consent.checked}};
    append(details,node('summary','Work chat for '+(info.displayName||participant.agentId)),editor.element,consentLabel,save);destinationBox.append(details);
  }
  const hasDraft=h=>h.workAuthorized||h.allRolesProposed||h.participants.some(p=>p.role&&p.contribution);
  const updateActions=()=>{const h=current.huddle,terminal=['Stopped','Revoked','Expired'].includes(h.state),reviewed=reviewedRevision===h.revision,ready=h.allAccepted&&h.allRolesProposed,approved=h.workAuthorized,focused=document.activeElement,decidable=!terminal&&hasDraft(h);
    const text=(element,value)=>{if(element.textContent!==value)element.textContent=value};
    rail.setAttribute('aria-busy',String(decisionBusy));
    approvalRoutes.hidden=terminal||approved||!ready;
    reviewRevision.hidden=reviewed||!decidable;reviewRevision.disabled=decisionBusy;text(reviewRevision,'I reviewed revision '+h.revision);reviewNote.hidden=reviewRevision.hidden;text(reviewNote,'Review revision '+h.revision+' before deciding.');
    approve.hidden=terminal||approved||!ready||!reviewed;approve.disabled=decisionBusy||approve.hidden;text(approve,'Approve revision '+h.revision);
    feedbackDetails.hidden=!decidable;changes.disabled=!decidable||!reviewed||decisionBusy;stop.hidden=terminal;stop.disabled=terminal||decisionBusy;
    const alerts=current.budget?.notices||[],metered=Number(current.budget?.limitUsd)>0||Number(h.planningBudgetUsd)>0||Object.keys(h.modelProfiles||{}).length>0;
    rail.hidden=!decidable;
    destinationBox.hidden=terminal;
    budgetDetails.hidden=!metered&&!alerts.length;text(budgetSummary,(metered?'API budget':'Planning alerts')+(alerts.length?' · '+alerts.length+' alert'+(alerts.length===1?'':'s'):''));
    const focusHidden=focused===approve&&approve.hidden||focused===reviewRevision&&reviewRevision.hidden||[feedbackSummary,reason,changes].includes(focused)&&feedbackDetails.hidden||focused===stop&&stop.hidden;
    if(focusHidden&&!decisionBusy)(!reviewRevision.hidden?reviewRevision:!approve.hidden?approve:planTitle).focus();
  };
  reviewRevision.onclick=()=>{reviewedRevision=current.huddle.revision;updateActions()};
  async function decide(decision){const h=current.huddle;if(decisionBusy||['Stopped','Expired','Revoked'].includes(h.state)||decision!=='Stop'&&reviewedRevision!==h.revision||decision==='Approve'&&(h.workAuthorized||!h.allAccepted||!h.allRolesProposed)||decision==='RequestChanges'&&!hasDraft(h))return;if(decision==='RequestChanges'&&!reason.value.trim()){notice('Describe the changes you want before requesting a new plan.');return}const expectedRevision=h.revision;decisionBusy=true;updateActions();
    try{await api('/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId)+'/decision',{method:'POST',body:JSON.stringify({decision,expectedRevision,reason:decision==='RequestChanges'?reason.value.trim():null,requestId:crypto.randomUUID()})});reason.value='';feedbackDetails.open=false;notice('Decision recorded for revision '+expectedRevision+'.');await refresh()}catch(error){notice(error.message)}finally{decisionBusy=false;if(stillCurrent())updateActions()}
  }
  approve.onclick=()=>decide('Approve');changes.onclick=()=>decide('RequestChanges');stop.onclick=()=>decide('Stop');
  function updatePlanStatus(summary){if(planStatus.textContent!==summary)planStatus.textContent=summary}
  let shownPlan='';
  function render(value){const signature=JSON.stringify(value);if(signature===lastRendered)return;lastRendered=signature;const previous=current.huddle.revision;current=value;if(value.huddle.revision!==previous)reviewedRevision=null;const h=value.huddle;
    const base='/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId);
    workspaceReconcileRows(transcript.records,[...(value.workThreads||[])].sort((a,b)=>b.revision-a.revision),t=>t.revision,
      t=>planningApprovalRecord(t.revision,base,names,recordContext,transcript,fragment('project',projectId,'huddle',huddleId,'update',String(t.revision))),(row,t)=>row.updateSummary(t));
    planningConnections.updateHuddle(value,project);
    const title=h.title||threadExcerpt(h.goal,110)||'Untitled thread';
    threadHeading.children[0].children[0].textContent=title;
    if(!fullGoal.open)titleInput.value=title;
    planTitle.textContent='Plan';updatePlanStatus(planDecisionSummary(h,value.events,names));
    assignment.textContent=h.goal||'';
    renderAssignments(h);
    budgetBox.replaceChildren();const budget=value.budget;if(budget&&budget.limitUsd>0){const remaining=Math.max(0,budget.limitUsd-budget.reservedUsd);append(budgetBox,node('h4','Metered planning reservation'),field('Limit / reserved','USD '+budget.limitUsd+' / USD '+budget.reservedUsd),field('Available reservation','USD '+remaining.toFixed(6)),node('p',budget.calls+' / '+budget.maxCalls+' calls · output cap '+budget.outputCap+' tokens','help'),node('p','Configured reservation rates enforce this limit. The provider invoice may differ.','help'));for(const attempt of budget.attempts||[]){
      const estimate=attempt.estimatedUsageUsd==null?'Usage estimate unavailable':'Usage estimate USD '+Number(attempt.estimatedUsageUsd).toFixed(6);
      budgetBox.append(node('p',(names.get(attempt.agentId)?.displayName||attempt.agentId)+' · '+attempt.status+' · Reserved USD '+Number(attempt.reservedUsd).toFixed(6)+' · '+estimate,'meta'));
    }}else if(h.planningBudgetUsd>0||Object.keys(h.modelProfiles||{}).length)budgetBox.append(node('p','Metered reservation details are unavailable. No spend status is inferred.','help'));else budgetBox.append(node('p','Huddle metered API spend: USD 0. Native host subscriptions and other charges remain separate.','help'));
    for(const message of value.budget?.notices||[])budgetBox.append(node('p',message,'planning-budget-notice'));
    updateActions();
    transcript.render(value.events);
  }
  function renderAssignments(h){
    const signature=JSON.stringify([h.revision,h.state==='ChangesRequested'&&h.ownerFeedback,h.participants.map(p=>[p.agentId,p.role,p.contribution])]);
    if(signature===shownPlan)return;
    shownPlan=signature;roles.replaceChildren();
    const proposed=h.participants.filter(participant=>participant.role&&participant.contribution);
    const details=node('details',undefined,'thread-proposal-detail');
    details.append(node('summary','Full plan'));
    let shortened=false;
    for(const participant of proposed){
      const name=threadName(participant.agentId,names.get(participant.agentId)?.displayName);
      const original=participant.contribution.trim();
      // Quote a participant's own commitment when a proposal opens with conversational context.
      const commitment=original.match(/\bI(?:['’]ll| will)\s+[^.!?\n]+(?:[.!?](?=\s|$)|$)/i)?.[0];
      const preview=threadExcerpt(commitment||original,190);
      const line=append(node('p',undefined,'thread-assignment'),node('strong',name),node('span',preview));
      roles.append(line);
      shortened ||= preview!==original;
      append(details,node('strong',name+' · '+participant.role),node('p',original));
    }
    if(shortened)roles.append(details);
    if(h.ownerFeedback && h.state==='ChangesRequested')roles.append(field('Owner feedback',h.ownerFeedback));
  }
  async function refresh(){const value=await api('/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId));if(stillCurrent()){render(value);await refreshDestinations();await Promise.all([planningConnections.refresh(),...Array.from(transcript.records.children,row=>row.refreshRecord())])}}
  async function poll(){if(!stillCurrent())return;try{await refresh();if(stillCurrent()&&!['Stopped','Revoked','Expired'].includes(current.huddle.state))timer=setTimeout(poll,2000)}catch(error){if(stillCurrent())notice(error.message)}}
  planningRefreshCleanup=()=>{stopped=true;transcript.disconnect();if(timer)clearTimeout(timer)};render(snapshot);
  if(openUpdate){
    if(!transcript.jumpToUpdate(Number(openedRevision)))notice('No progress update was recorded for that plan.');
  }else if(openedRevision!==null){
    const record=Array.from(transcript.records.children).find(row=>row._workspaceRowKey===String(openedRevision));
    if(record){transcript.log.open=true;record.open=true;await record.refreshRecord();if(stillCurrent())record.scrollIntoView({block:'nearest'})}
    else notice('No approval was recorded for that plan.');
  }
  if(stillCurrent())timer=setTimeout(poll,2000);
}







