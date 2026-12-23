'use strict';
let planningRefreshCleanup=()=>{};
const planningPendingDestinations=new Map();
const PLANNING_MANAGED_HOSTS=['codex','antigravity','claude','gemini','agy'];
function planningScopedRoute(value,projectId,huddleId,agentId){return(value.planningRoutes||[]).find(route=>route.agentId===agentId&&route.projectId===projectId&&route.huddleId===huddleId)}
function planningDeliveryLabel(receipt){return({attempted:'Delivery attempted · awaiting receipt',accepted:'Host accepted delivery · awaiting agent reply',failed:'Delivery failed',uncertain:'Delivery uncertain · no reply confirmed'})[String(receipt?.status||'').toLowerCase()]||'Delivery status unavailable'}

function planningNativeHostId(participant) {
  if(participant?.nativeHost)return String(participant.nativeHost).toLowerCase();
  const id=[participant?.managedProviderId,participant?.family,participant?.agentId].filter(Boolean).join(' ').toLowerCase();
  return id.includes('codex')||id.includes('astra')||id.includes('openai')||id.includes('gpt')?'codex':id.includes('agy')?'agy':id.includes('antigravity')||id.includes('carbon')?'antigravity':id.includes('gemini')||id.includes('neon')||id.includes('google')?'gemini':id.includes('claude')||id.includes('opus')||id.includes('sonnet')||id.includes('haiku')||id.includes('anthropic')?'claude':null;
}
function planningProviderLabel(agentId,info) {
  if(info?.metered)return 'API';
  const host=info?planningNativeHostId(info):null;
  const raw=[info?.family,info?.managedProviderId,host,agentId].filter(Boolean).join(' ').toLowerCase();
  if(raw.includes('claude')||raw.includes('opus')||raw.includes('sonnet')||raw.includes('haiku')||raw.includes('anthropic'))return 'Claude';
  if(raw.includes('gemini')||raw.includes('neon')||raw.includes('carbon')||raw.includes('antigravity')||raw.includes('agy')||raw.includes('google'))return 'Gemini';
  if(raw.includes('codex')||raw.includes('astra')||raw.includes('openai')||raw.includes('gpt')||raw.includes('o3'))return 'OpenAI';
  return host?nativeHostName(host):'';
}
function workspaceModeLabel(mode) {
  return ({auto:'Auto',worktree:'Git Worktrees','shared-leases':'Shared Folder + Path Leases',sequential:'Sequential'})[String(mode||'auto').toLowerCase()]||'Auto';
}
function threadName(id, label) {
  return label || agentName(id);
}

function threadExcerpt(text, limit) {
  const line = (text || '').trim().split(/\r?\n/, 1)[0].replace(/^#{1,6}\s+/, '');
  const sentence = line.split(/(?<=[.!?])\s+/, 1)[0];
  if (sentence.length <= limit) return sentence;
  const prefix = sentence.slice(0, limit - 1);
  return (prefix.replace(/\s+\S*$/, '') || prefix) + '…';
}

function planningConnectionsPanel(projectId,participants,version,autoPoll=false,huddleId=null,onChange=()=>{},onMakeLeader=null) {
  const element=node('section',undefined,'planning-connections'+(huddleId?' planning-participants-unified':'')),list=node('div'),note=node('p',undefined,'help'),emptyNote=node('p','Select a native participant above to connect its planning host.','help'),rows=new Map();let flight=null,timer=null,mutation=0,pendingWrites=0,snapshot=null,project=null;
  const quickConnections=node('div',undefined,'planning-quick-connections');
  let connectionsLoaded=false;
  append(element,node('h3',huddleId?'Participants':'Connect for planning'),note,list,emptyNote);
  if(huddleId)element.append(quickConnections);
  const current=()=>version===routeVersion&&element.isConnected;
  const candidates=huddleId?participants:participants.filter(item=>!item.metered&&PLANNING_MANAGED_HOSTS.includes(planningNativeHostId(item)));
  for(const info of candidates){const name=huddleId?threadName(info.agentId,info.displayName):info.displayName||info.agentId,hostId=planningNativeHostId(info),managed=!info.metered&&PLANNING_MANAGED_HOSTS.includes(hostId),row=node('details',undefined,'planning-participant-row'),summary=node('summary'),leaderBadge=huddleId?node('span','👑 Leader','leader-crown-badge'):null,status=node('span','Checking connection…','planning-readiness'),agreement=node('span',undefined,'planning-agreement'),content=node('div',undefined,'planning-participant-detail'),providerText=planningProviderLabel(info.agentId,info),providerPill=huddleId&&providerText?node('span',providerText,'provider-pill'):null,role=node('p',undefined,'help'),leasesNote=node('p',undefined,'participant-path-leases'),detail=node('p',undefined,'help'),scope=node('p',undefined,'meta'),heartbeat=node('p',undefined,'meta'),receiptText=node('p',undefined,'help'),history=node('p',undefined,'meta'),earlier=node('p',undefined,'help'),remaining=node('p',undefined,'meta'),error=node('p',undefined,'help'),actions=node('div',undefined,'planning-participant-actions'),connect=node('button','Connect '+name+' for planning'),disconnect=node('button','Disconnect '+name),makeLeader=huddleId?node('button','Make leader'):null,manual=node('details'),invitation=node('pre'),copy=node('button','Copy invitation'),metadata=node('details'),nativeId=node('code');let record=null,busy=false,leaderBusy=false;
    if(leaderBadge)leaderBadge.hidden=true;
    leasesNote.hidden=true;
    const setupLink=managed&&hostId==='antigravity'?node('a','Set up the Antigravity planning bridge','help'):null;
    const waitingLink=setupLink&&huddleId?node('a',name+' is waiting for Antigravity','help'):null;
    for(const link of [setupLink,waitingLink].filter(Boolean)){
      link.href='https://github.com/manishgh/llm-huddle/blob/main/docs/how-to.md#set-up-antigravity';
      link.target='_blank';link.rel='noopener noreferrer';link.hidden=true;
    }
    if(setupLink)content.append(setupLink);
    if(waitingLink){waitingLink.title='Antigravity planning bridge setup';quickConnections.append(waitingLink)}
    row.dataset.agentId=info.agentId;status.setAttribute('role','status');agreement.hidden=!huddleId;connect.type=disconnect.type=copy.type='button';if(makeLeader){makeLeader.type='button';makeLeader.hidden=true}connect.disabled=true;disconnect.hidden=true;append(summary,append(node('span',undefined,'planning-participant-summary'),node('strong',name),...(leaderBadge?[leaderBadge]:[]),...(huddleId?[]:[status,agreement])));append(metadata,node('summary','Connection ID'),nativeId);metadata.hidden=true;append(manual,node('summary','Invitation text'),invitation);manual.hidden=true;
    if(huddleId)append(content,append(node('div',undefined,'planning-participant-actions'),node('strong',info.displayName||name),providerPill),status,agreement);
    append(content,role,leasesNote,detail,receiptText,history,earlier,remaining);if(managed){content.append(node('p','Uses your signed-in '+name+' account for this project’s planning. Host billing applies. Work needs your approval.','help'));append(content,scope,heartbeat);if(huddleId)append(quickConnections,connect,error);else{content.append(error);actions.append(connect)}actions.append(disconnect)}else content.append(node('p',info.metered?'API planning uses your approved budget.':'Manual host: copy the invitation into its chat.','help'));
    if(makeLeader)actions.append(makeLeader);
    if(huddleId&&!info.metered)actions.append(copy);append(content,actions,metadata,manual);append(row,summary,content);list.append(row);
    const render=value=>{record=value||null;const enabled=Boolean(record?.enabled),h=snapshot?.huddle,participant=h?.participants.find(item=>item.agentId===info.agentId),terminal=h&&['Stopped','Expired','Revoked'].includes(h.state),route=h?planningScopedRoute(snapshot,projectId,huddleId,info.agentId):null,ready=!terminal&&(record?.ready===true||route?.ready===true);actions.hidden=Boolean(terminal);connect.hidden=enabled||info.canConnectPlanning===false||Boolean(terminal)||Boolean(huddleId&&(ready||!connectionsLoaded));if(connect.hidden&&document.activeElement===connect)summary.focus();disconnect.hidden=!enabled||Boolean(terminal);connect.disabled=disconnect.disabled=busy;
      const isLeader=Boolean(h&&h.leaderAgentId===info.agentId);
      if(leaderBadge)leaderBadge.hidden=!isLeader;
      row.dataset.leader=isLeader?'true':'false';
      if(makeLeader){
        const meteredBlocked=Boolean((info.metered||String(info.agentId).startsWith('api-'))&&h?.participants.some(p=>!String(p.agentId).startsWith('api-')));
        makeLeader.hidden=!h||Boolean(terminal)||isLeader||meteredBlocked||!onMakeLeader;
        makeLeader.disabled=busy||leaderBusy;
      }
      const leases=h?.pathLeases?.[info.agentId];
      leasesNote.hidden=!Array.isArray(leases)||!leases.length;
      leasesNote.textContent=!leasesNote.hidden?'Path leases: '+leases.join(', '):'';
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
    if(makeLeader)makeLeader.onclick=async()=>{if(leaderBusy||!onMakeLeader)return;leaderBusy=true;makeLeader.disabled=true;error.textContent='';try{await onMakeLeader(info.agentId,name)}catch(failure){if(current())error.textContent=failure.message}finally{leaderBusy=false;if(current())render(record)}};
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
/** The tools this agent can use. On another computer it does not matter what is installed here, and chats there cannot be listed. */
const planningHostsFor=(participant,hosts)=>!participant?.computer?hosts:{items:hosts.items.map(item=>({...item,available:true,canCreate:true,canResume:false,canRequestWorkspaceEdits:true,detail:'Runs on '+participant.computer+'.'}))};
function planningDestinationEditor(participant,hosts,project,huddleId,oneOff=false) {
  hosts=planningHostsFor(participant,hosts);
  const box=node('section',undefined,'planning-destination-editor'),name=participant.displayName||participant.agentId,hostLabel=node('label','Work host for '+name),host=node('select');
  const none=node('option','Choose later');none.value='';host.append(none);
  host.setAttribute('aria-label','Work host for '+name);
  const compatible=planningNativeHostId(participant),googleHosts=['antigravity','gemini','agy'];
  let available=hosts.items.filter(item=>item.host===compatible);
  if(!available.length&&googleHosts.includes(compatible))available=hosts.items.filter(item=>googleHosts.includes(item.host));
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
      allowEdits.checked=false;if(typeof Event!=='undefined')box.dispatchEvent?.(new Event('input',{bubbles:true}));
    };
    append(idLabel,browse,found,browseNote);
  }
  append(controls,detail,modeLabel,idLabel,overrideLabel,pathLabel,scope,editsLabel,futureLabel,futureHelp);
  append(box,hostLabel,controls);if(!available.length)box.append(node('p','No work host configured.','help'));if(googleHosts.includes(compatible)&&!available.some(item=>item.available)&&(compatible==='antigravity'||hosts.items.some(item=>item.host==='antigravity')))box.append(node('p','To hand off approved work, connect Antigravity to this project folder.','help'));
  let fingerprint='',requestId='';
  return {element:box,setSharedFolder(value){sharedFolder=value||'';if(!override.checked&&workspacePath.value!==sharedFolder){workspacePath.value=sharedFolder;invalidateFolder()}},read(){if(!host.value)return null;const capability=available.find(item=>item.host===host.value);if(!capability?.available||!['new','existing'].includes(mode.value)||(mode.value==='new'&&!capability.canCreate)||(mode.value==='existing'&&!capability.canResume))throw new Error('Choose a supported native destination and conversation mode for '+name+'.');const folder=workspacePath.value.trim();if(!folder||!(/^(?:[A-Za-z]:[\\/]|\/|\\\\)/.test(folder)))throw new Error('Enter an absolute folder scope for '+name+'.');if(mode.value==='existing'&&!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(nativeId.value.trim()))throw new Error('Paste the native conversation UUID for '+name+'.');const value={host:host.value,mode:mode.value,workspacePath:folder,allowWorkspaceEdits:Boolean(capability.canRequestWorkspaceEdits&&allowEdits.checked)};if(future.checked&&!oneOff)value.useForFutureHuddles=true;if(mode.value==='existing')value.nativeId=nativeId.value.trim();const serialized=JSON.stringify(value);if(serialized!==fingerprint){fingerprint=serialized;requestId=crypto.randomUUID()}return {...value,requestId}}}
}

async function planningApplyPendingDestinations(projectId,huddleId) {
  const pending=planningPendingDestinations.get(huddleId);if(!pending)return;
  for(const [agentId,entry] of pending){if(entry.saved)continue;try{entry.result=await api('/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId)+'/destinations/'+encodeURIComponent(agentId),{method:'POST',body:JSON.stringify(entry.payload)});entry.saved=true;entry.error=null}catch(error){entry.error=error.message}}
}

async function renderProjectPlanningHuddles(projectId,version,mount) {
  const section=node('section',undefined,'project-planning-huddles'),top=node('div',undefined,'connected-chat-section-head');
  const title=node('h3','Threads');append(top,title);const existing=node('a','Connect existing agent chats','planning-secondary');existing.href=fragment('project',projectId,'connect-chats');
  const list=node('div',undefined,'list-section');append(section,top,list,existing);mount.append(section);let inFlight=null;
  const current=()=>version===routeVersion&&section.isConnected;
  async function refresh(){if(!current()||!workspaceIsVisible())return;if(inFlight)return inFlight;
    inFlight=(async()=>{const result=await api('/projects/'+encodeURIComponent(projectId)+'/huddles');if(!current())return;
      workspaceReconcileRows(list,result.items.filter(item=>!(item.huddle||item).parentId),item=>(item.huddle||item).huddleId,()=>{const row=node('section',undefined,'planning-project-row'),link=node('a',undefined,'conversation-row'),text=node('div');append(text,node('h3'),node('small',undefined,'meta'));append(link,text,node('span',undefined,'tag'));append(row,link);return row},
        (row,item)=>{const h=item.huddle||item,link=row.children[0];link.href=fragment('project',projectId,'huddle',h.huddleId);link.children[0].children[0].textContent=workspaceThreadHeading(h);
          const names=(h.participants||h.agentIds||[]).map(p=>typeof p==='string'?agentName(p):threadName(p.agentId,p.displayName)).filter(Boolean);
          link.children[0].children[1].textContent=names.join(' · ');link.children[1].textContent=h.allAccepted&&['Planning','ChangesRequested'].includes(h.state)?'Waiting for you':planningStateLabel(h.state);},
        'No threads yet. Choose New thread to give your agents a shared goal.');
    })().finally(()=>inFlight=null);return inFlight;
  }
  workspaceSetProjectListUpdater(refresh);try{await refresh()}catch(error){if(current()&&!list.children.length)empty(list,error.message)}
}

/** Adds the chat form below the work form, and the choice between them above it.
 *  The .NET edition makes plans inside a thread. It needs the work form only for agents that cannot answer in a thread: API planners and Antigravity. */
function planningChatForm(workForm,participants,projectId,version) {
  const kinds=node('div',undefined,'thread-kinds'),chat=node('form',undefined,'planning-start-form');
  const title=node('input'),message=node('textarea'),status=node('p',undefined,'help'),submit=node('button',studioEnabled?'Create thread':'Create chat thread','primary');
  const field=(text,input)=>{const label=node('label',text);label.append(input);return label};
  kinds.setAttribute('role','group');kinds.setAttribute('aria-label','Kind of thread');
  const buttons=[[studioEnabled?'Thread':'Chat',chat],[studioEnabled?'Separate plan':'Work',workForm]].map(([text,target])=>{
    const button=node('button',text);button.type='button';
    button.onclick=()=>{for(const [other,form] of buttons){other.setAttribute('aria-pressed',String(form===target));form.hidden=form!==target}};
    kinds.append(button);return [button,target];
  });
  title.required=true;title.maxLength=120;title.placeholder='Example: Database options';title.setAttribute('aria-label','Chat title');kinds.hidden=studioEnabled&&!participants.some(item=>item.metered||item.registered&&planningNativeHostId(item)==='antigravity');
  message.maxLength=8000;message.rows=3;message.setAttribute('aria-label','First message');
  const picker=node('fieldset');picker.append(node('legend','Agents'));
  const checks=participants.filter(item=>!item.metered&&TEAM_HOSTS.includes(teamAgent(item).host)).map(item=>{
    const label=node('label',undefined,'remember'),input=node('input');input.type='checkbox';input.value=item.agentId;
    append(label,input,agentPicture(item),node('span',threadName(item.agentId,item.displayName)));picker.append(label);return input;
  });
  submit.type='submit';status.setAttribute('role','status');
  append(chat,field('Title',title),picker,field('First message (optional)',message),submit,status);
  let created=null,createId=crypto.randomUUID();const messageId=crypto.randomUUID();
  const change=()=>{createId=crypto.randomUUID()};
  title.oninput=change;for(const check of checks)check.onchange=change;
  chat.onsubmit=async event=>{
    event.preventDefault();if(submit.disabled)return;
    const agentIds=checks.filter(input=>input.checked).map(input=>input.value),id=projectId();
    if(!id||!title.value.trim()||!agentIds.length||agentIds.length>8){status.textContent=id?'Enter a title and choose one to eight agents.':'Choose a project first.';return}
    submit.disabled=true;
    const base='/projects/'+encodeURIComponent(id);
    try{
      created=created||await api(base+'/chats',{method:'POST',body:JSON.stringify({title:title.value.trim(),agentIds,requestId:createId})});
      title.disabled=picker.disabled=true;
      if(message.value.trim())await api(base+'/huddles/'+encodeURIComponent(created.huddleId)+'/messages',{method:'POST',body:JSON.stringify({message:message.value.trim(),mentions:[],requestId:messageId})});
      if(version===routeVersion)location.hash=fragment('project',id,'huddle',created.huddleId);
    }catch(error){status.textContent=error.message;submit.disabled=false}
  };
  view.insertBefore(kinds,workForm);view.append(chat);buttons[0][0].onclick();
}

async function startPlanningHuddlePage(initialProjectId,version) {
  const [projects,participants,nativeHosts]=await Promise.all([
    initialProjectId ? api('/projects/'+encodeURIComponent(initialProjectId)).then(project=>({items:[project]})) : api('/projects?offset=0&limit=30'),
    api('/planning-participants'),api('/native-hosts').catch(()=>({items:[]}))
  ]);
  if(version!==routeVersion)return;
  // Agents on another computer have a folder only in some projects.
  participants.items=participants.items.filter(p=>!p.computer||initialProjectId&&p.projects?.includes(initialProjectId));
  if(initialProjectId){const back=node('a','← '+projects.items[0].name,'breadcrumb');back.href=projectHome(initialProjectId);view.append(back)}
  view.append(heading('New thread',studioEnabled?'A thread is a conversation about one topic. Ask questions, or describe work: the agents make a plan and you approve it.':'Chat: you ask, the agents answer straight away and change no files. Work: the agents agree on a plan, you approve it, then they edit files.',null));
  const projectField=node('div'),projectLabel=node('label','Project'),picker=node('select'),placeholder=node('option','Choose a project');
  picker.id='huddle-project';picker.required=true;projectLabel.setAttribute('for',picker.id);
  placeholder.value='';picker.append(placeholder);append(projectField,projectLabel,picker);
  const choices=new Map();
  function addProject(project){if(choices.has(project.projectId))return;choices.set(project.projectId,project);const option=node('option',project.name);option.value=project.projectId;picker.append(option)}
  projects.items.forEach(addProject);
  let projectId=null,selectionVersion=0,folderSettings=null,planningConnections=null,configured=false,overrideChanged=false,sharedFolderChanged=false,savedDestinations=[],activePolicy=null;
  const changes=node('details',undefined,'planning-start-changes'),setup=node('div'),summary=node('p',undefined,'help');changes.open=true;append(changes,node('summary','Change for this huddle'),setup);
  const scopeKey=item=>JSON.stringify([item.agentId,item.host,item.workspacePath,item.mode,item.nativeId||null,Boolean(item.allowWorkspaceEdits)]);
  const clearName=item=>threadName(item.agentId,item.displayName);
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
      const host = planningHostsFor(participant, nativeHosts).items.find(item => item.host === destination.host);
      return host?.available && (destination.mode === 'new' ? host.canCreate : host.canResume) ? [] : [nativeHostName(destination.host)];
    });
    const approval = automaticApprovalApplies() ? 'Starts when '+names.join(' and ')+' agree' : 'Your approval required';
    summary.textContent = [folders || 'Choose a folder during setup', approval,
      ...unavailable.map(host => host + ' work handoff unavailable')].join(' · ');
  }
  const tip=text=>typeof infoTip==='function'?infoTip(text):node('span','?','info-tip');
  const form=node('form',undefined,'planning-start-form'),goalField=node('div',undefined,'guided-field'),goalLabel=node('label'),goalText=node('span','What should this thread achieve?'),goal=node('textarea');
  goal.required=true;goal.maxLength=8000;
  goal.placeholder='Example: Add a contact form. Claude builds it, Codex writes the tests, Gemini reviews both.';
  append(goalLabel,goalText,goal);
  const goalTemplates=node('div',undefined,'example-chips');
  goalTemplates.append(node('span','Goal templates:','example-chips-label'));
  for(const [chipLabel,templateText] of [
    ['Full-stack feature (DB + API + Review)','Design and implement [feature]: one model owns database schema, migrations, and repository; a second model owns API endpoints, wiring, and auth security; a third model reviews diffs and edge cases.'],
    ['Cross-model security review','Audit [module/endpoints] for auth bypass, IDOR, race conditions, and edge cases. Propose independent review roles and converge on a hardened patch plan.'],
    ['Worktree architecture bake-off','Compare two implementation approaches for [problem] in isolated Git worktrees, benchmark trade-offs, and recommend the winning diff for merge.']
  ]){
    const chip=node('button',chipLabel,'example-chip');chip.type='button';
    chip.title='Insert this multi-model goal template';
    chip.onclick=()=>{goal.value=templateText;if(goal.oninput)goal.oninput();goal.focus()};
    goalTemplates.append(chip);
  }
  append(goalField,goalLabel,goalTemplates);
  const fieldset=node('fieldset',undefined,'planning-participant-picker');
  const participantCount=node('span',undefined,'participant-count');
  participantCount.setAttribute('role','status');
  const participantGrid=node('div',undefined,'participant-grid');
  fieldset.append(node('legend','Choose 2 to 8 participants'),
    append(node('div',undefined,'field-heading-row'),participantCount,
      tip('Registered models use their own Desktop or CLI subscription. Metered participants need an explicit budget.')),
    participantGrid);
  const checks=[];let requestId=crypto.randomUUID();
  const paidBox=node('section',undefined,'planning-budget-setup'),budgetLabel=node('label','Huddle metered planning limit (USD)'),budget=node('input'),paidConsentLabel=node('label',undefined,'remember'),paidConsent=node('input'),paidPolicy=node('p',undefined,'help');
  budget.type='number';budget.min='0.000001';budget.max='25';budget.step='any';budget.placeholder='e.g., 0.50 (max 25 USD)';budgetLabel.append(budget);paidConsent.type='checkbox';append(paidConsentLabel,paidConsent,node('span','I authorize metered planning API calls within this explicit Huddle reservation limit.'));append(paidBox,node('h3','Metered planning · explicit permission required'),budgetLabel,paidPolicy,paidConsentLabel);paidBox.hidden=true;
  const selectedParticipants=()=>participants.items.filter(participant=>checks.some(input=>input.checked&&input.value===participant.agentId));
  const coordinationBox=node('div',undefined,'planning-coordination-setup form-grid');
  const workspaceModeWrap=node('div',undefined,'guided-field'),workspaceModeLabelEl=node('label','Workspace mode'),workspaceModeSelect=node('select'),workspaceModeHint=node('p',undefined,'help');
  workspaceModeSelect.setAttribute('aria-label','Workspace mode');
  const workspaceModeDescriptions={
    auto:'Huddle picks one for the task. Fine for most work.',
    worktree:'Creates separate Git worktrees/branches (huddle/<id>/<agent>) so multiple models compile and edit in parallel without file collisions.',
    'shared-leases':'Models work in the same folder and branch with disjoint path leases (e.g., src/Data/** vs src/Api/**).',
    sequential:'Models take turns sequentially on the shared branch (e.g., DB commit → API wiring → Cross-model review).'
  };
  for(const [val,text] of [['auto','Auto (Use-case driven)'],['worktree','Managed Git Worktrees (parallel branches)'],['shared-leases','Shared Folder + Path Leases'],['sequential','Sequential Shared Branch']]){
    const opt=node('option',text);opt.value=val;workspaceModeSelect.append(opt);
  }
  workspaceModeSelect.value='auto';workspaceModeHint.textContent=workspaceModeDescriptions.auto;
  workspaceModeLabelEl.append(workspaceModeSelect);
  append(workspaceModeWrap,append(node('div',undefined,'field-heading-row'),workspaceModeLabelEl,tip('Controls how multiple models share or isolate files and Git branches once work is approved.')),workspaceModeHint);
  const leaderWrap=node('div',undefined,'guided-field'),leaderLabelEl=node('label','Thread leader'),leaderSelect=node('select'),leaderHint=node('p','The agent with the strongest model leads. You can change this at any time.','help');
  leaderSelect.setAttribute('aria-label','Thread leader');
  function updateParticipantSelection(){
    const selected=selectedParticipants(),previous=leaderSelect.value;
    for(const input of checks)input.disabled=!input.checked&&selected.length>=8;
    participantCount.textContent=selected.length+' selected'+(selected.length===8?' · Limit reached':selected.length===1?' · Choose at least one more':'');
    const hasNative=selected.some(p=>!p.metered&&!String(p.agentId).startsWith('api-'));
    leaderSelect.replaceChildren();
    const autoOpt=node('option','Automatic');autoOpt.value='';leaderSelect.append(autoOpt);
    for(const participant of selected){
      const opt=node('option',clearName(participant));opt.value=participant.agentId;
      opt.disabled=Boolean(hasNative&&(participant.metered||String(participant.agentId).startsWith('api-')));
      leaderSelect.append(opt);
    }
    const keep=selected.some(p=>p.agentId===previous&&!(hasNative&&(p.metered||String(p.agentId).startsWith('api-'))));
    leaderSelect.value=keep?previous:'';
  }
  leaderLabelEl.append(leaderSelect);
  append(leaderWrap,append(node('div',undefined,'field-heading-row'),leaderLabelEl,tip('The elected leader coordinates role division and integration. Auto-election is deterministic and burns 0 tokens.')),leaderHint);
  workspaceModeSelect.onchange=()=>{workspaceModeHint.textContent=workspaceModeDescriptions[workspaceModeSelect.value]||'';overrideChanged=true;requestId=crypto.randomUUID();updateSummary()};
  leaderSelect.onchange=()=>{overrideChanged=true;requestId=crypto.randomUUID();updateSummary()};
  append(coordinationBox,workspaceModeWrap,leaderWrap);
  const connectOnCreateLabel=node('label',undefined,'remember'),connectOnCreate=node('input'),connectOnCreateText=node('span');
  connectOnCreate.type='checkbox';connectOnCreate.checked=true;connectOnCreateLabel.hidden=true;
  append(connectOnCreateLabel,connectOnCreate,connectOnCreateText);
  const connectionCandidates=()=>selectedParticipants().filter(participant=>participant.canConnectPlanning===true);
  function updateConnectOnCreate(){
    const candidates=projectId?connectionCandidates().filter(participant=>!planningConnections?.hasRecord(participant.agentId)):[];
    connectOnCreateLabel.hidden=!candidates.length;
    connectOnCreateText.textContent=candidates.length?'Connect '+new Intl.ListFormat('en').format(candidates.map(clearName))+' for planning when I create this thread (uses signed-in host accounts)':'';
  }
  const destinationBox=node('details',undefined,'planning-native-destinations'),editors=new Map();destinationBox.hidden=true;append(destinationBox,node('summary','Work setup (optional)'),node('p','Choose where agents work after approval.','help'));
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
    append(label,check,agentPicture(participant),append(node('span'),node('strong',clearName(participant)),node('span',availability,'meta')));participantGrid.append(label);
    check.onchange=()=>{
      requestId=crypto.randomUUID();overrideChanged=true;
      updateParticipantSelection();updateBudget();updateScopeVisibility();updateSummary();
    };
  }
  updateParticipantSelection();
  goal.oninput=()=>requestId=crypto.randomUUID();budget.oninput=()=>{requestId=crypto.randomUUID();paidConsent.checked=false};
  const submit=node('button','Create thread','primary');submit.type='submit';submit.disabled=true;
  setup.addEventListener('input',()=>{overrideChanged=true;requestId=crypto.randomUUID();updateSummary()});setup.addEventListener('change',()=>{overrideChanged=true;requestId=crypto.randomUUID();updateSummary()});append(setup,fieldset,coordinationBox,folderMount,connectionsMount,paidBox,destinationBox);append(form,goalField,summary,changes,connectOnCreateLabel,submit);append(view,projectField,form);
  planningChatForm(form,participants.items,()=>projectId,version);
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
      const policyMembers=activePolicy?.enabled?activePolicy.participants||[]:[],defaults=savedDestinations.filter(usable),preferred=policyMembers.length>=2&&policyMembers.length<=8&&policyMembers.every(item=>usable(item)&&savedDestinations.some(saved=>scopeKey(saved)===scopeKey(item)))?policyMembers:defaults.length>=2&&defaults.length<=8?defaults:[];
      const wasConfigured=configured;
      configured=preferred.length>=2;
      if(configured||wasConfigured){
        for(const check of checks)check.checked=preferred.some(item=>item.agentId===check.value);
      }
      workspaceModeSelect.value='auto';workspaceModeHint.textContent=workspaceModeDescriptions.auto;
      leaderSelect.value='';updateParticipantSelection();
      changes.open=!configured;
      projectField.hidden=Boolean(initialProjectId)&&(configured||studioEnabled);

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
  form.onsubmit=async event=>{event.preventDefault();if(!projectId||submit.disabled)return;const agentIds=checks.filter(input=>input.checked).map(input=>input.value);if(!goal.value.trim()||agentIds.length<2||agentIds.length>8){notice('Enter a goal and choose 2 to 8 participants.');return}submit.disabled=true;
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
      if(leaderSelect.value)payload.leaderAgentId=leaderSelect.value;
      if(workspaceModeSelect.value&&workspaceModeSelect.value!=='auto')payload.workspaceMode=workspaceModeSelect.value;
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
function planningStateLabel(state){return ({Open:'Chat',Planning:'Negotiating the plan',Approved:'Plan approved',Stopped:'Thread stopped',Expired:'Planning window expired',Revoked:'Permission revoked',ChangesRequested:'Changes requested'})[state]||state||'Planning'}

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
function planningTranscript(names,handlers={}) {
  const box=node('div',undefined,'planning-shared-transcript');
  box.tabIndex=0;box.setAttribute('role','region');box.setAttribute('aria-label','Conversation');
  const jump=node('button','New messages ↓','planning-transcript-jump');
  jump.type='button';jump.hidden=true;
  const composerForm=node('form',undefined,'huddle-live-composer'),guidanceBanner=node('div',undefined,'huddle-guidance-banner'),guidanceTextEl=node('span'),cancelGuidanceBtn=node('button','Cancel guidance'),mentionBar=node('div',undefined,'huddle-mention-bar'),composerRow=node('div',undefined,'huddle-composer-row'),composerInput=node('textarea',undefined,'huddle-composer-input'),sendBtn=node('button','Send message','primary huddle-composer-send');
  cancelGuidanceBtn.type='button';guidanceBanner.hidden=true;append(guidanceBanner,guidanceTextEl,cancelGuidanceBtn);
  composerInput.rows=2;composerInput.maxLength=8000;composerInput.placeholder='Message participants or @mention a model…';composerInput.setAttribute('aria-label','Message participants');
  sendBtn.type='button';composerForm.hidden=true;
  append(composerRow,composerInput,sendBtn);append(composerForm,guidanceBanner,mentionBar,composerRow);
  const details=node('details',undefined,'planning-transcript-details'),raw=node('pre');
  const technical=node('details');append(technical,node('summary','Technical events'),raw);
  append(details,node('summary','Approval history'),technical);
  const clock=new Intl.DateTimeFormat(undefined,{hour:'2-digit',minute:'2-digit'});
  const atBottom=()=>box.scrollHeight-box.clientHeight-box.scrollTop<=4;
  const records=node('div');details.insertBefore(records,technical);
  let shown=[],history=[],unread=0,followLatest=true,currentHuddle=null,mentionSignature='',messageRequestId=crypto.randomUUID(),pendingReplyToEventId=null,pendingCheckpointGuidance=null,sendingMessage=false;
  const checkpointCards=new Map();
  const isWork=e=>e.kind==='work.progress'||e.kind==='work.native_reply';
  const RICH_KINDS=new Set(['owner.message','work.review','work.checkpoint_requested','work.checkpoint_resolved','plan.role_suggested','blackboard.published','huddle.leader_elected','huddle.workspace_mode_updated']);
  const displayNameFor=id=>{
    if(!id)return '';
    if(String(id).toLowerCase()==='owner')return 'Owner';
    return threadName(id,names.get(id)?.displayName);
  };
  function renderFormattedText(text){
    const value=String(text??'');
    if(!value.includes('```'))return node('span',value);
    const fence=/```([a-zA-Z0-9_+-]*)[ \t]*\r?\n?([\s\S]*?)```/g,parts=[];
    let lastIndex=0,match;
    while((match=fence.exec(value))!==null){
      if(match.index>lastIndex)parts.push({type:'text',value:value.slice(lastIndex,match.index)});
      parts.push({type:'code',lang:match[1]||'',value:match[2].replace(/\r?\n$/,'')});
      lastIndex=fence.lastIndex;
    }
    if(!parts.length)return node('span',value);
    if(lastIndex<value.length)parts.push({type:'text',value:value.slice(lastIndex)});
    const wrap=node('div',undefined,'transcript-formatted-body');
    for(const part of parts){
      if(part.type==='code'){
        const pre=node('pre',undefined,'transcript-code-block'),code=node('code',part.value);
        if(part.lang)code.dataset.lang=part.lang;
        pre.append(code);wrap.append(pre);
      }else if(part.value)wrap.append(node('span',part.value));
    }
    return wrap;
  }
  function mentionPills(mentions){
    if(!Array.isArray(mentions)||!mentions.length)return null;
    const wrap=node('span',undefined,'transcript-mentions');
    for(const target of mentions){
      if(!target)continue;
      wrap.append(node('span','→ @'+displayNameFor(target),'mention-pill'));
    }
    return wrap.children.length?wrap:null;
  }
  function updateSendState(){
    const guiding=Boolean(pendingCheckpointGuidance&&handlers.onResolveCheckpoint);
    guidanceBanner.hidden=!guiding;
    if(guiding)guidanceTextEl.textContent='Replying with guidance to '+displayNameFor(pendingCheckpointGuidance.actorId)+'’s checkpoint';
    sendBtn.textContent=sendingMessage?'Sending…':guiding?'Send guidance':'Send message';
    sendBtn.disabled=sendingMessage||composerForm.hidden||!composerInput.value.trim();
  }
  function clearGuidanceMode(){
    pendingCheckpointGuidance=null;
    pendingReplyToEventId=null;
    updateSendState();
  }
  cancelGuidanceBtn.onclick=()=>{clearGuidanceMode();composerInput.focus()};
  function insertMentionToken(token){
    const prefix='@'+token,currentVal=composerInput.value;
    composerInput.value=!currentVal?prefix+' ':/\s$/.test(currentVal)?currentVal+prefix+' ':currentVal+' '+prefix+' ';
    messageRequestId=crypto.randomUUID();
    updateSendState();composerInput.focus();
  }
  function prefillMention(agentId,eventId=null){
    if(eventId&&pendingCheckpointGuidance?.eventId===eventId){
      clearGuidanceMode();
      composerInput.focus();
      return;
    }
    if(eventId){
      pendingCheckpointGuidance={eventId,actorId:agentId};
      pendingReplyToEventId=eventId;
    }
    const prefix='@'+agentId+' ';
    if(!composerInput.value.trim()){
      composerInput.value=prefix;
      messageRequestId=crypto.randomUUID();
    }else if(!composerInput.value.toLowerCase().startsWith(prefix.toLowerCase())){
      composerInput.value=prefix+composerInput.value.replace(/^\s+/,'');
      messageRequestId=crypto.randomUUID();
    }
    updateSendState();composerInput.focus();
  }
  composerInput.oninput=()=>{messageRequestId=crypto.randomUUID();if(!composerInput.value.trim())clearGuidanceMode();else updateSendState()};
  async function submitMessage(){
    if(sendingMessage||composerForm.hidden)return;
    const text=composerInput.value.trim();
    if(!text){notice('Enter a message to send to the thread.');return}
    const guiding=pendingCheckpointGuidance&&handlers.onResolveCheckpoint?pendingCheckpointGuidance:null;
    if(!guiding&&!handlers.onSendMessage)return;
    const sentRequestId=messageRequestId;
    sendingMessage=true;updateSendState();
    try{
      if(guiding){
        await handlers.onResolveCheckpoint(guiding.eventId,'guide',text,sentRequestId);
      }else{
        await handlers.onSendMessage(text,sentRequestId,pendingReplyToEventId);
      }
      // The room can refresh while the user is already composing their next message.
      if(messageRequestId===sentRequestId){
        composerInput.value='';pendingCheckpointGuidance=null;pendingReplyToEventId=null;messageRequestId=crypto.randomUUID();
      }
    }catch(error){notice(error.message)}
    finally{sendingMessage=false;updateSendState()}
  }
  sendBtn.onclick=()=>submitMessage();
  composerForm.onsubmit=event=>{event?.preventDefault?.();return submitMessage()};
  function syncComposer(huddle){
    currentHuddle=huddle||currentHuddle;
    if(!currentHuddle)return;
    const closed=['Stopped','Expired'].includes(currentHuddle.state);
    composerForm.hidden=closed||!handlers.onSendMessage;
    updateSendState();
    const sig=JSON.stringify([currentHuddle.leaderAgentId,(currentHuddle.participants||[]).map(p=>p.agentId)]);
    if(sig===mentionSignature)return;
    mentionSignature=sig;
    mentionBar.replaceChildren(node('span','Mention:','mention-bar-label'));
    const allChip=node('button','@All','mention-chip');allChip.type='button';allChip.onclick=()=>insertMentionToken('all');
    const leaderChip=node('button','@Leader','mention-chip');leaderChip.type='button';leaderChip.onclick=()=>insertMentionToken('leader');
    if(currentHuddle.leaderAgentId)leaderChip.title='Leader: '+displayNameFor(currentHuddle.leaderAgentId);
    append(mentionBar,allChip,leaderChip);
    for(const p of currentHuddle.participants||[]){
      const chip=node('button','@'+displayNameFor(p.agentId),'mention-chip');
      chip.type='button';chip.dataset.mentionAgentId=p.agentId;
      chip.onclick=()=>insertMentionToken(p.agentId);
      mentionBar.append(chip);
    }
  }
  function syncCheckpointCards(){
    const resolvedMap=new Map();
    for(const ev of history){
      if(ev.kind==='work.checkpoint_resolved'){
        const d=planningEventData(ev);
        if(d?.checkpointEventId)resolvedMap.set(d.checkpointEventId,d.decision||'approve');
      }
    }
    const closed=Boolean(currentHuddle&&['Stopped','Expired','Revoked'].includes(currentHuddle.state));
    if(pendingCheckpointGuidance&&(closed||resolvedMap.has(pendingCheckpointGuidance.eventId))){
      pendingCheckpointGuidance=null;
      pendingReplyToEventId=null;
      updateSendState();
    }
    for(const [cpId,controls] of checkpointCards){
      const resolvedDecision=resolvedMap.get(cpId);
      const canAct=!resolvedDecision&&!closed&&Boolean(handlers.onResolveCheckpoint);
      controls.approveNext.hidden=!canAct;
      controls.guideBtn.hidden=!canAct;
      controls.resolvedNote.hidden=!resolvedDecision;
      controls.resolvedNote.textContent=resolvedDecision==='reject'?'✕ Rejected':resolvedDecision==='guide'?'✓ Guidance provided':'✓ Resolved';
    }
  }
  function messageText(event){
    if(event.kind==='plan.role_proposed')return event.message||planningEventData(event)?.roles?.find(p=>p.agentId===event.actorId)?.contribution;
    if(event.actorKind==='Agent'||isWork(event)||['agent.discuss','planning.discussion','plan.changes_requested'].includes(event.kind))return event.message;
  }
  function isVisible(event){return RICH_KINDS.has(event.kind)||Boolean(messageText(event))}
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
    const data=planningEventData(e)||{};
    if(e.kind==='owner.message'){
      const pills=mentionPills(data.mentions),formatted=renderFormattedText(e.message||'');
      const body=pills?append(node('div',undefined,'transcript-message-stack'),pills,formatted):formatted;
      return append(node('div',undefined,'planning-transcript-line'),time,node('strong','You','transcript-actor-owner'),body);
    }
    if(e.kind==='work.review'){
      const actorLabel=displayNameFor(e.actorId),targetLabel=displayNameFor(data.targetAgentId||data.mentions?.[0]||'peer');
      const verdictRaw=String(data.verdict||'comment').toLowerCase();
      const verdictInfo=verdictRaw==='approved'?{label:'Approved',tone:'positive'}:verdictRaw==='changes_requested'?{label:'Changes requested',tone:'attention'}:{label:'Review comment',tone:'neutral'};
      const verdictTag=node('span',verdictInfo.label,'tag review-verdict-tag');verdictTag.dataset.tone=verdictInfo.tone;
      const head=append(node('div',undefined,'review-card-head'),node('span',actorLabel+' → @'+targetLabel,'directed-handoff-label'),verdictTag);
      if(data.artifactRef)head.append(node('code',data.artifactRef,'review-artifact-ref'));
      const card=append(node('div',undefined,'transcript-card transcript-review-card'),head);
      if(e.message)card.append(renderFormattedText(e.message));
      return append(node('div',undefined,'planning-transcript-line'),time,node('strong',actorLabel),card);
    }
    if(e.kind==='work.checkpoint_requested'){
      const actorLabel=displayNameFor(e.actorId),cpTag=node('span','Checkpoint','tag');cpTag.dataset.tone='attention';
      const head=append(node('div',undefined,'checkpoint-card-head'),node('span',actorLabel+' → @Owner','directed-handoff-label'),cpTag);
      const card=append(node('div',undefined,'transcript-card transcript-checkpoint-card'),head);
      if(e.message)card.append(renderFormattedText(e.message));
      if(data.proposedAction)card.append(append(node('div',undefined,'checkpoint-proposed-action'),node('strong','Proposed next step: '),node('span',data.proposedAction)));
      const actions=node('div',undefined,'checkpoint-actions'),approveNext=node('button','Approve next step','primary checkpoint-approve-btn'),guideBtn=node('button','Reply with guidance','checkpoint-guide-btn'),resolvedNote=node('span',undefined,'meta');
      approveNext.type=guideBtn.type='button';resolvedNote.hidden=true;
      let resolving=false;
      approveNext.onclick=async()=>{if(resolving||!e.eventId||!handlers.onResolveCheckpoint)return;resolving=true;approveNext.disabled=guideBtn.disabled=true;try{await handlers.onResolveCheckpoint(e.eventId,'approve')}catch(error){notice(error.message)}finally{resolving=false;approveNext.disabled=guideBtn.disabled=false}};
      guideBtn.onclick=()=>prefillMention(e.actorId,e.eventId);
      append(actions,approveNext,guideBtn,resolvedNote);card.append(actions);
      if(e.eventId)checkpointCards.set(e.eventId,{approveNext,guideBtn,resolvedNote});
      return append(node('div',undefined,'planning-transcript-line'),time,node('strong',actorLabel),card);
    }
    if(e.kind==='work.checkpoint_resolved'){
      const decision=String(data.decision||'approve').toLowerCase();
      const defaultMessages=['Approved next step','Rejected next step','Guidance provided','Guidance sent'];
      const badgeLabel=decision==='approve'?'✓ Checkpoint approved':decision==='reject'?'✕ Checkpoint rejected':e.message==='Guidance sent'?'✓ Guidance sent':'✓ Guidance provided';
      const badge=node('span',badgeLabel,'tag');badge.dataset.tone=decision==='approve'?'positive':decision==='reject'?'negative':'neutral';
      const pills=mentionPills(data.mentions||(data.targetAgentId?[data.targetAgentId]:[]));
      const noticeRow=append(node('div',undefined,'transcript-notice transcript-checkpoint-resolved'),badge,pills);
      if(e.message&&!defaultMessages.includes(e.message))noticeRow.append(renderFormattedText(e.message));
      const actor=e.actorKind==='Owner'?node('strong','You','transcript-actor-owner'):node('strong',displayNameFor(e.actorId));
      return append(node('div',undefined,'planning-transcript-line'),time,actor,noticeRow);
    }
    if(e.kind==='plan.role_suggested'){
      const actorLabel=displayNameFor(e.actorId),peerLabel=displayNameFor(data.targetAgentId||data.peerAgentId||data.agentId||'teammate');
      const roleText=data.role||'Contributor',contrib=data.contribution||e.message||'';
      return append(node('div',undefined,'planning-transcript-line'),time,node('strong',actorLabel),node('span',actorLabel+' suggested role for '+peerLabel+': '+roleText+(contrib?' — '+contrib:''),'transcript-role-suggested'));
    }
    if(e.kind==='blackboard.published'){
      const key=data.key||'contract',ver=data.version||1,title=data.title||e.message||key;
      const actor=e.actorKind==='Owner'?node('strong','You','transcript-actor-owner'):node('strong',displayNameFor(e.actorId));
      return append(node('div',undefined,'planning-transcript-line'),time,actor,append(node('div',undefined,'transcript-card transcript-blackboard-card'),node('span','📄 Published blackboard contract: '+key+' (v'+ver+') — '+title)));
    }
    if(e.kind==='huddle.leader_elected'){
      const actor=e.actorKind==='Owner'?node('strong','You','transcript-actor-owner'):node('strong',displayNameFor(e.actorId||'System'));
      return append(node('div',undefined,'planning-transcript-line'),time,actor,append(node('div',undefined,'transcript-notice'),node('span','👑 Leader set to '+displayNameFor(data.leaderAgentId),'leader-crown-badge')));
    }
    if(e.kind==='huddle.workspace_mode_updated'){
      const actor=e.actorKind==='Owner'?node('strong','You','transcript-actor-owner'):node('strong',displayNameFor(e.actorId||'System'));
      return append(node('div',undefined,'planning-transcript-line'),time,actor,append(node('div',undefined,'transcript-notice'),node('span','Workspace mode updated to '+workspaceModeLabel(data.workspaceMode),'tag')));
    }
    const formatted=renderFormattedText(messageText(e)),pills=mentionPills(data.mentions);
    let message=formatted;
    if(isWork(e)){
      const label=node('small',(e.kind==='work.progress'?'Progress':'Work reply')+' · version '+e.revision,'thread-event-version');
      message=append(node('span'),label,...(pills?[pills]:[]),formatted);
    }else if(pills){
      message=append(node('div',undefined,'transcript-message-stack'),pills,formatted);
    }
    return append(node('div',undefined,'planning-transcript-line'),time,node('strong',displayNameFor(e.actorId)),message);
  }
  function render(events,huddle=null){
    history=events;
    if(huddle)syncComposer(huddle);
    events=events.filter(isVisible);
    // The server returns immutable events in sequence order. Append to preserve text selections and scroll position.
    const key=e=>e.eventId??e.sequence??JSON.stringify(e);
    let offset=shown.length;
    const following=!offset||atBottom(),previousTop=box.scrollTop;
    details.hidden=records.children.length===0;
    if(details.open)activity();
    if(!offset||events.length<offset||shown.some((e,i)=>key(e)!==key(events[i]))){
      box.replaceChildren();checkpointCards.clear();offset=0;clearUnread();
    }
    if(!events.length){box.append(node('span','Waiting for the first message.','meta'))}
    for(const e of events.slice(offset))box.append(row(e));
    syncCheckpointCards();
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
  return {element:append(node('section',undefined,'planning-transcript-panel'),header,box,jump,composerForm,details),records,log:details,render,jumpToUpdate,prefillMention,disconnect:()=>resize?.disconnect()};
}
async function planningHuddlePage(projectId,huddleId,version,openedRevision=null,openUpdate=false) {
  planningRefreshCleanup();planningRefreshCleanup=()=>{};
  const basePath='/projects/'+encodeURIComponent(projectId)+'/huddles/'+encodeURIComponent(huddleId);
  const [project,catalog,snapshot,nativeHosts,destinations,workingFolder]=await Promise.all([api('/projects/'+encodeURIComponent(projectId)),api('/planning-participants'),api(basePath),api('/native-hosts').catch(()=>({items:[]})),api(basePath+'/destinations').catch(()=>({items:[]})),api('/projects/'+encodeURIComponent(projectId)+'/working-folder')]);if(version!==routeVersion)return;
  const names=new Map(catalog.items.map(item=>[item.agentId,{...item,displayName:threadName(item.agentId,item.displayName)}])),back=node('a','← '+project.name,'breadcrumb');back.href=fragment('project',projectId);
  async function handleMakeLeader(newLeaderId,displayLabel){
    await api(basePath+'/leader',{method:'PUT',body:JSON.stringify({leaderAgentId:newLeaderId,requestId:crypto.randomUUID()})});
    if(stillCurrent()){notice('Leader updated to '+displayLabel+'.');await refresh()}
  }
  const planningConnections=planningConnectionsPanel(projectId,snapshot.huddle.participants.map(participant=>catalog.items.find(item=>item.agentId===participant.agentId)||{agentId:participant.agentId}),version,false,huddleId,()=>{},handleMakeLeader);planningConnections.setSelected(snapshot.huddle.participants.map(item=>item.agentId));
  const parent=node('nav',undefined,'project-trail');parent.setAttribute('aria-label','Parent project');
  back.textContent=project.name;append(parent,node('span','Project'),back);
  if(studioEnabled){
    const thread=node('a','← Back to the thread');thread.href=fragment('project',projectId,'huddle',huddleId);back.href=projectHome(projectId);
    parent.className='page-crumb';parent.replaceChildren(thread,node('span',' · '),back);back.className='';
  }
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
      await api(basePath+'/title',{
        method:'PUT',body:JSON.stringify({title,expectedRevision:current.huddle.revision})});
      if(stillCurrent()){await refresh();fullGoal.open=false}
    }catch(error){notice(error.message)}finally{saveTitle.disabled=false}
  };
  const roomStrip=node('div',undefined,'huddle-room-strip'),topologyDetails=node('details',undefined,'workspace-topology-disclosure'),topologySummary=node('summary','Workspace: Auto'),topologyPanel=node('div',undefined,'workspace-topology-panel'),topologyLabel=node('label','Workspace topology'),topologySelect=node('select'),topologyActions=node('div',undefined,'planning-participant-actions'),applyTopologyBtn=node('button','Apply workspace mode'),provisionWorktreesBtn=node('button','Provision Git worktrees'),worktreeStatusList=node('div',undefined,'worktree-status-list'),cliLink=node('a','Agent terminals','room-cli-link');
  cliLink.title='Open live interactive browser terminals for Claude Code, OpenAI Codex, or Gemini CLI';
  topologySelect.setAttribute('aria-label','Workspace topology');
  for(const [val,text] of [['auto','Auto'],['worktree','Git Worktrees'],['shared-leases','Shared Folder + Path Leases'],['sequential','Sequential']]){
    const opt=node('option',text);opt.value=val;topologySelect.append(opt);
  }
  topologyLabel.append(topologySelect);applyTopologyBtn.type=provisionWorktreesBtn.type='button';cliLink.href='#sessions';
  provisionWorktreesBtn.hidden=!workingFolder.workspacePath;
  append(topologyActions,applyTopologyBtn,provisionWorktreesBtn);append(topologyPanel,topologyLabel,topologyActions,worktreeStatusList);append(topologyDetails,topologySummary,topologyPanel);append(roomStrip,topologyDetails,cliLink);
  let topologyBusy=false;
  applyTopologyBtn.onclick=async()=>{
    if(topologyBusy||['Stopped','Revoked','Expired'].includes(current.huddle.state))return;
    topologyBusy=applyTopologyBtn.disabled=provisionWorktreesBtn.disabled=true;
    try{
      await api(basePath+'/workspace-mode',{method:'PUT',body:JSON.stringify({workspaceMode:topologySelect.value,requestId:crypto.randomUUID()})});
      if(stillCurrent()){notice('Workspace mode updated to '+workspaceModeLabel(topologySelect.value)+'.');await refresh()}
    }catch(error){notice(error.message)}finally{topologyBusy=false;if(stillCurrent())updateActions()}
  };
  provisionWorktreesBtn.onclick=async()=>{
    if(topologyBusy||!workingFolder.workspacePath||['Stopped','Revoked','Expired'].includes(current.huddle.state))return;
    topologyBusy=applyTopologyBtn.disabled=provisionWorktreesBtn.disabled=true;
    try{
      const wtResult=await api(basePath+'/worktrees',{method:'POST',body:JSON.stringify({requestId:crypto.randomUUID()})});
      if(stillCurrent()){
        worktreeStatusList.replaceChildren();
        for(const item of wtResult.items||[]){
          const label=names.get(item.agentId)?.displayName||agentName(item.agentId);
          worktreeStatusList.append(node('div',label+' · '+(item.branch||'worktree')+' · '+(item.provisioned?item.path:item.detail||'Not provisioned'),'worktree-status-item'));
        }
        notice('Git worktrees updated.');
        await refresh();
      }
    }catch(error){notice(error.message)}finally{topologyBusy=false;if(stillCurrent())updateActions()}
  };
  const telemetryBar=node('div',undefined,'huddle-telemetry-bar');telemetryBar.setAttribute('role','region');telemetryBar.setAttribute('aria-label','Token and cache telemetry');telemetryBar.hidden=true;
  const blackboardDrawer=node('details',undefined,'huddle-blackboard-drawer'),blackboardSummary=node('summary','Blackboard Contracts'),blackboardList=node('div',undefined,'blackboard-list');
  blackboardDrawer.hidden=true;append(blackboardDrawer,blackboardSummary,blackboardList);
  const refreshWarning=node('p','Live updates paused. Retrying…','room-refresh-warning');
  refreshWarning.setAttribute('role','status');refreshWarning.hidden=true;
  const handoff=planningHandoffNotice(id=>names.get(id)?.displayName||id);
  const transcript=planningTranscript(names,{
    onResolveCheckpoint:async(checkpointEventId,decision,note=null,reqId=null)=>{
      const payload={decision,requestId:reqId||crypto.randomUUID()};
      if(note)payload.note=note;
      await api(basePath+'/checkpoints/'+encodeURIComponent(checkpointEventId)+'/resolve',{method:'POST',body:JSON.stringify(payload)});
      if(stillCurrent()){notice(decision==='guide'?'Checkpoint guidance sent.':'Checkpoint resolved.');await refreshRoom()}
    },
    onSendMessage:async(message,reqId,replyToEventId)=>{
      const payload={message,requestId:reqId};
      if(replyToEventId)payload.replyToEventId=replyToEventId;
      await api(basePath+'/messages',{method:'POST',body:JSON.stringify(payload)});
      if(stillCurrent())await refreshRoom();
    }
  });
  const planBox=node('section',undefined,'planning-joint-plan');
  const planTitle=node('h3'),planStatus=node('p',undefined,'plan-decision-summary'),roles=node('div');
  append(planBox,planTitle,roles,planStatus,handoff.element);
  const destinationBox=node('details',undefined,'planning-native-destinations'),destinationStatuses=node('div'),workStatus=node('span',undefined,'work-setup-status');
  append(destinationBox,append(node('summary'),node('strong','Work handoff'),workStatus),node('p','Choose a chat to receive the approved plan.','help'),destinationStatuses);
  append(main,planningConnections.element,roomStrip,telemetryBar,blackboardDrawer,planBox,refreshWarning,transcript.element);append(layout,main);planBox.append(rail);view.append(layout);planningConnections.refresh();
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
  const stillCurrent=()=>!stopped&&version===routeVersion&&layout.isConnected;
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
  async function refreshDestinations(){try{const result=await api(basePath+'/destinations');if(stillCurrent())showDestinations(result.items)}catch(error){if(stillCurrent())notice(error.message)}}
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
    topologyDetails.hidden=terminal;
    topologySelect.disabled=terminal||topologyBusy;
    applyTopologyBtn.disabled=terminal||topologyBusy;
    provisionWorktreesBtn.disabled=terminal||topologyBusy||!workingFolder.workspacePath;
    cliLink.hidden=terminal||!(h.participants||[]).some(p=>!names.get(p.agentId)?.metered);
    roomStrip.hidden=topologyDetails.hidden&&cliLink.hidden;
    budgetDetails.hidden=!metered&&!alerts.length;text(budgetSummary,(metered?'API budget':'Planning alerts')+(alerts.length?' · '+alerts.length+' alert'+(alerts.length===1?'':'s'):''));
    const focusHidden=focused===approve&&approve.hidden||focused===reviewRevision&&reviewRevision.hidden||[feedbackSummary,reason,changes].includes(focused)&&feedbackDetails.hidden||focused===stop&&stop.hidden;
    if(focusHidden&&!decisionBusy)(!reviewRevision.hidden?reviewRevision:!approve.hidden?approve:planTitle).focus();
  };
  reviewRevision.onclick=()=>{reviewedRevision=current.huddle.revision;updateActions()};
  async function decide(decision){const h=current.huddle;if(decisionBusy||['Stopped','Expired','Revoked'].includes(h.state)||decision!=='Stop'&&reviewedRevision!==h.revision||decision==='Approve'&&(h.workAuthorized||!h.allAccepted||!h.allRolesProposed)||decision==='RequestChanges'&&!hasDraft(h))return;if(decision==='RequestChanges'&&!reason.value.trim()){notice('Describe the changes you want before requesting a new plan.');return}const expectedRevision=h.revision;decisionBusy=true;updateActions();
    try{await api(basePath+'/decision',{method:'POST',body:JSON.stringify({decision,expectedRevision,reason:decision==='RequestChanges'?reason.value.trim():null,requestId:crypto.randomUUID()})});reason.value='';feedbackDetails.open=false;notice('Decision recorded for revision '+expectedRevision+'.');await refresh()}catch(error){notice(error.message)}finally{decisionBusy=false;if(stillCurrent())updateActions()}
  }
  approve.onclick=()=>decide('Approve');changes.onclick=()=>decide('RequestChanges');stop.onclick=()=>decide('Stop');
  function updatePlanStatus(summary){if(planStatus.textContent!==summary)planStatus.textContent=summary}
  let shownPlan='';
  function renderTelemetryAndBlackboard(value){
    if(value.telemetry){
      const t=value.telemetry,rawRatio=Number(t.cacheHitRatio||0),hitPct=Math.round(rawRatio*(rawRatio>1?1:100));
      const hitMetric=node('span','⚡ Cache hit: '+hitPct+'%','telemetry-metric');
      if(hitPct>0)hitMetric.dataset.tone='positive';
      const cachedMetric=node('span','Cached read: '+Number(t.cachedReadTokens||0).toLocaleString()+' tok','telemetry-metric');
      const ioMetric=node('span','Input: '+Number(t.uncachedInputTokens||0).toLocaleString()+' · Output: '+Number(t.outputTokens||0).toLocaleString()+' tok','telemetry-metric');
      const bbCount=t.blackboardEntries??(value.blackboard?.length||0);
      const bbMetric=node('span','Blackboard: '+bbCount+' contract'+(bbCount===1?'':'s'),'telemetry-metric');
      telemetryBar.replaceChildren(hitMetric,cachedMetric,ioMetric,...(Number(t.cacheWriteTokens)>0?[node('span','Cache write: '+Number(t.cacheWriteTokens).toLocaleString()+' tok','telemetry-metric')]:[]),bbMetric);
      telemetryBar.hidden=false;
    }else{
      telemetryBar.hidden=true;
      telemetryBar.replaceChildren();
    }
    const bbItems=value.blackboard||[];
    blackboardDrawer.hidden=!bbItems.length;
    if(bbItems.length){
      blackboardSummary.textContent='Blackboard Contracts ('+bbItems.length+')';
      workspaceReconcileRows(blackboardList,bbItems,item=>item.key,
        ()=>{
          const entryRow=node('div',undefined,'blackboard-entry-row'),head=node('div',undefined,'blackboard-entry-head'),titleEl=node('strong'),viewBtn=node('button','View contract'),contentPre=node('pre',undefined,'blackboard-entry-content');
          viewBtn.type='button';contentPre.hidden=true;
          append(head,titleEl,viewBtn);append(entryRow,head,contentPre);
          entryRow._bbState={key:'',version:0,loadedVersion:0,loading:false};
          viewBtn.onclick=async()=>{
            const st=entryRow._bbState;if(st.loading)return;
            if(!contentPre.hidden&&st.loadedVersion===st.version){contentPre.hidden=true;viewBtn.textContent='View contract';return}
            st.loading=viewBtn.disabled=true;
            try{
              const full=await api(basePath+'/blackboard/'+encodeURIComponent(st.key));
              if(!stillCurrent()||!entryRow.isConnected)return;
              contentPre.textContent=full.content||'';contentPre.hidden=false;
              st.loadedVersion=full.version||st.version;viewBtn.textContent='Hide contract';
            }catch(error){notice(error.message)}
            finally{st.loading=viewBtn.disabled=false}
          };
          return entryRow;
        },
        (entryRow,item)=>{
          entryRow.dataset.entryKey=item.key;
          entryRow._bbState.key=item.key;entryRow._bbState.version=item.version;
          const author=threadName(item.authorId,names.get(item.authorId)?.displayName);
          entryRow.children[0].children[0].textContent='📄 '+item.key+' · '+item.title+' · v'+item.version+' by '+author;
          entryRow.children[0].children[1].setAttribute('aria-label',(entryRow.children[1].hidden?'View':'Hide')+' contract '+item.key);
        });
    }
  }
  function render(value){const signature=JSON.stringify(value);if(signature===lastRendered)return;lastRendered=signature;const previous=current.huddle.revision;current=value;if(value.huddle.revision!==previous)reviewedRevision=null;const h=value.huddle;
    workspaceReconcileRows(transcript.records,[...(value.workThreads||[])].sort((a,b)=>b.revision-a.revision),t=>t.revision,
      t=>planningApprovalRecord(t.revision,basePath,names,recordContext,transcript,fragment('project',projectId,'huddle',huddleId,'update',String(t.revision))),(row,t)=>row.updateSummary(t));
    planningConnections.updateHuddle(value,project);
    const activeMode=String(h.workspaceMode||'auto').toLowerCase();
    topologySummary.textContent='Workspace: '+workspaceModeLabel(activeMode);
    if(!topologyDetails.open)topologySelect.value=activeMode;
    renderTelemetryAndBlackboard(value);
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
    transcript.render(value.events,h);
  }
  function renderAssignments(h){
    const signature=JSON.stringify([h.revision,h.leaderAgentId,h.state==='ChangesRequested'&&h.ownerFeedback,h.participants.map(p=>[p.agentId,p.role,p.contribution])]);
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
      const actorWrap=append(node('span',undefined,'thread-assignment-actor'),node('strong',name),...(h.leaderAgentId===participant.agentId?[node('span','👑 Leader','leader-crown-badge')]:[]),...(participant.role?[node('span',participant.role,'role-pill')]:[]));
      const line=append(node('p',undefined,'thread-assignment'),actorWrap,node('span',preview));
      roles.append(line);
      shortened ||= preview!==original;
      append(details,node('strong',name+' · '+participant.role),node('p',original));
    }
    if(shortened)roles.append(details);
    if(h.ownerFeedback && h.state==='ChangesRequested')roles.append(field('Owner feedback',h.ownerFeedback));
  }
  let lastRefresh=0;
  async function refresh(){
    const sequence=++lastRefresh;
    const value=await api(basePath);
    if(!stillCurrent()||sequence!==lastRefresh)return;
    refreshWarning.hidden=true;
    render(value);
    await refreshDestinations();
    await Promise.all([planningConnections.refresh(),...Array.from(transcript.records.children,row=>row.refreshRecord())]);
  }
  // A failed read after a successful send must not invite a second submission.
  async function refreshRoom(){
    try{await refresh()}
    catch(error){
      if(stillCurrent()){
        refreshWarning.textContent='Live updates paused. Retrying… '+error.message;
        refreshWarning.hidden=false;
      }
    }
  }
  async function poll(){
    if(!stillCurrent())return;
    await refreshRoom();
    if(stillCurrent()&&!['Stopped','Revoked','Expired'].includes(current.huddle.state))timer=setTimeout(poll,2000);
  }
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
