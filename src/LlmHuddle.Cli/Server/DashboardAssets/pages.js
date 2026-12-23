'use strict';
// Pages built from the same parts as the thread page: the project list, all terminals side by side, and a project's agents and computers.
const hu={
  box:(cls,...children)=>append(node('div',null,cls),...children),
  text:(text,cls)=>node('small',text,cls),
  button(title,action,cls='log'){const b=node('button',title,cls);b.type='button';b.onclick=action;return b},
  link(title,href,cls='log'){const a=node('a',title,cls);a.href=href;return a},
  head(title,...actions){return hu.box('row cardhead',node('h2',title,'grow'),...actions)},
  field(title,input){const label=node('label',null,'field');input.setAttribute('aria-label',title);return append(label,node('span',title),input)},
  input(placeholder,maxLength=200){const input=node('input');input.type='text';input.placeholder=placeholder;input.maxLength=maxLength;return input},
  select(options){const select=node('select');for(const [value,text] of options){const option=node('option',text);option.value=value;select.append(option)}select.value=options[0][0];return select},
  /** A choice with the agent's picture, as large as an agent's pane is wide. */
  option(type,name,value,picture,title,note){
    const input=node('input');input.type=type;input.name=name;input.value=value;
    return {input,element:append(node('label',null,'option pick'),input,picture,hu.box('grow',node('strong',title),hu.text(note)))};
  }
};

async function homePage(version){
  const top=heading('Projects','Every project has its own agents, threads and folder.',null);
  top.append(append(node('div',undefined,'page-actions'),hu.link('Link existing chats','#link-sessions','button-link'),hu.link('+ New project','#new-project','button-link primary-link')));
  const needs=hu.box(''),list=hu.box('cards'),page=hu.box('hu page',needs,list);append(view,top,page);
  const inbox=await api('/approval-inbox?offset=0&limit=5&pendingOnly=true').catch(()=>({items:[]}));
  if(version!==routeVersion)return;
  let shown='';
  async function show(){
    await frameRefresh();
    const index=frameData.index;if(!index||version!==routeVersion||!page.isConnected)return;
    const signature=JSON.stringify([index.projects,index.threads,frameData.catalog,workspaceProjectItems.map(p=>p.description)]);
    if(signature===shown)return;shown=signature;
    const info=id=>frameData.catalog.find(a=>a.agentId===id),name=id=>index.projects.find(p=>p.projectId===id)?.name||'Workspace',asks=[];
    for(const t of index.threads.filter(t=>t.needsApproval||t.questions.length)){
      const settings=t.needsApproval&&!t.questions.length;
      asks.push(hu.box('row need',append(node('span',null,'grow'),node('strong',t.name),hu.text(name(t.projectId)+' · '+(settings?'The agents agree on a plan. It waits for your approval.':'An agent asks: '+(t.questions[0].message||'').slice(0,140)))),
        hu.link(settings?'Review plan':'Answer',fragment('project',t.projectId,'huddle',t.huddleId),'primary')));
    }
    for(const item of inbox.items)asks.push(hu.box('row need',append(node('span',null,'grow'),node('strong',agentName(item.invitation.inviterAgentId)+' + '+agentName(item.invitation.inviteeAgentId)),hu.text(item.project.name+' · Invitation waiting for your decision')),
      hu.link('Review',fragment('project',item.project.projectId,'conversation',item.invitation.invitationId),'primary')));
    if(inbox.nextOffset!=null)asks.push(hu.link('More invitations','#inbox'));
    needs.replaceChildren(...(asks.length?[hu.box('info',hu.head('Needs you'),...asks)]:[]));
    list.replaceChildren(...index.projects.map(p=>{
      const threads=index.threads.filter(t=>t.projectId===p.projectId&&!['Stopped','Expired'].includes(t.state));
      threads.sort((a,b)=>Number(Boolean(b.isDefault))-Number(Boolean(a.isDefault)));
      const agents=[...new Set(threads.flatMap(t=>t.agentIds||[]))],open=append(hu.link('',projectHome(p.projectId),'row grow projectlink'),frameIcon('folder'),node('h2',p.name,'grow'));
      const gear=append(hu.link('',fragment('project',p.projectId),'gear'),frameIcon('settings'));gear.title='Project settings';gear.setAttribute('aria-label','Settings of '+p.name);
      const card=hu.box('info projectcard',hu.box('row',open,...agents.slice(0,8).map(id=>frameAvatar(id,info(id),true,info(id)?.displayName||agentName(id))),gear));
      const description=workspaceProjectItems.find(item=>item.projectId===p.projectId)?.description;if(description)card.append(node('p',description));
      for(const t of threads.slice(0,4)){
        const state=t.needsApproval?'Needs your approval':t.questions.length?'Has a question':t.kind==='chat'?'':planningStateLabel(t.state);
        card.append(append(hu.link('',fragment('project',t.projectId,'huddle',t.huddleId),'plug threadline'),frameIcon(t.kind==='chat'?'chat':'flow'),node('span',t.name,'grow'),hu.text(state,t.needsApproval||t.questions.length?'amber':'')));
      }
      if(threads.length>4)card.append(hu.link(threads.length-4+' more threads',projectHome(p.projectId),'link'));
      if(!threads.length)card.append(append(hu.link('',projectHome(p.projectId),'plug threadline'),frameIcon('chat'),node('span','General','grow'),hu.text('Ask the first question')));
      return card;
    }));
    if(!index.projects.length)list.append(hu.box('info',node('h2','No projects yet'),node('p','Create a project for a folder on this computer, or link chats you already have in Codex, Claude or Gemini.')));
  }
  workspaceSetProjectListUpdater(show);await show();
}

/** All terminals side by side. With <only>, that terminal alone, even when it has ended. */
async function terminalsPage(version,only){
  if(only==='all')only=undefined;
  const top=heading('Agent terminals','Work in the agents’ own command-line tools. They stay open when Huddle restarts.',null);
  const start=hu.button('+ Open terminal',()=>{form.hidden=!form.hidden;if(!form.hidden)name.focus()},'primary');
  top.append(append(node('div',undefined,'page-actions hu'),only?hu.link('Show all','#sessions','log'):null,start));
  const say=text=>notice(text),name=hu.input('For example: Database work',80),choices=hu.box('picks'),status=hu.text('','amber');
  const open=node('button','Open terminal','primary');open.type='submit';
  const form=append(node('form',null,'info'),hu.head('Open a terminal'),choices,hu.field('Name (optional)',name),hu.box('row',open,hu.button('Cancel',()=>{form.hidden=true}),status));form.hidden=true;
  const tiles=node('div',null,'tiles'),old=hu.box(''),page=hu.box('hu page terminals',form,tiles,old);append(view,top,page);
  const screens=new Map();let sessions=[],watched='',stop=()=>{},disposed=false;
  const current=()=>!disposed&&version===routeVersion&&page.isConnected;
  function watch(){
    const now=[...screens.keys()].sort().join();if(watched===now)return;
    watched=now;stop();
    stop=openLive(()=>screens.size?'/live?terminals='+[...screens].map(([id,s])=>id+':'+s.screen.cursor).join(','):null,line=>{
      if(line.type!=='terminal')return;
      screens.get(line.sessionId)?.screen.show(line);if(terminalEnded(line.state)&&line.sessionId!==only)load();
    },()=>say('This server has no live view.'));
  }
  function tile(s){
    const root=node('section',null,'tile'),host=node('div',null,'screen'),state=hu.text('');root.setAttribute('aria-label',s.name);host.setAttribute('aria-label',s.name+' terminal');
    const project=frameData.index?.projects.find(p=>p.projectId===s.projectId)?.name,note=()=>[s.providerName,project,terminalEnded(s.state)?'Ended':''].filter(Boolean).join(' · ');state.textContent=note();
    const grow=hu.link(only?'Show all':'Enlarge',only?'#sessions':fragment('sessions',s.sessionId));
    append(root,hu.box('row tilehead',frameAvatar(s.agentId||s.providerId,{nativeHost:s.providerId,displayName:s.providerName},true),hu.box('grow',node('strong',s.name),state),
      ...(terminalEnded(s.state)?[]:[terminalEndButton(s.name,()=>s.sessionId,load,say)]),grow),host);
    tiles.append(root);
    if(typeof Terminal!=='function'){host.append(node('p','The terminal renderer could not be loaded. Refresh this page.'));return}
    const screen=terminalScreen(host,s,say);screens.set(s.sessionId,{root,screen});screen.fit();
  }
  async function load(){
    const listing=await api('/sessions?limit=100');if(!current())return;
    sessions=listing.items;
    let shown=only?sessions.filter(s=>s.sessionId===only):sessions.filter(s=>!terminalEnded(s.state)).slice(0,8);
    if(only&&!shown.length)shown=[await api('/sessions/'+encodeURIComponent(only))];
    if(!current())return;
    for(const [id,t] of screens)if(!shown.some(s=>s.sessionId===id)){t.screen.dispose();t.root.remove();screens.delete(id)}
    for(const s of shown)if(!screens.has(s.sessionId))tile(s);
    tileColumns(tiles,shown.length);tiles.hidden=!shown.length;watch();
    const more=only?[]:sessions.filter(s=>!shown.includes(s)).slice(0,20);
    old.replaceChildren(...(shown.length?[]:[hu.box('info blank',node('h2','No terminal is open'),node('p','Open one here, or open an agent’s terminal under “Watch agents” in a thread.'))]),
      ...(more.length?[append(node('details'),node('summary','Earlier terminals'),...more.map(s=>append(hu.link('',fragment('sessions',s.sessionId),'plug'),frameAvatar(s.agentId||s.providerId,{nativeHost:s.providerId,displayName:s.providerName},true),node('span',s.name,'grow'),hu.text(date(s.createdAtUtc)))))]:[]));
  }
  form.onsubmit=async event=>{
    event.preventDefault();const chosen=picks.find(p=>p.input.checked);if(!chosen){status.textContent='Choose a tool.';return}
    open.disabled=true;status.textContent='';
    try{
      await api('/sessions',{method:'POST',body:JSON.stringify({providerId:chosen.input.value,name:name.value.trim()||chosen.title,requestId:crypto.randomUUID(),columns:100,rows:30})});
      if(!current())return;
      form.hidden=true;name.value='';if(only)location.hash='#sessions';else await load();
    }catch(error){status.textContent=error.message}finally{open.disabled=false}
  };
  managedPaneCleanup=()=>{disposed=true;width.disconnect();stop();screens.forEach(t=>t.screen.dispose())};
  const width=new ResizeObserver(()=>tileColumns(tiles,screens.size));width.observe(tiles);
  const providers=(await api('/sessions/providers')).items;if(!current())return;
  const picks=providers.map(p=>{const pick=hu.option('radio','tool',p.providerId,frameAvatar(p.providerId,{nativeHost:p.providerId,displayName:p.displayName}),p.displayName,p.available?'Installed':'Not installed');pick.input.disabled=!p.available;choices.append(pick.element);return {...pick,title:p.displayName}});
  workspaceSetProjectListUpdater(load);await load();
}

/** Where agents can run besides this computer. Calls <changed> with the list after every change. */
async function computersCard(version,mount,changed){
  const body=hu.box(''),status=hu.text('','amber'),card=hu.box('info',hu.head('Other computers',hu.button('+ Add',()=>{form.hidden=!form.hidden;if(!form.hidden)name.focus()})),
    node('p','Run an agent on a server, a DevPod workspace or a Kubernetes pod. Huddle connects with your own ssh or kubectl, so nothing has to be installed there except the agent’s tool.'),body);
  const kind=hu.select([['ssh','SSH or DevPod'],['kubernetes','Kubernetes']]),name=hu.input('devbox',32),target=hu.input('',320),space=hu.input('default',253),container=hu.input('',253),cluster=hu.input('',253);
  const targetField=hu.field('Address',target),podFields=hu.box('',hu.field('Namespace (optional)',space),hu.field('Container (optional)',container),hu.field('Context (optional)',cluster)),hint=hu.text('');
  const add=node('button','Connect','primary');add.type='submit';
  const form=append(node('form',null,'subform'),hu.field('Connection',kind),hu.field('Name',name),targetField,hint,podFields,hu.box('row',add,hu.button('Cancel',()=>{form.hidden=true;status.textContent=''})));form.hidden=true;
  kind.onchange=()=>{
    const pod=kind.value==='kubernetes';podFields.hidden=!pod;targetField.children[0].textContent=pod?'Pod or deployment':'SSH address';target.setAttribute('aria-label',targetField.children[0].textContent);
    target.placeholder=pod?'deploy/agents':'me@server.example.com';
    hint.textContent=pod?'A pod name, or deploy/NAME.':'What you type after “ssh”. A DevPod workspace is called NAME.devpod.';
  };
  kind.onchange();append(card,form,status);mount.append(card);
  let items=[];
  function show(){
    body.replaceChildren(...items.map(c=>{
      const note=hu.text((c.kind==='ssh'?'SSH · ':'Kubernetes · ')+c.target+(c.agents.length?' · '+c.agents.map(agentName).join(', '):'')),picture=append(node('span','','unit'),frameIcon('computer'));
      const check=hu.button('Check',async()=>{
        check.disabled=true;note.textContent='Connecting…';
        try{const found=await api('/computers/'+encodeURIComponent(c.name)+'/check',{method:'POST',body:'{}'});note.textContent=found.connected?'Connected · '+(found.found.map(agentName).join(', ')||'no agent tool found'):found.detail}
        catch(error){note.textContent=error.message}finally{check.disabled=false}
      }),remove=hu.button('Remove',async()=>{
        if(!remove.dataset.sure){remove.dataset.sure='1';remove.textContent='Remove it?';setTimeout(()=>{delete remove.dataset.sure;remove.textContent='Remove'},4000);return}
        remove.disabled=true;
        try{items=(await api('/computers/'+encodeURIComponent(c.name),{method:'DELETE'})).items;show()}catch(error){status.textContent=error.message;remove.disabled=false}
      });
      return hu.box('row line',picture,hu.box('grow',node('strong',c.name),note),check,remove);
    }));
    changed(items);
  }
  form.onsubmit=async event=>{
    event.preventDefault();add.disabled=true;status.textContent='Connecting…';
    try{
      const pod=kind.value==='kubernetes',result=await api('/computers',{method:'POST',body:JSON.stringify({name:name.value.trim(),kind:kind.value,target:target.value.trim(),
        ...(pod?{namespace:space.value.trim()||null,container:container.value.trim()||null,context:cluster.value.trim()||null}:{})})});
      items=(await api('/computers')).items;if(version!==routeVersion)return;
      form.hidden=true;name.value=target.value='';show();
      status.textContent=result.name+' is connected. '+(result.found.length?'Found: '+result.found.map(agentName).join(', ')+'.':result.detail);
    }catch(error){status.textContent=error.message}finally{add.disabled=false}
  };
  try{items=(await api('/computers')).items;if(version===routeVersion)show()}catch(error){status.textContent=error.message}
}

/** The agents of a project side by side, and the form that adds more, here or on another computer. */
async function teamCards(project,version,mount,computersMount){
  const base='/projects/'+encodeURIComponent(project.projectId),panes=hu.box('cards agents'),status=hu.text('','amber');
  const add=hu.button('+ Add agents',()=>{form.hidden=!form.hidden},'primary'),{element,worktrees,edits}=projectTeamOptions(),picks=hu.box('picks'),where=hu.select([['','This computer']]),folder=hu.input('/home/me/app or ~/app',1024);
  const folderField=hu.field('Project folder on that computer',folder),save=node('button','Add to project','primary');save.type='submit';
  const form=append(node('form',null,'info'),hu.head('Add agents'),hu.field('Where they run',where),folderField,picks,element,hu.box('row',save,hu.button('Cancel',()=>{form.hidden=true})));
  form.hidden=true;folderField.hidden=true;
  mount.append(hu.box('hu',hu.box('row sectionhead',node('h2','Agents','grow'),add),panes,form,status));
  const current=()=>version===routeVersion&&panes.isConnected;
  const hosts=(await api('/native-project-hosts').catch(()=>({items:[]}))).items;
  let checks=[];
  function offer(){
    // The same tool can be listed twice here (Gemini CLI and Antigravity). Another computer only has the command-line tools.
    const remote=Boolean(where.value),tools=remote?[['codex','Codex'],['claude','Claude'],['gemini','Gemini']].map(([host,title])=>({host,title,note:'Must be installed there'})):
      hosts.filter(h=>TEAM_HOSTS.includes(h.host)).map(h=>({host:h.host,title:nativeHostTitle(h.host,h.label),note:h.available?'Installed':'Not installed'}));
    checks=tools.map(t=>hu.option('checkbox','agent',t.host,frameAvatar(t.host,{nativeHost:t.host}),t.title,t.note));
    picks.replaceChildren(...checks.map(c=>c.element));folderField.hidden=!remote;folder.required=remote;
  }
  where.onchange=offer;offer();
  async function show(){
    const team=await api(base+'/team');if(!current())return;
    const agents=team.agents||[];frameData.team[project.projectId]=team;worktrees.checked=team.workspaceMode==='worktree';
    panes.replaceChildren(...agents.map(a=>hu.box('info agentcard',hu.box('row',frameAvatar(a.agentId,{nativeHost:a.host}),hu.box('grow',node('strong',a.displayName||agentName(a.agentId)),hu.text(a.place||'This computer')),node('span','','signal '+(teamProblem(a)?'amber':''))),
      node('p',teamStatusLabel(a.status)+(teamProblem(a)?' · '+a.detail:'')),
      team.defaultThreadId?hu.box('row',hu.link('Ask',fragment('project',project.projectId,'huddle',team.defaultThreadId))):null)));
    if(!agents.length){panes.append(hu.box('info',node('p','No agents yet. Add the ones that should work on this project.')));form.hidden=false}
  }
  form.onsubmit=async event=>{
    event.preventDefault();const chosen=checks.filter(c=>c.input.checked).map(c=>({host:c.input.value,...(where.value?{computer:where.value,folder:folder.value.trim()}:{})}));
    if(!chosen.length){status.textContent='Choose at least one agent.';return}
    save.disabled=true;status.textContent=where.value?'Connecting to '+where.value+'…':'';
    try{
      const result=await api(base+'/team',{method:'POST',body:JSON.stringify({agents:chosen,useWorktrees:worktrees.checked,allowWorkspaceEdits:edits.checked,requestId:crypto.randomUUID()})});
      if(!current())return;
      const problems=[...(result.agents||[]).filter(a=>chosen.some(c=>a.host===c.host||a.agentId.startsWith(c.host))&&teamProblem(a)).map(a=>agentName(a.agentId)+': '+a.detail),result.warning].filter(Boolean);
      status.textContent=problems.join(' ');form.hidden=!problems.length;frameCatalogAt=0;await show();frameRefresh();
    }catch(error){status.textContent=error.message}finally{save.disabled=false}
  };
  await Promise.all([show(),computersCard(version,computersMount,items=>{
    const chosen=where.value;where.replaceChildren(...[['','This computer'],...items.map(c=>[c.name,c.name])].map(([value,text])=>{const option=node('option',text);option.value=value;return option}));
    where.value=items.some(c=>c.name===chosen)?chosen:'';if(where.value!==chosen)offer();
  })]);
}
