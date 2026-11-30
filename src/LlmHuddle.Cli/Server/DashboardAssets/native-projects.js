'use strict';
const nativeHostName=host=>({codex:'Codex',claude:'Claude',antigravity:'Antigravity'})[host]||host;
const nativeProjectSetupNeedsReview=binding=>['requested','failed','uncertain'].includes(binding?.status);
function nativeProjectTerminalLinks(binding,mount) {
  for(const [sessionId,label] of [[binding.managedSessionId,'Open '+nativeHostName(binding.host)+' project startup terminal'],[binding.defaultChatSessionId,'Open '+nativeHostName(binding.host)+' project chat terminal']]){
    if(!sessionId)continue;
    const link=node('a',label,'button-link');link.href=fragment('sessions',sessionId);mount.append(link);
  }
}

async function nativeProjectStartupLinks(projectId,version,mount) {
  const bindings=await api('/projects/'+encodeURIComponent(projectId)+'/host-projects').catch(()=>null);
  if(version!==routeVersion||!mount.isConnected||!bindings)return;
  const actions=node('div',undefined,'planning-participant-actions');
  for(const binding of bindings.items||[]){
    if(nativeProjectSetupNeedsReview(binding))mount.append(node('p',nativeHostName(binding.host)+' setup needs review. '+binding.detail,'help'));
    nativeProjectTerminalLinks(binding,actions);
  }
  if(actions.children.length)append(mount,node('p','Host terminals are separate from this shared planning thread. Follow any startup prompts in the terminal.','help'),actions);
}

function nativeProjectHostFields(hosts,initialFolder='') {
  const element=node('div',undefined,'native-project-fields'),hostLabel=node('label','Host'),host=node('select'),choose=node('option','Choose Codex, Claude or Antigravity'),modeLabel=node('label','Action'),mode=node('select'),folderLabel=node('label','Project folder (absolute path)'),folder=node('input'),detail=node('p',undefined,'help');
  choose.value='';host.append(choose);host.setAttribute('aria-label','Project host');mode.setAttribute('aria-label','Host project context');folder.setAttribute('aria-label','Host project folder');folder.value=initialFolder;folder.placeholder='Existing absolute folder';folderLabel.append(folder);hostLabel.append(host);modeLabel.append(mode);
  for(const item of hosts.items){const option=node('option',item.label||nativeHostName(item.host));option.value=item.host;option.disabled=!item.canBindFolder&&!item.canCreateNativeProject;host.append(option)}
  host.onchange=()=>{const capability=hosts.items.find(item=>item.host===host.value);mode.replaceChildren();if(capability?.canBindFolder){const option=node('option','Folder-backed context');option.value='folder';mode.append(option)}if(capability?.canCreateNativeProject){const option=node('option',capability.nativeActionLabel||(capability.host==='codex'?'Open folder in Codex':capability.host==='antigravity'?'Create Antigravity project':'Native host project'));option.value='native';mode.append(option)}mode.value=mode.options[0]?.value||'';detail.textContent=capability?(capability.detail||'Review this host’s capabilities.')+(capability.canCreateNativeProject?'':' This links a folder; it does not create a project object in the desktop app.'):''};
  const createLabel=node('label',undefined,'remember'),createFolder=node('input');createFolder.type='checkbox';append(createLabel,createFolder,node('span','Create folder if missing'));const settings=node('div');append(settings,modeLabel,folderLabel,createLabel,detail);settings.hidden=true;const selectHost=host.onchange;host.onchange=()=>{selectHost();settings.hidden=!host.value;modeLabel.hidden=mode.options.length<2};append(element,hostLabel,settings);return {element,host,mode,folder,read(){const capability=hosts.items.find(item=>item.host===host.value),workspacePath=folder.value.trim();if(!capability||!['folder','native'].includes(mode.value))throw new Error('Choose a supported host and project context.');if(mode.value==='folder'&&(!workspacePath||!/^(?:[A-Za-z]:[\\/]|\/|\\\\)/.test(workspacePath)))throw new Error('Enter an existing absolute folder for this host project.');return {host:host.value,mode:mode.value,...(workspacePath?{workspacePath}:{}),...(createFolder.checked?{createFolder:true}:{})}}};
}
async function newNativeProjectPage(version) {
  const [hosts, catalog]=await Promise.all([
    api('/native-project-hosts'),
    api('/planning-participants').catch(()=>null)
  ]);
  if(version!==routeVersion)return;
  append(view,heading('New project','Set up your project folder, choose host contexts, and start a shared planning thread.'));
  const form=node('form',undefined,'native-project-create'),nameLabel=node('label','Project name'),name=node('input'),descriptionLabel=node('label','Description (optional)'),description=node('textarea'),folderLabel=node('label','Project folder (optional)'),folder=node('input'),fieldset=node('fieldset'),submit=node('button','Create project','primary'),status=node('p',undefined,'help'),openProject=node('a','Open project','button-link');
  name.required=true;name.maxLength=200;name.setAttribute('aria-label','Project name');description.maxLength=4000;description.setAttribute('aria-label','Project description');folder.setAttribute('aria-label','Project folder (optional)');folder.placeholder='Absolute path on this computer';nameLabel.append(name);descriptionLabel.append(description);folderLabel.append(folder);fieldset.append(node('legend','Project hosts (optional)'));
  const {browse,browser,close}=projectDirectoryBrowser(folder,'/local-directories',()=>{});
  const createLabel=node('label',undefined,'remember'),createFolder=node('input');createFolder.type='checkbox';append(createLabel,createFolder,node('span','Create this folder if missing (the parent folder must exist)'));
  submit.type='submit';status.setAttribute('role','status');openProject.hidden=true;
  const planning=node('fieldset'),goalLabel=node('label','Initial planning goal'),goal=node('textarea'),skipLabel=node('label',undefined,'remember'),skip=node('input'),planningDetail=node('p',undefined,'help'),planningNote=node('p',undefined,'help');
  goal.setAttribute('aria-label','Initial planning goal');goal.maxLength=20000;goalLabel.append(goal);
  skip.type='checkbox';append(skipLabel,skip,node('span','Skip the shared planning thread for now'));
  planning.append(node('legend','Shared planning thread'));
  const participantFields=node('div');
  append(planning,skipLabel,goalLabel,participantFields,planningDetail);
  const choices=[],connected=new Set();
  const skipTerminal=node('button','Continue without the Codex chat terminal');
  skipTerminal.type='button';skipTerminal.hidden=true;
  const continueSetup=node('button','Continue after reviewing host setup');
  continueSetup.type='button';continueSetup.hidden=true;
  let project=null,createRequestId=crypto.randomUUID(),busy=false,folderSaved=false,threadRequest=null,reviewedSetup=false;
  const current=()=>signedIn&&version===routeVersion&&form.isConnected;
  const selectedHosts=()=>choices.filter(item=>item.check.checked);
  const mappedHosts=()=>selectedHosts().filter(item=>item.participants.length);
  const chosenParticipant=choice=>choice.participants.find(item=>item.agentId===choice.participant.value);
  const startsThread=()=>mappedHosts().length>=2&&!skip.checked;
  function updatePlanning() {
    const mapped=mappedHosts();
    planning.hidden=mapped.length<2;
    planningNote.hidden=selectedHosts().length<2||!planning.hidden;
    planningNote.textContent=catalog?'Select at least two hosts with a planning participant to start a shared thread.':'Planning participants are unavailable. You can still save host contexts.';
    goalLabel.hidden=participantFields.hidden=planningDetail.hidden=skip.checked;
    goal.required=startsThread();
    for(const choice of choices)choice.participantLabel.hidden=!choice.check.checked||choice.participants.length<2;
    planningDetail.textContent=mapped.map(choice=>{
      const participant=chosenParticipant(choice);
      if(!participant)return 'Choose a planning participant for '+nativeHostName(choice.host)+'.';
      return participant.displayName+(participant.canConnectPlanning?' · enable planning on the configured signed-in host.':' · use the invitation in the thread.');
    }).join(' ')+' Your approval is required before work can begin.';
    if(!project)submit.textContent=startsThread()?'Create project and start planning':'Create project';
  }

  async function bind(choice,base) {
    choice.state.textContent='Setting up '+nativeHostName(choice.host)+'…';
    try {
      const result=await api(base+'/host-projects/'+encodeURIComponent(choice.host),{method:'POST',body:JSON.stringify(choice.payload)});
      choice.binding=result;choice.done=true;
      choice.state.textContent=(nativeProjectSetupNeedsReview(result)?'Host setup needs review. ':'')+(result.detail||result.status||'Host context saved.');
      choice.retry.hidden=true;
      nativeProjectTerminalLinks(result,choice.row);
    } catch(error) {
      choice.state.textContent=error.message;
      choice.retry.hidden=false;
    }
  }

  for(const capability of hosts.items) {
    const host=capability.host, hostName=nativeHostName(host);
    const row=node('section',undefined,'native-project-host-choice'),label=node('label',undefined,'remember'),check=node('input'),mode=node('select'),state=node('p',undefined,'help'),retry=node('button','Retry '+hostName+' setup');
    const chatLabel=node('label',undefined,'remember'),startChat=node('input');
    startChat.type='checkbox';chatLabel.hidden=true;
    append(chatLabel,startChat,node('span','Start the Codex project chat in a managed terminal'));
    const participantLabel=node('label','Planning participant for '+hostName),participant=node('select');
    participant.setAttribute('aria-label','Planning participant for '+hostName);
    const participants=(catalog?.items||[]).filter(item=>!item.metered&&item.nativeHost===host);
    if(participants.length>1){const option=node('option','Choose a participant');option.value='';participant.append(option)}
    for(const item of participants){const option=node('option',item.displayName);option.value=item.agentId;participant.append(option)}
    participant.value=participant.options[0]?.value||'';
    participant.onchange=updatePlanning;
    participantLabel.append(participant);participantFields.append(participantLabel);
    check.type='checkbox';check.value=host;check.disabled=!capability.canBindFolder&&!capability.canCreateNativeProject;
    append(label,check,node('span',capability.label||hostName));mode.setAttribute('aria-label','Project context for '+hostName);
    if(capability.canBindFolder){const option=node('option','Folder context · opens when you start a chat');option.value='folder';mode.append(option)}
    if(capability.canCreateNativeProject){const option=node('option',capability.nativeActionLabel||'Open native host project');option.value='native';mode.append(option)}
    mode.value=mode.options[0]?.value||'';mode.disabled=true;retry.type='button';retry.hidden=true;
    const choice={host,row,check,mode,state,retry,startChat,participants,participant,participantLabel,done:false,payload:null,binding:null};choices.push(choice);
    mode.onchange=()=>{
      const wasHidden=chatLabel.hidden;
      chatLabel.hidden=host!=='codex'||!check.checked||mode.value!=='native';
      if(wasHidden&&!chatLabel.hidden)startChat.checked=true;
    };
    check.onchange=()=>{
      mode.disabled=!check.checked;
      if(check.checked)mode.value=capability.canCreateNativeProject?'native':'folder';
      mode.onchange();
      const detail=host==='codex'&&!capability.canCreateNativeProject?'Codex Desktop folder opening is unavailable here. Save the folder to use with a configured Codex CLI.':capability.detail;
      state.textContent=check.checked?(detail||'Review the selected host action.'):'';
      updatePlanning();
    };
    retry.onclick=()=>setup(choice);
    append(row,label,mode);
    if(host==='codex')append(row,chatLabel);
    append(row,state,retry);fieldset.append(row);
  }
  const codex=choices.find(choice=>choice.host==='codex');
  skipTerminal.onclick=()=>{if(busy)return;codex.startChat.checked=false;skipTerminal.hidden=true;return setup()};
  continueSetup.onclick=()=>{if(busy)return;reviewedSetup=true;continueSetup.hidden=true;return setup()};
  skip.onchange=updatePlanning;
  updatePlanning();
  const folderHelp=node('p','Selected hosts use this exact folder for project startup and new chats. Choose a separate folder for a new codebase.','help');
  folderHelp.id='new-project-folder-help';folder.setAttribute('aria-describedby',folderHelp.id);
  append(form,nameLabel,descriptionLabel,folderLabel,folderHelp,browse,browser,createLabel,fieldset,node('p','Folder contexts open when you start a host chat. The optional Codex chat terminal is separate from shared planning. Finish any native startup prompts yourself.','help'),planningNote,planning,status,submit,continueSetup,skipTerminal,openProject);
  view.append(form);
  const change=()=>{if(!project)createRequestId=crypto.randomUUID()};
  name.oninput=description.oninput=change;
  form.onsubmit=event=>{event.preventDefault();return setup()};
  async function setup(retryChoice) {
    if(busy)return;
    if(!name.value.trim()){status.textContent='Enter a project name.';return}
    const selected=selectedHosts();
    const workspacePath=folder.value.trim();
    if(!workspacePath&&(selected.length||createFolder.checked)){
      status.textContent='Enter or browse for a project folder.';
      return;
    }
    const participants=startsThread()?mappedHosts().map(chosenParticipant):[];
    if(participants.length&&(!goal.value.trim()||participants.some(item=>!item))){
      status.textContent='Enter a planning goal and choose a participant for each mapped host.';
      return;
    }
    busy=submit.disabled=browse.disabled=folder.readOnly=name.readOnly=description.readOnly=fieldset.disabled=planning.disabled=createFolder.disabled=true;
    close();
    status.textContent='';
    try{
      if(!project){
        project=await api('/projects',{method:'POST',body:JSON.stringify({name:name.value.trim(),description:description.value.trim(),requestId:createRequestId})});
        for(const choice of choices)choice.check.disabled=choice.mode.disabled=choice.startChat.disabled=true;
        openProject.href=fragment('project',project.projectId);
        submit.textContent='Finish project setup';
        if(participants.length)threadRequest={goal:goal.value.trim(),agentIds:participants.map(item=>item.agentId),requestId:crypto.randomUUID(),requireManualApproval:true};
      }
      const base='/projects/'+encodeURIComponent(project.projectId);
      if(!folderSaved){
        if(workspacePath){
          const result=await api(base+'/working-folder',{method:'PUT',body:JSON.stringify({workspacePath,createFolder:createFolder.checked})});
          folder.value=result.workspacePath;
        }
        folderSaved=true;
        createFolder.disabled=true;
        openProject.hidden=false;
        for(const choice of selected)choice.payload={mode:choice.mode.value,workspacePath:folder.value,requestId:crypto.randomUUID()};
      }
      for(const choice of retryChoice?[retryChoice]:selected)if(!choice.done)await bind(choice,base);
      await workspaceRefreshProjects(true).catch(()=>{});
      if(!current())return;
      if(selected.some(choice=>!choice.done)){
        status.textContent='The project already exists. Retry only the host setups that failed.';
        return;
      }
      if(!reviewedSetup&&selected.some(choice=>nativeProjectSetupNeedsReview(choice.binding))){
        status.textContent='Review the setup result and inspect the host before continuing. Huddle keeps the original startup receipt.';
        continueSetup.hidden=false;
        return;
      }
      if(codex?.startChat.checked&&codex.payload?.mode==='native'&&['opened','confirmed'].includes(codex.binding?.status)&&!codex.binding.defaultChatSessionId){
        try {
          const result=await api(base+'/host-projects/codex/chats',{method:'POST',body:JSON.stringify({mode:'new',requestId:codex.payload.requestId,projectDefault:true})});
          if(result.workflow!=='interactive-chat'||!result.sessionId)throw new Error('The host did not confirm a terminal session.');
          codex.binding.defaultChatSessionId=result.sessionId;
          nativeProjectTerminalLinks(codex.binding,codex.row);
          skipTerminal.hidden=true;
        }catch(error){
          status.textContent='The Codex chat terminal could not be confirmed. Retry or continue to the project. '+error.message;
          skipTerminal.hidden=false;
          return;
        }
      }
      if(threadRequest){
        status.textContent='Connecting planning hosts and creating the shared thread…';
        for(const participant of participants.filter(item=>item.canConnectPlanning&&!connected.has(item.agentId))){
          await api(base+'/planning-connections/'+encodeURIComponent(participant.agentId),{method:'PUT',body:JSON.stringify({enabled:true,onlyIfMissing:true})});
          connected.add(participant.agentId);
        }
        const result=await api(base+'/huddles',{method:'POST',body:JSON.stringify(threadRequest)});
        const huddleId=(result.huddle||result).huddleId;
        if(!huddleId)throw new Error('The server did not confirm the thread ID.');
        if(current())location.hash=fragment('project',project.projectId,'huddle',huddleId);
      }else location.hash=fragment('project',project.projectId);
    }catch(error){
      status.textContent=project&&!folderSaved?'Project created. Save its folder to finish setup. '+error.message:
        threadRequest?'Project created. Retry to finish the shared planning thread. '+error.message:error.message;
    }finally{
      busy=submit.disabled=false;
      browse.disabled=folder.readOnly=folderSaved;
      name.readOnly=description.readOnly=Boolean(project);
      fieldset.disabled=false;
      planning.disabled=Boolean(project);
      createFolder.disabled=folderSaved;
    }
  }
}

async function renderProjectHostWorkspace(project,version,section) {
  const body=node('div');
  append(body,node('p','Browse or start a separate conversation in an installed app.','help'));
  section.append(body);
  try{const [hosts,bindings,folder]=await Promise.all([api('/native-project-hosts'),api('/projects/'+encodeURIComponent(project.projectId)+'/host-projects'),api('/projects/'+encodeURIComponent(project.projectId)+'/working-folder')]);if(version!==routeVersion||!section.isConnected)return;const fields=nativeProjectHostFields(hosts,folder.workspacePath||''),save=node('button','Browse chats in this folder'),status=node('p',undefined,'help'),picker=node('div');save.type='button';save.hidden=true;append(body,fields.element,save,status,picker);let bindingItems=bindings.items||[],fingerprint='',requestId='';
    const originalChange=fields.host.onchange;fields.host.onchange=()=>{originalChange();save.hidden=!fields.host.value;updateAction();const binding=bindingItems.find(item=>item.host===fields.host.value);fields.folder.value=binding?.workspacePath||folder.workspacePath||'';picker.replaceChildren();if(binding)renderNativeProjectChatPicker(project,binding,null,version,picker).catch(error=>status.textContent=error.message)};
    const updateAction=()=>{const capability=hosts.items.find(item=>item.host===fields.host.value);save.textContent=fields.mode.value==='native'?(capability?.nativeActionLabel||'Run native project startup'):'Browse chats in this folder'};const invalidatePicker=()=>{picker.replaceChildren();status.textContent='Choose the action above to load chats for this folder.'};fields.folder.oninput=invalidatePicker;fields.mode.onchange=()=>{invalidatePicker();updateAction()};
    save.onclick=async()=>{try{const selection=fields.read(),serialized=JSON.stringify(selection);if(serialized!==fingerprint){fingerprint=serialized;requestId=crypto.randomUUID()}save.disabled=fields.host.disabled=fields.mode.disabled=fields.folder.disabled=true;const binding=await api('/projects/'+encodeURIComponent(project.projectId)+'/host-projects/'+encodeURIComponent(selection.host),{method:'POST',body:JSON.stringify({...selection,host:undefined,requestId})});bindingItems=bindingItems.filter(item=>item.host!==selection.host).concat(binding);status.textContent=binding.detail||'Host folder context saved. No chat was started.';picker.replaceChildren();await renderNativeProjectChatPicker(project,binding,null,version,picker)}catch(error){status.textContent=error.message}finally{save.disabled=fields.host.disabled=fields.mode.disabled=fields.folder.disabled=false}};
    if(bindingItems.length===1){fields.host.value=bindingItems[0].host;fields.host.onchange()}
  }catch(error){if(version===routeVersion)empty(body,'Host chat setup is unavailable. '+error.message)}
}

async function renderNativeProjectChatPicker(project,binding,catalog,version,mount) {
  const panel=node('section',undefined,'native-chat-picker'),status=node('p','Loading host chat metadata…','help');panel.append(status);mount.append(panel);const current=()=>version===routeVersion&&signedIn&&panel.isConnected,base='/projects/'+encodeURIComponent(project.projectId)+'/host-projects/'+encodeURIComponent(binding.host)+'/chats';
  nativeProjectTerminalLinks(binding,panel);
  if(binding.workspacePath)panel.append(node('code','Host chat folder: '+binding.workspacePath));if(binding.detail)panel.append(node('p',binding.detail,'help'));if(binding.kind==='native'&&!binding.nativeProjectId)panel.append(node('p','Native project startup was requested; a native project ID has not been confirmed.','meta'));
  const result=await api(base);if(!current())return;status.textContent=result.detail||'Select a chat explicitly or start a new interactive chat.';panel.append(node('p','Opening a supported chat starts the interactive host terminal using its current login. No prompt is sent. Host permissions may appear. This does not connect planning or approve work.','help'));
  const searchLabel=node('label','Find a host chat'),search=node('input'),chatLabel=node('label','Existing host chat'),chats=node('select'),preview=node('section',undefined,'native-chat-choice'),actions=node('div',undefined,'planning-participant-actions'),start=node('button','Start new '+nativeHostName(binding.host)+' chat'),open=node('button','Open selected '+nativeHostName(binding.host)+' chat');search.type='search';search.placeholder='Search titles and summaries';search.setAttribute('aria-label','Find a host chat');chats.setAttribute('aria-label','Existing host chat');searchLabel.append(search);chatLabel.append(chats);start.type=open.type='button';start.disabled=!result.canStartNew;open.disabled=true;append(actions,start,open);append(panel,searchLabel,chatLabel,preview,actions);
  const labelFor=item=>item.title||item.summary||(item.preview?'Preview: '+item.preview:item.label)||'Untitled chat';const items=result.items||[],counts=new Map();for(const item of items){const title=labelFor(item);counts.set(title,(counts.get(title)||0)+1)}let selection='',fingerprint='',requestId='',busy=false;
  function showSelection(){selection=chats.value;const item=items.find(item=>item.nativeId===selection);preview.replaceChildren();open.disabled=busy||!item||!result.canOpenExisting;if(item){append(preview,node('strong',item.title||item.label||'Untitled chat'),node('p',item.summary?'Host summary: '+item.summary:item.preview?'Metadata preview: '+item.preview:'No summary available.','help'),node('code',item.nativeId),node('p',(item.provenance||'Host metadata')+(item.lastActiveUtc?' · '+date(item.lastActiveUtc):''),'meta'))}else empty(preview,items.length?'Choose the exact chat to open.':'No matching host chats were found for this project folder.');}
  function filter(){const previous=selection,query=search.value.trim().toLowerCase();chats.replaceChildren();const placeholder=node('option','Choose an existing chat');placeholder.value='';chats.append(placeholder);for(const item of items.filter(item=>[item.title,item.label,item.summary,item.preview,item.nativeId].join(' ').toLowerCase().includes(query))){const title=labelFor(item),option=node('option',title.slice(0,90)+(counts.get(title)>1?' · '+item.nativeId.slice(0,8):''));option.value=item.nativeId;chats.append(option)}chats.value=Array.from(chats.options).some(option=>option.value===previous)?previous:'';showSelection()}
  search.oninput=filter;chats.onchange=showSelection;filter();if(!result.canStartNew&&!result.canOpenExisting)panel.append(node('p','This host does not support interactive chat opening here. Listed planning-only metadata is not an interactive destination.','help'));
  async function launch(mode){if(busy)return;if(mode==='existing'&&!selection)return;const body={mode,...(mode==='existing'?{nativeId:selection}:{})},serialized=JSON.stringify(body);if(serialized!==fingerprint){fingerprint=serialized;requestId=crypto.randomUUID()}busy=true;start.disabled=open.disabled=true;try{const value=await api(base,{method:'POST',body:JSON.stringify({...body,requestId})});if(!current())return;if(value.workflow!=='interactive-chat'||!value.sessionId)throw new Error('The host did not confirm an interactive chat session. No delivery or planning reply is inferred.');location.hash=fragment('sessions',value.sessionId)}catch(error){if(current())status.textContent=error.message}finally{busy=false;if(current()){start.disabled=!result.canStartNew;showSelection()}}}
  start.onclick=()=>launch('new');open.onclick=()=>launch('existing');
}
