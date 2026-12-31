'use strict';
const nativeHostName=host=>({codex:'Codex',claude:'Claude',antigravity:'Antigravity',gemini:'Gemini CLI',agy:'Antigravity CLI',cursor:'Cursor',ollama:'Ollama'})[host]||host;
const nativeHostTitle=(host,label)=>(label&&label!==host)?label:({codex:'ChatGPT / Codex',claude:'Claude / Claude CLI',antigravity:'Antigravity',gemini:'Gemini CLI',agy:'Antigravity CLI',cursor:'Cursor',ollama:'Ollama'})[host]||label||host;
// The tools whose agents Huddle can start itself. Others connect through MCP.
const TEAM_HOSTS=['codex','claude','gemini','antigravity'];
const teamAgent=item=>({host:planningNativeHostId(item)==='agy'?'antigravity':planningNativeHostId(item),...(item.registered?{agentId:item.agentId}:{})});
const teamStatusLabel=status=>({ready:'Ready',completed:'Ready',cancelled:'Ready',dispatching:'Answering…',failed:'Failed','waiting-for-host':'Not available',uncertain:'No answer confirmed'})[status]||humanWords(status);
const teamProblem=agent=>['failed','waiting-for-host'].includes(agent.status);
const nativeProjectSetupNeedsReview=binding=>['requested','failed','uncertain'].includes(binding?.status);
function nativeHostPresentation(host, capability) {
  const catalog = {
    antigravity: {
      vendor: 'Google',
      tip: 'Google Antigravity Desktop (Neon / Carbon) or agy CLI — connects directly to this project folder.'
    },
    gemini: {
      vendor: 'Google',
      tip: 'Google Gemini CLI — runs planning and approved coding turns directly in this folder.'
    },
    agy: {
      vendor: 'Google',
      tip: 'Google Antigravity CLI (agy) — folder-scoped planning and execution.'
    },
    codex: {
      vendor: 'OpenAI',
      tip: 'OpenAI ChatGPT / Codex Desktop or Codex CLI — bind the folder or open a project chat.'
    },
    claude: {
      vendor: 'Anthropic',
      tip: 'Anthropic Claude Desktop or Claude CLI — works directly in your folder (.claude, .mcp.json, CLAUDE.md).'
    },
    cursor: {
      vendor: 'Cursor',
      tip: 'Cursor IDE / CLI — connects via folder & local MCP.'
    },
    ollama: {
      vendor: 'Local',
      tip: 'Local Ollama models — runs locally with zero cloud token spend.'
    }
  };
  const base = catalog[host] || {
    vendor: capability?.vendor || 'Custom',
    tip: 'Connects this AI tool to your project folder.'
  };
  return {
    vendor: capability?.vendor || base.vendor,
    badge: capability?.surfaceSummary || (capability?.available ? 'Detected' : 'Via MCP'),
    tip: base.tip
  };
}
function nativeProjectTerminalLinks(binding,mount) {
  if(binding.host==='codex'&&binding.kind==='desktop'&&!binding.defaultThreadId){
    const panel=node('section'),open=node('a','Review folder in Codex','button-link'),link=node('button','Link default chat'),status=node('span');
    status.setAttribute('role','status');
    const prompt='Huddle setup '+binding.bindingId+'. This is the default project chat. Reply Ready and wait for an approved assignment.';
    open.href='codex://threads/new?path='+encodeURIComponent(binding.workspacePath)+'&prompt='+encodeURIComponent(prompt);
    link.type='button';
    link.onclick=async()=>{
      link.disabled=true;
      try{
        const confirmed=await api('/projects/'+encodeURIComponent(binding.projectId)+'/host-projects/codex/default-thread',{method:'POST'});
        if(!confirmed.defaultThreadId)throw new Error(confirmed.detail);
        panel.remove();nativeProjectTerminalLinks(confirmed,mount);
      }catch(error){status.textContent=error.message;link.disabled=false}
    };
    append(panel,node('h3','Codex folder access'),node('code',binding.workspacePath),
      node('p','Review any folder permission request in Codex. Send the prefilled message there, then link the chat here.','help'),
      open,link,status);
    mount.append(panel);
    return;
  }
  if(binding.host==='codex'&&binding.defaultThreadId){
    const link=node('a','Open Codex chat','button-link');
    link.href='codex://threads/'+encodeURIComponent(binding.defaultThreadId);
    mount.append(link);
    if(binding.kind==='desktop'){
      const access=node('details'),review=node('a','Review in Codex','button-link');
      review.href=link.href;
      append(access,node('summary','Codex folder access'),node('code',binding.workspacePath),
        node('p','Codex handles permissions for this folder.','help'),review);
      mount.append(access);
    }
  }
  if(binding.host==='claude'&&binding.defaultThreadId){
    const link=node('a','Open Claude chat','button-link');
    link.href='claude://claude.ai/epitaxy/local_'+encodeURIComponent(binding.defaultThreadId);
    link.title='Opens the chat in the Claude app';
    mount.append(link);
  }
  let terminalMount=mount;
  if(binding.host==='antigravity'&&binding.kind==='native'&&binding.status==='opened'&&!binding.defaultThreadId){
    const help=node('details'),open=node('a','Open in Antigravity Desktop','button-link');
    const check=node('button','Check for default chat'),status=node('span',undefined,'help');
    check.type='button';status.setAttribute('role','status');
    check.onclick=async()=>{
      check.disabled=true;
      try{
        const bindings=await api('/projects/'+encodeURIComponent(binding.projectId)+'/host-projects');
        if(!help.isConnected)return;
        const latest=bindings.items.find(item=>item.bindingId===binding.bindingId);
        if(latest?.defaultThreadId){help.remove();nativeProjectTerminalLinks(latest,mount)}
        else status.textContent='Still waiting for the default chat in this project.';
      }catch(error){status.textContent=error.message}finally{check.disabled=false}
    };
    const marker='Huddle setup '+binding.bindingId+'.';
    open.href='antigravity://open?prompt='+encodeURIComponent(marker+' This is the default project chat. Reply Ready and wait for an approved assignment.');
    append(help,node('summary','Antigravity default chat · Awaiting confirmation'),
      check,status,node('p','To finish manually, select this project in Antigravity Desktop and send the prefilled message.','help'),open);
    mount.append(help);
    terminalMount=help;
  }else if(binding.host==='antigravity'&&binding.defaultThreadId){
    mount.append(node('span','Antigravity default chat linked','meta'));
  }
  for(const [sessionId,label] of [[binding.managedSessionId,binding.host==='antigravity'?'Open Antigravity CLI':'Open project terminal'],[binding.defaultChatSessionId,'Open '+nativeHostName(binding.host)+' project chat terminal']]){
    if(!sessionId)continue;
    const link=node('a',label,'button-link');link.href=fragment('sessions',sessionId);terminalMount.append(link);
  }
}

async function nativeProjectStartupLinks(projectId,version,mount) {
  const bindings=await api('/projects/'+encodeURIComponent(projectId)+'/host-projects').catch(()=>null);
  if(version!==routeVersion||!mount.isConnected||!bindings)return;
  const actions=node('div',undefined,'planning-participant-actions');
  for(const binding of bindings.items||[]){
    if(nativeProjectSetupNeedsReview(binding))mount.append(node('p',nativeHostName(binding.host)+' setup needs review. '+binding.detail,'help'));
    nativeProjectTerminalLinks(binding,actions);
    if(binding.host==='codex'&&!binding.defaultThreadId&&['opened','folder-bound'].includes(binding.status)){
      const create=node('button','Create Codex project and chat');
      create.type='button';
      create.onclick=async()=>{
        create.disabled=true;
        try{
          const result=await api('/projects/'+encodeURIComponent(projectId)+'/host-projects/codex/default-thread',{method:'POST'});
          if(version!==routeVersion||!mount.isConnected)return;
          if(result.defaultThreadId){nativeProjectTerminalLinks({...result,defaultChatSessionId:null},actions);create.remove()}
          else notice(result.detail);
        }catch(error){notice(error.message)}finally{create.disabled=false}
      };
      actions.append(create);
    }
  }
  if(actions.children.length)mount.append(actions);
}

/** The ways to begin, as one row of tabs on top of their pages. */
const START_WAYS=[['#new-project','Something new'],['#pair-chats','Chats I already have'],['#related-projects','Two related projects']];
function startWays(here){
  const row=node('div',undefined,'start-ways');row.hidden=!studioEnabled;
  for(const [href,title] of START_WAYS){const link=node('a',title);link.href=href;if(href===here)link.setAttribute('aria-current','page');row.append(link)}
  return row;
}
async function newNativeProjectPage(version) {
  const [hosts, catalog]=await Promise.all([
    api('/native-project-hosts'),
    api('/planning-participants').catch(()=>null)
  ]);
  if(version!==routeVersion)return;
  const tip=text=>typeof infoTip==='function'?infoTip(text):node('span','?','info-tip');
  append(view,heading('Start','Say what you want. The agents you choose work on it together.'),startWays('#new-project'));
  const request=node('textarea'),requestField=append(node('div',undefined,'guided-field'),append(node('label','What do you want to do?'),request),node('p','The agents you choose start on this right away.','help'));
  request.setAttribute('aria-label','What do you want to do?');request.maxLength=8000;request.rows=4;request.placeholder='e.g. Build a small web app that tracks my invoices.';
  const form=node('form',undefined,'native-project-create'),nameField=node('div',undefined,'guided-field'),nameLabel=node('label','Project name'),name=node('input'),descriptionField=node('div',undefined,'guided-field'),descriptionLabel=node('label','Description (optional)'),description=node('textarea'),folderField=node('div',undefined,'guided-field'),folderLabel=node('label','Folder'),folder=node('input'),fieldset=node('fieldset',undefined,'host-fieldset'),hostGrid=node('div',undefined,'host-tile-grid'),submit=node('button','Create project','primary'),status=node('p',undefined,'help'),openProject=node('a','Open project','button-link');
  name.required=true;name.maxLength=200;name.setAttribute('aria-label','Project name');name.placeholder='e.g. Billing API';
  description.maxLength=4000;description.rows=2;description.setAttribute('aria-label','Project description');description.placeholder='Optional notes (e.g. .NET + React API)';
  folder.setAttribute('aria-label','Project folder (optional)');folder.placeholder='e.g. C:\\projects\\billing-api';
  nameLabel.append(name);
  const nameExamples=node('div',undefined,'example-chips');
  nameExamples.append(node('span','Try:','example-chips-label'));
  for(const sample of ['Billing API','Web App','Security Review']){
    const chip=node('button',sample,'example-chip');chip.type='button';
    chip.onclick=()=>{if(name.readOnly)return;name.value=sample;if(name.oninput)name.oninput();name.focus()};
    nameExamples.append(chip);
  }
  append(nameField,append(node('div',undefined,'field-heading-row'),nameLabel,tip('Shown in the sidebar and shared with connected models.')),nameExamples);
  descriptionLabel.append(description);
  append(descriptionField,descriptionLabel);
  folderLabel.append(folder);
  const {browse,browser,close}=projectDirectoryBrowser(folder,'/local-directories',()=>{ownFolder=true});
  browse.className='compact-browse-btn';
  const createLabel=node('label',undefined,'remember'),createFolder=node('input');createFolder.type='checkbox';append(createLabel,createFolder,node('span','Create this folder if missing (the parent folder must exist)'));
  const folderActions=node('div',undefined,'folder-inline-controls');
  append(folderActions,browse,createLabel);
  append(folderField,append(node('div',undefined,'field-heading-row'),folderLabel,tip('Local repo root. Models inspect it read-only during planning and edit or create Git worktrees here after approval.')),folderActions,browser);
  const hostLegend=node('legend','Agents');
  fieldset.append(
    hostLegend,
    append(node('div',undefined,'field-heading-row'),
      node('p','You can add more later.','help'),
      tip('Tools that are not installed on this computer are not shown.')
    ),
    hostGrid
  );
  submit.type='submit';status.setAttribute('role','status');openProject.hidden=true;
  const planning=node('fieldset'),goalLabel=node('label','Goal for a first work thread (optional)'),goal=node('textarea'),planningDetail=node('p',undefined,'help');
  const team=node('fieldset'),{element:teamOptions,worktrees,edits}=projectTeamOptions();
  append(team,node('legend','Working together'),node('p','Every project starts with a General thread. Your message there goes to all agents or only to the ones you choose, and they answer straight away.','help'),teamOptions);
  // The last choice is the default for the next project.
  const approval=node('fieldset'),APPROVAL_KEY='huddle-approval',remembered=()=>{try{return localStorage.getItem(APPROVAL_KEY)}catch{return null}};
  const approve=(value,title,note)=>{const input=node('input');input.type='radio';input.name='start-approval';input.value=value;approval.append(append(node('label',undefined,'remember'),input,node('span',title+' '+note)));return input};
  approval.append(node('legend','When the agents have a plan'));
  const auto=approve('auto','Start automatically.','They stop only if a design or decision needs your approval.'),ask=approve('ask','Ask me first.','Every plan waits for you.');
  ask.checked=remembered()==='ask';auto.checked=!ask.checked;
  approval.append(node('p','Your choice is kept for the next project. You can change it at the top of a thread.','help'));
  goal.setAttribute('aria-label','Goal for a first work thread');goal.maxLength=20000;goal.rows=2;goal.placeholder='e.g. Design DB schema (Claude), API & auth (Neon), and review (Codex/Astra).';goalLabel.append(goal);
  planning.append(node('legend','Planning'));
  const participantFields=node('div');
  append(planning,goalLabel,participantFields,planningDetail);
  const more=append(node('details'),node('summary','More options'),nameField,descriptionField,team,planning);
  const choices=[];
  let showRoles=()=>{};
  const continueSetup=node('button','Continue after reviewing host setup');
  continueSetup.type='button';continueSetup.hidden=true;
  const modeId=crypto.randomUUID();
  let project=null,createRequestId=crypto.randomUUID(),busy=false,folderSaved=false,threadRequest=null,teamRequest=null,startRequest=null,reviewedSetup=false;
  const current=()=>version===routeVersion&&form.isConnected;
  const selectedHosts=()=>choices.filter(item=>item.check.checked);
  const mappedHosts=()=>selectedHosts().filter(item=>item.participants.length);
  const chosenParticipant=choice=>choice.participants.find(item=>item.agentId===choice.participant.value);
  const threadGoal=()=>goal.value.trim();
  const startsThread=()=>mappedHosts().length>=2&&Boolean(goal.value.trim());
  const teamChoices=()=>selectedHosts().filter(item=>TEAM_HOSTS.includes(item.host));
  function updatePlanning() {
    showRoles();
    const mapped=mappedHosts();
    planning.hidden=mapped.length<2;
    team.hidden=!teamChoices().length;
    for(const choice of choices)choice.participantLabel.hidden=!choice.check.checked||choice.participants.length<2;
    planningDetail.textContent=mapped.map(choice=>{
      const participant=chosenParticipant(choice);
      if(!participant)return 'Choose a planning participant for '+choice.shortName+'.';
      return participant.displayName;
    }).join(' · ');
    if(!project)submit.textContent=startsThread()?'Create project and start planning':'Create project';
  }

  async function bind(choice,base) {
    choice.state.textContent='Setting up '+choice.shortName+'…';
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

  // The agents that can run come first, and those that cannot are left out.
  const usual=item=>['codex','claude'].indexOf(item.host)+1||9;
  for(const capability of [...hosts.items].sort((a,b)=>usual(a)-usual(b))) {
    const host=capability.host, displayLabel=nativeHostTitle(host,capability.label), shortName=nativeHostName(host), meta=nativeHostPresentation(host,capability);
    const row=node('section',undefined,'native-project-host-choice'),headRow=node('div',undefined,'host-card-head'),label=node('label',undefined,'remember host-tile-label'),check=node('input'),titleWrap=node('span',undefined,'host-tile-title'),badges=node('div',undefined,'host-card-badges'),modeWrap=node('div',undefined,'host-mode-picker'),mode=node('select'),state=node('p',undefined,'help host-card-state'),retry=node('button','Retry '+shortName+' setup');
    row.dataset.host=host;row.dataset.selected='false';row.hidden=studioEnabled&&!capability.available;
    const vendorSpan=node('small',meta.vendor,'host-vendor-inline');
    const availBadge=node('span',meta.badge,'tag host-status-pill');
    availBadge.dataset.tone=capability.available?'positive':'neutral';
    append(badges,availBadge,tip(meta.tip));
    const threadLabel=node('label',shortName+' chat ID'),threadId=node('input');
    threadId.setAttribute('aria-label',shortName+' chat ID');
    const suggestions=node('datalist');
    suggestions.id='mapped-chats-'+host;
    threadId.setAttribute('list',suggestions.id);
    threadId.placeholder='Chat UUID or choose mapped chat';
    threadLabel.append(threadId,suggestions);threadLabel.hidden=true;
    let loadingChats=false;
    threadId.onfocus=async()=>{
      if(loadingChats||suggestions.children.length)return;
      loadingChats=true;
      try{
        const result=await api('/native-project-hosts/'+encodeURIComponent(host)+'/mapped-chats');
        for(const chat of result.items){
          const option=node('option',chat.projectName);option.value=chat.threadId;suggestions.append(option);
        }
      }catch(error){state.textContent='Could not load mapped chats. Paste a chat ID to continue.'}
      finally{loadingChats=false}
    };
    const participantLabel=node('label','Planning participant for '+shortName),participant=node('select');
    participant.setAttribute('aria-label','Planning participant for '+shortName);
    const participants=(catalog?.items||[]).filter(item=>!item.metered&&item.nativeHost===host);
    if(participants.length>1){const option=node('option','Choose a participant');option.value='';participant.append(option)}
    for(const item of participants){const option=node('option',item.displayName);option.value=item.agentId;participant.append(option)}
    participant.value=participant.options[0]?.value||'';
    participant.onchange=updatePlanning;
    participantLabel.append(participant);participantFields.append(participantLabel);
    check.type='checkbox';check.value=host;check.disabled=!capability.canBindFolder&&!capability.canCreateNativeProject;
    append(label,check,agentPicture({host,nativeHost:host}),node('span',displayLabel));
    append(titleWrap,label,vendorSpan);
    append(headRow,titleWrap,badges);
    mode.setAttribute('aria-label','Project context for '+shortName);
    if(capability.canBindFolder){const option=node('option','Use with project folder');option.value='folder';mode.append(option)}
    if(capability.canCreateNativeProject){const option=node('option',capability.nativeActionLabel||'Create project and chat');option.value='native';mode.append(option)}
    if(capability.canCreateNativeProject&&['codex','antigravity'].includes(host)){
      const existing=node('option','Use existing chat ID');existing.value='existing';mode.append(existing);
      if(host==='codex'){const move=node('option','Move existing chat here');move.value='move';mode.append(move)}
    }
    if(host==='codex'&&capability.desktopChatSetup){const option=node('option','Open in Codex Desktop');option.value='desktop';mode.append(option)}
    const singleFolderOnly=mode.options.length<=1&&mode.options[0]?.value==='folder';
    mode.value=mode.options[0]?.value||'';mode.hidden=true;mode.disabled=true;
    modeWrap.hidden=true;state.hidden=true;retry.type='button';retry.hidden=true;
    append(modeWrap,node('span','Mode','field-sublabel'),mode);
    const choice={host,shortName,row,check,mode,state,retry,threadId,participants,participant,participantLabel,done:false,payload:null,binding:null};choices.push(choice);
    mode.onchange=()=>{
      threadLabel.hidden=!check.checked||!['existing','move'].includes(mode.value);
      threadId.required=!threadLabel.hidden;
    };
    // A new project and chat is what nearly everyone wants, so the other ways are under More options.
    const showMode=()=>{mode.hidden=modeWrap.hidden=!check.checked||singleFolderOnly||!more.open};
    more.addEventListener('toggle',showMode);
    check.onchange=()=>{
      row.dataset.selected=check.checked?'true':'false';
      mode.disabled=!check.checked;
      if(check.checked)mode.value=capability.canCreateNativeProject?'native':'folder';
      showMode();
      mode.onchange();
      state.textContent='';state.hidden=true;
      updatePlanning();
    };
    retry.onclick=()=>setup(choice);
    append(row,headRow,modeWrap,threadLabel,state,retry);
    if(host==='antigravity'&&capability.desktopInstalled&&!capability.cliInstalled)row.append(node('p',capability.detail,'help'));
    hostGrid.append(row);
  }
  const origBind=bind;
  async function bindWithState(choice,base){choice.state.hidden=false;await origBind(choice,base);choice.state.hidden=!choice.state.textContent}
  continueSetup.onclick=()=>{if(busy)return;reviewedSetup=true;continueSetup.hidden=true;return setup()};
  goal.oninput=updatePlanning;
  updatePlanning();
  // The request fills in the rest. What the owner typed or ticked is kept.
  let ownName=false,ownFolder=false,picked=false;
  const fill=()=>{
    if(project)return;
    if(!ownName)name.value=request.value.trim().split(/\s+/).slice(0,6).join(' ').replace(/[.,;:!?]+$/,'').slice(0,60);
    const slug=name.value.toLowerCase().replace(/[^a-z0-9]+/g,'-').replace(/^-+|-+$/g,'').slice(0,50);
    if(!ownFolder&&projectsFolder&&request.value.trim()){folder.value=slug?projectsFolder.replace(/[\\/]+$/,'')+(projectsFolder.includes('\\')?'\\':'/')+slug:'';createFolder.checked=Boolean(slug)}
  };
  function pick(){
    if(picked)return;
      picked=true;
      if(!selectedHosts().length)for(const choice of choices)if(['codex','claude'].includes(choice.host)&&!choice.check.disabled&&hosts.items.find(h=>h.host===choice.host).available){choice.check.checked=true;choice.check.onchange()}
  }
  request.oninput=()=>{
    if(request.value.trim())pick();
    fill();change();
  };
  folder.oninput=()=>{ownFolder=true};
  const roles=typeof roleFields==='function'&&studioEnabled?roleFields([]):null;
  if(roles){fieldset.append(roles.element);showRoles=()=>{const chosen=selectedHosts();roles.element.hidden=chosen.length<2;roles.show(chosen.map(c=>({id:c.host,name:c.shortName})))}}
  append(form,requestField,fieldset,approval,folderField,more,status,submit,continueSetup,openProject);
  view.append(form);if(studioEnabled)pick();
  const change=()=>{if(!project)createRequestId=crypto.randomUUID()};
  name.oninput=()=>{ownName=true;fill();change()};description.oninput=change;
  form.onsubmit=event=>{event.preventDefault();return setup()};
  async function setup(retryChoice) {
    if(busy)return;
    if(!name.value.trim()){more.open=true;status.textContent='Say what you want to do, or enter a project name.';return}
    const selected=selectedHosts();
    if(request.value.trim()&&!teamChoices().length){status.textContent='Choose at least one agent for your request.';return}
    const workspacePath=folder.value.trim();
    if(!workspacePath&&(selected.some(choice=>choice.mode.value!=='existing')||createFolder.checked)){
      status.textContent='Enter or browse for a project folder.';
      return;
    }
    if(selected.some(choice=>['existing','move'].includes(choice.mode.value)&&!(/^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(choice.threadId.value.trim())))){
      status.textContent='Enter the selected chat’s UUID.';return;
    }
    const participants=startsThread()?mappedHosts().map(chosenParticipant):[];
    if(participants.some(item=>!item)){
      status.textContent='Choose a participant for each selected tool.';
      return;
    }
    try{localStorage.setItem(APPROVAL_KEY,ask.checked?'ask':'auto')}catch{}
    busy=submit.disabled=approval.disabled=browse.disabled=folder.readOnly=name.readOnly=request.readOnly=description.readOnly=fieldset.disabled=planning.disabled=team.disabled=createFolder.disabled=true;
    close();
    status.textContent='';
    try{
      // The usual case is one request. Huddle finishes it even when the owner leaves this page.
      if(!project&&selected.length&&selected.length===teamChoices().length&&!threadGoal()&&selected.every(choice=>['native','folder'].includes(choice.mode.value))){
        status.textContent='Setting up '+selected.map(choice=>choice.shortName).join(' and ')+'. This can take a minute.';
        const started=await api('/start-project',{method:'POST',body:JSON.stringify({name:name.value.trim(),description:description.value.trim(),workspacePath,createFolder:createFolder.checked,
          agents:selected.map(choice=>chosenParticipant(choice)?.registered?{host:choice.host,agentId:chosenParticipant(choice).agentId}:{host:choice.host}),
          message:request.value.trim()||null,approval:ask.checked?'ask':'auto',allowEdits:edits.checked,useWorktrees:worktrees.checked,...(roles&&selected.length>1?{roles:roles.value()}:{}),requestId:createRequestId})});
        await workspaceRefreshProjects(true).catch(()=>{});
        if(!current())return;
        const target=started.threadId?fragment('project',started.projectId,'huddle',started.threadId):fragment('project',started.projectId);
        if(!started.problems.length){location.hash=target;return}
        status.textContent='Project created. '+started.problems.join(' ');openProject.href=target;openProject.hidden=false;submit.hidden=true;return;
      }
      if(!project){
        project=await api('/projects',{method:'POST',body:JSON.stringify({name:name.value.trim(),description:description.value.trim(),requestId:createRequestId})});
        for(const choice of choices)choice.check.disabled=choice.mode.disabled=choice.threadId.disabled=true;
        openProject.href=fragment('project',project.projectId);
        submit.textContent='Finish project setup';
        if(teamChoices().length)teamRequest={agents:teamChoices().map(choice=>chosenParticipant(choice)?.registered?{host:choice.host,agentId:chosenParticipant(choice).agentId}:{host:choice.host}),
          useWorktrees:worktrees.checked,allowWorkspaceEdits:edits.checked,requestId:crypto.randomUUID()};
        if(request.value.trim())startRequest={message:request.value.trim(),requestId:crypto.randomUUID()};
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
        for(const choice of selected)choice.payload={mode:choice.mode.value,...(['existing','move'].includes(choice.mode.value)?{threadId:choice.threadId.value.trim()}:{}),...(folder.value?{workspacePath:folder.value}:{}),requestId:crypto.randomUUID()};
      }
      for(const choice of retryChoice?[retryChoice]:selected)if(!choice.done)await bindWithState(choice,base);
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
      let destination=fragment('project',project.projectId);
      const problems=[];
      if(teamRequest){
        status.textContent='Adding the agents to the project…';
        const result=await api(base+'/team',{method:'POST',body:JSON.stringify(teamRequest)});
        for(const agent of result.agents||[])if(teamProblem(agent))problems.push(agentName(agent.agentId)+': '+agent.detail);
        if(result.warning)problems.push(result.warning);
        if(result.defaultThreadId)destination=fragment('project',project.projectId,'huddle',result.defaultThreadId);
        if(result.defaultThreadId)await api(base+'/work-mode',{method:'PUT',body:JSON.stringify({approval:ask.checked?'ask':'auto',allowEdits:edits.checked,requestId:modeId})}).catch(error=>problems.push('Plans wait for your approval: '+error.message));
        if(startRequest&&result.defaultThreadId){
          await api(base+'/huddles/'+encodeURIComponent(result.defaultThreadId)+'/messages',{method:'POST',body:JSON.stringify({message:startRequest.message,requestId:startRequest.requestId})});
        }
      }
      if(threadRequest){
        const result=await api(base+'/huddles',{method:'POST',body:JSON.stringify(threadRequest)});
        const huddleId=(result.huddle||result).huddleId;
        if(!huddleId)throw new Error('The server did not confirm the thread ID.');
        destination=fragment('project',project.projectId,'huddle',huddleId);
      }
      if(!current())return;
      if(problems.length){status.textContent='Project created. '+problems.join(' ');openProject.href=destination;openProject.hidden=false;submit.hidden=true;return}
      location.hash=destination;
    }catch(error){
      status.textContent=project&&!folderSaved?'Project created. Save its folder to finish setup. '+error.message:
        project?'Project created. Retry to finish the setup. '+error.message:error.message;
      if(project)openProject.hidden=false;
    }finally{
      busy=submit.disabled=approval.disabled=false;
      browse.disabled=folder.readOnly=folderSaved;
      name.readOnly=request.readOnly=description.readOnly=Boolean(project);
      fieldset.disabled=false;
      planning.disabled=team.disabled=Boolean(project);
      createFolder.disabled=folderSaved;
    }
  }
}

/** Chats the owner already has on this computer, linked into a new project or into this one. */
async function linkSessionsPage(projectId,version) {
  const [found,projects]=await Promise.all([api('/existing-sessions'),projectId?api('/projects/'+encodeURIComponent(projectId)):null]);
  if(version!==routeVersion)return;
  const current=()=>version===routeVersion&&form.isConnected;
  append(view,heading(projectId?'Link chats to '+projects.name:'Link existing chats','Bring chats you already have into one project. Each agent continues from a copy, so your original chats stay as they are, even while they are open.'));
  if(!projectId)view.append(startWays('#pair-chats'));
  const form=node('form',undefined,'link-sessions'),search=node('input'),list=node('div',undefined,'session-list'),empty=node('p',undefined,'help');
  const field=(text,input)=>append(node('div',undefined,'guided-field'),append(node('label',text),input));
  const option=(text,checked)=>{const label=node('label',undefined,'remember'),input=node('input');input.type='checkbox';input.checked=checked;append(label,input,node('span',text));return {label,input}};
  const hostName=host=>({codex:'Codex',claude:'Claude',gemini:'Gemini',antigravity:'Antigravity'})[host]||host;
  const statusText={working:'Working now',open:'Open now'};
  const items=found.items||[],usable=items.filter(item=>!item.problem),blocked=items.filter(item=>item.problem);
  search.type='search';search.placeholder='Search by title or folder';search.setAttribute('aria-label','Search chats');
  const rows=usable.map(item=>{
    const row=node('label',undefined,'session-row'),check=node('input'),text=node('span');
    check.type='checkbox';check.value=item.host+':'+item.sessionId;
    append(text,node('strong',item.title),node('small',[hostName(item.host),item.folder,statusText[item.status]||date(item.lastActiveUtc)].filter(Boolean).join(' · ')));
    append(row,check,text);check.onchange=changed;list.append(row);
    return {item,row,check};
  });
  search.oninput=()=>{
    const words=search.value.trim().toLowerCase();
    for(const {item,row,check} of rows)row.hidden=!check.checked&&!(item.title+' '+item.folder+' '+item.host).toLowerCase().includes(words);
    empty.textContent=!rows.length?'No chats that can be linked were found on this computer.':rows.every(({row})=>row.hidden)?'No chat matches this search.':'';
  };
  const name=node('input'),prompt=node('textarea'),summaries=option('Let each agent summarize its chat for the others first',true),edits=option('Let agents edit files after you approve a plan',true);
  name.maxLength=200;name.setAttribute('aria-label','Project name');name.placeholder='e.g. Billing API';
  prompt.rows=3;prompt.maxLength=8000;prompt.setAttribute('aria-label','Prompt for all agents');prompt.placeholder='What should they work on together?';
  const submit=node('button',projectId?'Link to project':'Link as project','primary'),status=node('p',undefined,'help');
  submit.type='submit';status.setAttribute('role','status');
  form.append(field('Chats',search),list,empty);
  if(blocked.length){
    const more=node('details'),reasons=new Map();
    for(const item of blocked)reasons.set(item.problem,[...(reasons.get(item.problem)||[]),item]);
    more.append(node('summary',blocked.length+(blocked.length===1?' chat cannot':' chats cannot')+' be linked yet'));
    for(const [reason,group] of reasons){
      const titles=node('ul');for(const item of group.slice(0,20))titles.append(node('li',hostName(item.host)+' · '+item.title));
      if(group.length>20)titles.append(node('li','and '+(group.length-20)+' more'));
      append(more,node('p',reason,'help'),titles);
    }
    form.append(more);
  }
  if(!projectId)form.append(field('Project name',name));
  append(form,field('Prompt for all agents (optional)',prompt),summaries.label,edits.label,submit,status);
  view.append(form);search.oninput();
  let project=projectId?{projectId}:null,createId=crypto.randomUUID(),linkId=crypto.randomUUID();
  function changed(){linkId=crypto.randomUUID();if(!project)createId=crypto.randomUUID()}
  name.oninput=prompt.oninput=summaries.input.onchange=edits.input.onchange=changed;
  form.onsubmit=async event=>{
    event.preventDefault();if(submit.disabled)return;
    const chosen=rows.filter(({check})=>check.checked).map(({item})=>({host:item.host,sessionId:item.sessionId}));
    if(!chosen.length||chosen.length>8){status.textContent='Choose between one and eight chats.';return}
    if(!project&&!name.value.trim()){status.textContent='Enter a project name.';return}
    submit.disabled=true;status.textContent='Linking the chats…';
    try{
      if(!project){project=await api('/projects',{method:'POST',body:JSON.stringify({name:name.value.trim(),description:'',requestId:createId})});name.readOnly=true}
      const result=await api('/projects/'+encodeURIComponent(project.projectId)+'/sessions',{method:'POST',body:JSON.stringify({sessions:chosen,prompt:prompt.value.trim()||null,
        shareSummaries:summaries.input.checked,allowWorkspaceEdits:edits.input.checked,requestId:linkId})});
      await workspaceRefreshProjects(true).catch(()=>{});
      if(current())location.hash=fragment('project',project.projectId,'huddle',result.defaultThreadId);
    }catch(error){status.textContent=(project&&!projectId?'The project exists. Try again to link the chats. ':'')+error.message}
    finally{submit.disabled=false}
  };
}
function projectTeamOptions() {
  const option=(text,checked)=>{const label=node('label',undefined,'remember'),input=node('input');input.type='checkbox';input.checked=checked;append(label,input,node('span',text));return {label,input}};
  const worktrees=option('Give each agent its own Git worktree for approved work',false),edits=option('Let agents edit files after you approve a plan',true);
  return {element:append(node('div'),worktrees.label,edits.label),worktrees:worktrees.input,edits:edits.input};
}

/** The project's agents, their status, and one prompt box for all of them or for one. */
async function renderProjectTeam(project,version,mount) {
  const section=node('section',undefined,'project-team'),base='/projects/'+encodeURIComponent(project.projectId);
  const current=()=>version===routeVersion&&section.isConnected;
  mount.append(section);
  async function show(message=''){
    const [team,hosts]=await Promise.all([api(base+'/team'),api('/native-project-hosts').catch(()=>({items:[]}))]);
    if(!current())return;
    const agents=team.agents||[];
    section.replaceChildren(node('h3','Agents'));
    for(const agent of agents)section.append(append(node('div',undefined,'settings-row'),node('strong',agentName(agent.agentId)),node('span',teamStatusLabel(agent.status)+(teamProblem(agent)?' · '+agent.detail:''),'settings-value')));
    if(team.defaultThreadId){
      const form=node('form',undefined,'project-prompt'),message=node('textarea'),to=node('select'),send=node('button','Send','primary'),result=node('p',undefined,'help');
      message.rows=2;message.maxLength=8000;message.required=true;message.placeholder='Ask the agents about this project…';message.setAttribute('aria-label','Message to the project');
      to.setAttribute('aria-label','Send project message to');send.type='submit';result.setAttribute('role','status');
      for(const [value,text] of [['all','All agents'],...agents.map(a=>[a.agentId,agentName(a.agentId)])]){const item=node('option',text);item.value=value;to.append(item)}
      to.value='all';let requestId=crypto.randomUUID();
      message.oninput=to.onchange=()=>{requestId=crypto.randomUUID()};
      form.onsubmit=async event=>{
        event.preventDefault();if(!message.value.trim()||send.disabled)return;
        send.disabled=true;
        try{
          await api(base+'/huddles/'+encodeURIComponent(team.defaultThreadId)+'/messages',{method:'POST',body:JSON.stringify({message:message.value.trim(),mentions:to.value==='all'?[]:[to.value],requestId})});
          if(current())location.hash=fragment('project',project.projectId,'huddle',team.defaultThreadId);
        }catch(error){result.textContent=error.message;send.disabled=false}
      };
      append(form,message,append(node('div',undefined,'planning-participant-actions'),to,send),result);section.append(form);
    }
    const add=node('details'),{element,worktrees,edits}=projectTeamOptions(),save=node('button','Add to project'),status=node('p',message,'help');
    const checks=hosts.items.filter(item=>TEAM_HOSTS.includes(item.host)).map(item=>{
      const label=node('label',undefined,'remember'),input=node('input');input.type='checkbox';input.value=item.host;
      append(label,input,node('span',nativeHostTitle(item.host,item.label)+(item.available?'':' · not installed')));add.append(label);return input;
    });
    worktrees.checked=team.workspaceMode==='worktree';
    save.type='button';status.setAttribute('role','status');add.open=!agents.length;
    add.insertBefore(node('summary',agents.length?'Add agents':'Choose the agents for this project'),add.children[0]);
    save.onclick=async()=>{
      const chosen=checks.filter(input=>input.checked).map(input=>({host:input.value}));
      if(!chosen.length){status.textContent='Choose at least one agent.';return}
      save.disabled=true;
      try{
        const result=await api(base+'/team',{method:'POST',body:JSON.stringify({agents:chosen,useWorktrees:worktrees.checked,allowWorkspaceEdits:edits.checked,requestId:crypto.randomUUID()})});
        await show([...(result.agents||[]).filter(teamProblem).map(a=>agentName(a.agentId)+': '+a.detail),result.warning].filter(Boolean).join(' '));
      }catch(error){status.textContent=error.message;save.disabled=false}
    };
    const link=node('a','Link existing chats','planning-secondary');link.href=fragment('project',project.projectId,'link-sessions');
    append(add,element,save);append(section,add,link,status);
  }
  await show();
}

async function renderProjectHostWorkspace(project,version,section,refreshProjectLinks) {
  const body=node('div');
  section.append(body);
  const base='/projects/'+encodeURIComponent(project.projectId);
  try{
    const [hosts,bindings,folder]=await Promise.all([api('/native-project-hosts'),api(base+'/host-projects'),api(base+'/working-folder')]);
    if(version!==routeVersion||!section.isConnected)return;
    for(const app of hosts.items){
      const binding=bindings.items.find(item=>item.host===app.host);
      const row=node('details',undefined,'project-app'),summary=node('summary',undefined,'settings-row');
      row.dataset.host=app.host;
      const name=app.label||nativeHostName(app.host),state=node('span',undefined,'settings-value');
      append(summary,node('strong',name),state);row.append(summary);body.append(row);
      if(!binding&&!app.canBindFolder&&!app.canCreateNativeProject&&!app.desktopChatSetup){
        state.textContent='Unavailable';row.append(node('p',app.detail||'This app is unavailable.','help'));continue;
      }
      const meta=nativeHostPresentation(app.host,app);
      const setup=node('details'),setupLabel=node('summary'),mode=node('select'),folderInput=node('input');
      const modeLabel=node('label','Connection mode'),folderLabel=node('label','Folder'),createLabel=node('label',undefined,'remember'),create=node('input');
      const save=node('button'),status=node('p',undefined,'help'),picker=node('div');
      mode.setAttribute('aria-label',name+' setup action');folderInput.setAttribute('aria-label',name+' project folder');
      folderInput.placeholder='e.g. C:\\projects\\my-app';
      function option(value,label){const item=node('option',label);item.value=value;mode.append(item)}
      if(app.canBindFolder)option('folder','Bind to project folder');
      if(app.canCreateNativeProject)option('native',app.nativeActionLabel||'Create project and chat');
      if(app.desktopChatSetup)option('desktop','Set up in Codex Desktop');
      mode.value=mode.options[0]?.value||'';modeLabel.hidden=mode.options.length<2;
      create.type='checkbox';save.type='button';status.setAttribute('role','status');
      modeLabel.append(mode);folderLabel.append(folderInput);append(createLabel,create,node('span','Create folder if missing'));
      append(setup,setupLabel,modeLabel,folderLabel,createLabel,save);append(row,setup,status,picker);
      mode.onchange=()=>{save.textContent=Array.from(mode.options).find(item=>item.value===mode.value)?.textContent||'Save'};
      mode.onchange();
      let saved=binding,fingerprint='',requestId='';
      function showBinding(){
        state.textContent=saved?(nativeProjectSetupNeedsReview(saved)?'Review setup':'In project'):'Set up';
        setupLabel.textContent=saved?'Change app setup':'Project setup';
        setup.hidden=mode.options.length===0;setup.open=!saved;folderInput.value=saved?.workspacePath||folder.workspacePath||'';
      }
      function loadChats(){
        picker.replaceChildren();
        if(saved)renderNativeProjectChatPicker(project,saved,version,picker).catch(error=>{status.textContent=error.message});
      }
      showBinding();
      row.ontoggle=()=>{if(row.open)loadChats()};
      save.onclick=async()=>{
        try{
          const workspacePath=folderInput.value.trim();
          if(mode.value==='folder'&&!/^(?:[A-Za-z]:[\\/]|\/|\\\\)/.test(workspacePath))throw new Error('Enter an absolute project folder.');
          const payload={mode:mode.value,...(workspacePath?{workspacePath}:{}),...(create.checked?{createFolder:true}:{})};
          const serialized=JSON.stringify(payload);
          if(serialized!==fingerprint){fingerprint=serialized;requestId=crypto.randomUUID()}
          save.disabled=mode.disabled=folderInput.disabled=create.disabled=true;
          saved=await api(base+'/host-projects/'+encodeURIComponent(app.host),{method:'POST',body:JSON.stringify({...payload,requestId})});
          if(version!==routeVersion||!row.isConnected)return;
          create.checked=false;showBinding();status.textContent=saved.detail||'';loadChats();refreshProjectLinks();
        }catch(error){status.textContent=error.message}
        finally{save.disabled=mode.disabled=folderInput.disabled=create.disabled=false}
      };
    }
  }catch(error){if(version===routeVersion)empty(body,'App chats could not be loaded. '+error.message)}
}

async function renderNativeProjectChatPicker(project,binding,version,mount) {
  const panel=node('section',undefined,'native-chat-picker'),status=node('p','Loading host chat metadata…','help');panel.append(status);mount.append(panel);const current=()=>version===routeVersion&&panel.isConnected,base='/projects/'+encodeURIComponent(project.projectId)+'/host-projects/'+encodeURIComponent(binding.host)+'/chats';
  const result=await api(base);if(!current())return;const items=result.items||[];
  if(!items.length&&!result.canStartNew){
    status.textContent=binding.host==='antigravity'&&binding.kind==='native'&&binding.status==='opened'&&!binding.defaultThreadId
      ? 'Antigravity is waiting for its default chat.' : result.detail;
    return;
  }
  status.textContent=result.canStartNew?'':result.detail;
  const searchLabel=node('label','Find a host chat'),search=node('input'),chatLabel=node('label','Existing host chat'),chats=node('select'),preview=node('section',undefined,'native-chat-choice'),actions=node('div',undefined,'planning-participant-actions'),start=node('button','Start new '+nativeHostName(binding.host)+' chat'),open=node('button','Open selected '+nativeHostName(binding.host)+' chat');search.type='search';search.placeholder='Search titles and summaries';search.setAttribute('aria-label','Find a host chat');chats.setAttribute('aria-label','Existing host chat');searchLabel.append(search);chatLabel.append(chats);start.type=open.type='button';start.disabled=!result.canStartNew;open.disabled=true;if(result.canStartNew)actions.append(start);if(items.length&&result.canOpenExisting)actions.append(open);if(items.length)append(panel,searchLabel,chatLabel,preview);panel.append(actions);
  const labelFor=item=>item.title||item.summary||(item.preview?'Preview: '+item.preview:item.label)||'Untitled chat';const counts=new Map();for(const item of items){const title=labelFor(item);counts.set(title,(counts.get(title)||0)+1)}let selection='',fingerprint='',requestId='',busy=false;
  function showSelection(){selection=chats.value;const item=items.find(item=>item.nativeId===selection);preview.replaceChildren();open.disabled=busy||!item||!result.canOpenExisting;if(item){append(preview,node('strong',item.title||item.label||'Untitled chat'),node('p',item.summary?'Host summary: '+item.summary:item.preview?'Metadata preview: '+item.preview:'No summary available.','help'),node('code',item.nativeId),node('p',(item.provenance||'Host metadata')+(item.lastActiveUtc?' · '+date(item.lastActiveUtc):''),'meta'))}else empty(preview,items.length?'Choose the exact chat to open.':'No matching host chats were found for this project folder.');}
  function filter(){const previous=selection,query=search.value.trim().toLowerCase();chats.replaceChildren();const placeholder=node('option','Choose an existing chat');placeholder.value='';chats.append(placeholder);for(const item of items.filter(item=>[item.title,item.label,item.summary,item.preview,item.nativeId].join(' ').toLowerCase().includes(query))){const title=labelFor(item),option=node('option',title.slice(0,90)+(counts.get(title)>1?' · '+item.nativeId.slice(0,8):''));option.value=item.nativeId;chats.append(option)}chats.value=Array.from(chats.options).some(option=>option.value===previous)?previous:'';showSelection()}
  search.oninput=filter;chats.onchange=showSelection;filter();
  async function launch(mode){if(busy)return;if(mode==='existing'&&!selection)return;const body={mode,...(mode==='existing'?{nativeId:selection}:{})},serialized=JSON.stringify(body);if(serialized!==fingerprint){fingerprint=serialized;requestId=crypto.randomUUID()}busy=true;start.disabled=open.disabled=true;try{const value=await api(base,{method:'POST',body:JSON.stringify({...body,requestId})});if(!current())return;if(value.workflow!=='interactive-chat'||!value.sessionId)throw new Error('The host did not confirm an interactive chat session. No delivery or planning reply is inferred.');location.hash=fragment('sessions',value.sessionId)}catch(error){if(current())status.textContent=error.message}finally{busy=false;if(current()){start.disabled=!result.canStartNew;showSelection()}}}
  start.onclick=()=>launch('new');open.onclick=()=>launch('existing');
}
