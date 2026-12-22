'use strict';

// All transcript, provider and operator text goes through textContent.
async function studioPage(version, projectId, huddleId) {
  const root=$('studio-template').content.firstElementChild.cloneNode(true);
  view.append(root);
  const el=selector=>root.querySelector(selector);
  const shell=el('.shell'), pane=el('.bodypane'), composer=el('.composer'), input=el('.composer textarea'),
    to=el('select'), send=el('.send'), search=el('.search input'), feedback=el('.feedback');
  const box=(cls,...children)=>append(node('div',null,cls),...children);
  const label=(title,cls)=>node('span',title,cls);
  const small=(text,cls)=>node('small',text,cls);
  const button=(title,action,cls='link')=>{
    const b=node('button',title,cls);b.type='button';b.onclick=action;return b;
  };
  const link=(title,href,cls='link')=>{const a=node('a',title,cls);a.href=href;return a};
  const svgPaths={
    search:'M18 10a8 8 0 1 1-16 0 8 8 0 0 1 16 0M16 16l6 6',
    settings:'M3 7h3m5 0h10M3 17h10m5 0h3M6 4h5v6H6zM13 14h5v6h-5z',
    plus:'M5 12h14M12 5v14',menu:'M3 5h18M3 12h18M3 19h18',
    folder:'M2 5h8l2 3h10v12H2z',exit:'M10 4H3v16h7m5-13 5 5-5 5M8 12h12',
    plug:'M6 8h12v3a6 6 0 0 1-12 0zM9 8V3m6 5V3m-3 14v5',
    send:'M12 20V4m-7 7 7-7 7 7',chat:'M3 4h18v13H9l-6 4z',
    flow:'M3 3h6v6H3zM15 15h6v6h-6zM6 9v9h9M9 6h9v4',
    book:'M4 20V5q0-2 2-2h14v18H6q-4 0-1-4h15',
    git:'M6 3v14m0 0c0-6 12 0 12-10M9 19a3 3 0 1 1-6 0 3 3 0 0 1 6 0M21 5a3 3 0 1 1-6 0 3 3 0 0 1 6 0',
    panes:'M3 4h8v16H3zM13 4h8v7h-8zM13 13h8v7h-8z',
    costs:'M3 3v18h18M8 16v-4m5 4V6m5 10V9',arrow:'M3 12h18m-6-6 6 6-6 6'
  };
  function icon(key){
    const svg=tag=>document.createElementNS('http://www.w3.org/2000/svg',tag);
    const image=svg('svg');image.setAttribute('aria-hidden','true');image.setAttribute('viewBox','0 0 24 24');
    if(key==='slack'||key==='drive'){
      const paths=key==='slack'?
        [['#36c5f0','M4 10h5M9 5v.1'],['#2eb67d','M14 4v5M19 9h.1'],['#ecb22e','M20 14h-5M15 19v.1'],['#e01e5a','M10 20v-5M5 15h.1']]:
        [['#34a853','M4 17 11 5'],['#fbbc04','M13 5 20 17'],['#4285f4','M5 19h14']];
      for(const [color,d] of paths){
        const path=svg('path');path.setAttribute('d',d);path.setAttribute('stroke',color);path.setAttribute('stroke-linecap','round');
        path.setAttribute('stroke-width','4.4');image.append(path);
      }
    }else if(Object.hasOwn(svgPaths,key)){
      const path=svg('path');path.setAttribute('d',svgPaths[key]);path.setAttribute('fill','none');
      path.setAttribute('stroke','currentColor');path.setAttribute('stroke-width','1.75');
      path.setAttribute('stroke-linecap','round');path.setAttribute('stroke-linejoin','round');image.append(path);
    }else{
      const use=svg('use');use.setAttribute('href','#huc-'+key);image.append(use);
    }
    return image;
  }
  root.querySelectorAll('[data-icon]').forEach(n=>n.append(icon(n.dataset.icon)));
  const current=()=>version===routeVersion&&signedIn&&root.isConnected;
  const roomPath=(p,id)=>'/projects/'+encodeURIComponent(p)+'/huddles/'+encodeURIComponent(id);
  const roomLink=t=>fragment('project',t.projectId,'huddle',t.huddleId);
  const post=(path,data)=>api(path,{method:'POST',body:JSON.stringify(data)});
  const tabTitles={Conversation:'Messages between you and the agents',Live:'What each agent is doing right now, step by step or in a terminal'};
  const tabs=[['Conversation','chat'],['Live','panes'],['Handoffs','flow'],['Plugins','plug'],['Knowledge','book'],['Git','git'],['Usage','costs']];
  let links=[], index, catalog=[], snapshot, deliveries=[], base, h, project, timer, tick=0, busy=false, again=false;
  let tab='Conversation', filter='', replyId=null, lastPane='', lastPlan='', lastInbox='', lastRail='';
  let startPanel, startProject;
  let messageId=crypto.randomUUID(), sending=false, follow=true, chatStatus=[], editing=false, usage=null, live=null;
  const name=id=>catalog.find(a=>a.agentId===id)?.displayName||agentName(id);
  const projectName=id=>index.projects.find(p=>p.projectId===id)?.name||'Workspace';
  const data=e=>planningEventData(e)||{};
  const closed=()=>h&&['Stopped','Expired','Revoked'].includes(h.state);
  const isChat=()=>h?.kind==='chat';
  const chatAgent=id=>chatStatus.find(d=>d.agentId===id);
  const events=()=>snapshot?.events||[];
  const validTargets=e=>data(e).mentions||[];
  function avatar(id,mini=false){
    const host=planningNativeHostId(catalog.find(a=>a.agentId===id)||{agentId:id});
    const key=host==='antigravity'||host==='agy'?'gemini':host;
    const known=['codex','gemini','claude'].includes(key);
    return append(label('', 'unit '+(mini?'mini ':'')+(known?key:'')),known?icon(key):name(id).slice(0,1));
  }
  function drawer(mode=''){
    shell.className='shell '+(tab==='Live'?'wide ':'')+mode;el('.shade').hidden=!mode;
  }
  el('.drawer').onclick=()=>drawer('menu');
  el('.showPlan').onclick=()=>drawer('review');
  el('.shade').onclick=()=>drawer();
  el('.logout').hidden=localDesktop;el('.logout').onclick=()=>$('lock').click();
  el('.identity').textContent=studioOwner;el('.portrait').textContent=studioOwner.slice(0,1).toUpperCase();
  const resize=()=>{if(innerWidth>940||innerWidth>720&&shell.classList.contains('review'))drawer()};
  window.addEventListener('resize',resize);
  el('.tools').onclick=()=>switchTab('Plugins');
  function searchRooms(){
    const term=search.value.toLowerCase(), results=el('.matches');
    const rows=[];
    for(const t of index.threads){
      const title=projectName(t.projectId)+' / '+t.name;
      if(title.toLowerCase().includes(term))rows.push(append(link(t.name,roomLink(t),'plug'),small(projectName(t.projectId))));
    }
    for(const p of index.projects)if(p.name.toLowerCase().includes(term))rows.push(link(p.name,projectHome(p.projectId),'plug'));
    results.replaceChildren(...(rows.length?rows:[link('＋ Create a project','#new-project','plug')]));
  }
  search.oninput=search.onfocus=()=>{if(index)searchRooms()};
  search.onkeydown=e=>{if(e.key==='Enter')el('.matches a')?.click()};
  root.addEventListener('focusout',e=>{if(!e.relatedTarget?.closest('.search,.matches'))el('.matches').replaceChildren()});
  function keydown(e){
    if((e.ctrlKey||e.metaKey)&&e.key.toLowerCase()==='k'){
      e.preventDefault();if(innerWidth<=940)drawer('menu');search.focus();search.select();
    }
    if(e.key==='Escape'){drawer();search.blur();el('.matches').replaceChildren()}
  }
  window.addEventListener('keydown',keydown);
  const resume=()=>{if(!document.hidden)refresh(true)};
  document.addEventListener('visibilitychange',resume);
  window.addEventListener('online',resume);
  const endLive=()=>{live?.dispose();live=null;pane.classList.remove('livepane')};
  planningRefreshCleanup=()=>{
    endLive();clearTimeout(timer);window.removeEventListener('keydown',keydown);window.removeEventListener('resize',resize);
    window.removeEventListener('online',resume);document.removeEventListener('visibilitychange',resume);
  };
  for(const [title,key] of tabs){
    const b=button(null,()=>switchTab(title),'');append(b,icon(key),label(title==='Live'?'Watch agents':title));if(tabTitles[title])b.title=tabTitles[title];el('.tabs').append(b);
  }
  function switchTab(next,agent=''){
    if(sending)return;
    tab=next;drawer();filter=agent;follow=true;lastPane='';
    if(index)render();
    if(tab==='Usage')refresh(true);
  }
  function rail(){
    const roster=h?.participants||catalog;
    el('.count').textContent=roster.length;
    const settings=h&&!isChat()?roomLink(h)+'/settings':project?fragment('project',project.projectId):'#new-project';
    el('.settings').href=el('.config').href=settings;
    el('.where').textContent=project?.name||'Local workspace';
    el('.where').href=project?projectHome(project.projectId):'#home';
    el('.rev').textContent=isChat()?'Chat':h?'Revision '+h.revision:'Overview';
    el('.new').href=project?fragment('project',project.projectId,'start-huddle'):'#new-project';
    el('h1').textContent=h?h.title||threadExcerpt(h.goal,95)||'Project thread':project?'Start a conversation':'Bring your agents together';
    el('h1').title=h?.goal||'';
    // The current project's open threads, General first.
    const own=project?index.threads.filter(t=>t.projectId===project.projectId&&(t.huddleId===huddleId||!['Stopped','Expired'].includes(t.state))):[];
    own.sort((a,b)=>Number(Boolean(b.isDefault))-Number(Boolean(a.isDefault)));
    const rooms=own.slice(0,12).map(t=>{
      const a=link('',roomLink(t),'plug thread');if(t.huddleId===huddleId)a.setAttribute('aria-current','page');
      return append(a,icon(t.kind==='chat'?'chat':'flow'),label(t.name,'grow'),small(t.kind==='chat'?'':planningStateLabel(t.state)));
    });
    // Every project is one click away. The open one shows its threads.
    const shown=index.projects.filter((p,i)=>i<8||p===project), more=index.projects.length-shown.length;
    el('.selection').replaceChildren(...shown.flatMap(p=>{
      const open=append(link('',projectHome(p.projectId),p===project?'project':'plug'),icon('folder'),label(p.name,'grow'));open.title='Open '+p.name;
      if(p!==project)return [open];
      open.setAttribute('aria-current','true');
      const gear=append(link('',fragment('project',p.projectId),'gear'),icon('settings'));gear.title='Project settings';gear.setAttribute('aria-label','Settings of '+p.name);
      return [box('row',open,gear),...rooms];
    }),...(more?[append(link('','#home','plug'),icon('folder'),label(more+' more projects'))]:[]),
      ...(index.projects.length?[]:[append(link('','#new-project','project'),icon('folder'),append(label('Create project','grow'),small('Choose a working folder')))]));
    el('.roster').replaceChildren(...roster.map(p=>{
      const id=p.agentId, info=catalog.find(a=>a.agentId===id), route=snapshot?.planningRoutes?.find(r=>r.agentId===id);
      const state=isChat()?chatAgent(id)||{status:'waiting-for-host',detail:''}:null;
      const ready=state?!teamProblem(state):route?.ready||(!h&&info?.listening);
      const status=state?teamStatusLabel(state.status):ready?(route?.mode==='managed-cli'?'Managed CLI':'Listening'):info?.metered?'Metered API':info?.registered?'Registered':info?.canLaunch?'CLI installed':'Setup needed';
      const b=button(null,()=>{if(h){setReply(null);switchTab('Conversation',id);to.value=id;draftChanged()}else location.hash=settings},'agent');
      b.setAttribute('aria-pressed',String(filter===id));
      b.title='@'+id+' · '+(state?state.detail||status:route?.lastDelivery?planningDeliveryLabel(route.lastDelivery):status);
      return append(b,avatar(id),append(label(name(id),'grow'),small((id===h?.leaderAgentId?'Lead · ':'')+status)),label('','signal '+(ready?'':'off')));
    }));
    el('.providers').replaceChildren(...index.plugins.map(p=>{
      const b=button(null,()=>{switchTab('Plugins');el('[data-provider="'+p.name+'"]').scrollIntoView({block:'nearest'})},'plug');
      return append(b,icon(p.name.toLowerCase()),label(p.name,'grow'),small(p.configured?'Configured':'Set up',p.configured?'good':''));
    }),...links.map(p=>{
      const b=button(null,()=>{switchTab('Plugins');el('[data-provider="'+p.name+'"]').scrollIntoView({block:'nearest'})},'plug');
      return append(b,icon(p.name.toLowerCase()),
        label(p.name==='Slack'?'Slack':'Google Drive','grow'),small(p.connected?'Connected':p.configured?'Connect':'Set up',p.connected?'good':''));
    }),append(link('', '#sessions','plug'),icon('chat'),label('Agent terminals')),
      append(link('', '#home','plug'),icon('folder'),label('All projects')));
  }

  // One question to the project's General thread. Agents that are not in the project yet join it.
  function askCard(){
    const text=node('textarea');text.rows=3;text.maxLength=8000;text.placeholder='Ask anything about the project…';text.setAttribute('aria-label','Question');
    const card=box('info',node('h2','Ask your agents'),node('p','The agents you choose answer straight away in the General thread of '+(project?.name||'this workspace')+'. They read files but change nothing.'),text);
    const checks=catalog.filter(a=>!a.metered&&TEAM_HOSTS.includes(teamAgent(a).host)).map(a=>{
      const check=node('input');check.type='checkbox';check.value=a.agentId;check.checked=Boolean(a.registered||a.canLaunch);
      card.append(append(node('label',null,'option'),check,avatar(a.agentId,true),label(name(a.agentId),'grow'),small(a.canLaunch||a.registered?'':'Not installed')));
      return {check,agent:a};
    });
    const status=small('','amber'),send=button('Ask',ask,'primary');
    const requestId=crypto.randomUUID();let target,general,sent,key;
    async function ask(){
      const chosen=checks.filter(c=>c.check.checked).map(c=>c.agent);
      if(!text.value.trim()||!chosen.length||chosen.length>8){status.textContent='Write a question and choose one to eight agents.';return}
      send.disabled=true;status.textContent='';
      try{
        target=target||project||await post('/workspace-project',{});
        const path='/projects/'+encodeURIComponent(target.projectId),picked=JSON.stringify(chosen.map(teamAgent));
        if(key!==picked){
          const team=await post(path+'/team',{agents:chosen.map(teamAgent),requestId});
          key=picked;general=team.defaultThreadId;
          sent=chosen.map(a=>a.agentId).filter(id=>(team.agents||[]).some(m=>m.agentId===id));
          if(!general)throw new Error((team.agents||[]).map(a=>a.detail).join(' ')||'No agent could join the project.');
        }
        await post(roomPath(target.projectId,general)+'/messages',{message:text.value.trim(),mentions:sent,requestId:messageId});
        messageId=crypto.randomUUID();
        if(current())location.hash=roomLink({projectId:target.projectId,huddleId:general});
      }catch(error){status.textContent=error.message;send.disabled=false}
    }
    return append(card,status,box('row',send));
  }

  function welcome(){
    if(startPanel&&startProject===project?.projectId)return startPanel;
    startProject=project?.projectId;
    const choices=catalog.filter(a=>!a.metered);
    const goal=node('textarea');goal.rows=3;goal.maxLength=8000;goal.placeholder='What should the team work on?';
    goal.setAttribute('aria-label','Thread goal');
    const card=box('info',node('h2','Start a planning thread'),node('p',project?'Plan in '+project.name+' with two to eight participants.':'Use this local workspace or create a project with a different folder.'),goal,
      box('caption',label('Participants')));
    const checks=choices.map(a=>{
      const check=node('input');check.type='checkbox';check.value=a.agentId;
      const available=a.registered?'Registered':a.canLaunch?'CLI installed · register to reply':'Setup needed';
      card.append(append(node('label',null,'option'),check,avatar(a.agentId,true),label(name(a.agentId),'grow'),small(available)));
      return check;
    });
    const status=small('','amber'), start=button('Create planning thread',startRoom,'primary');
    let req, key;
    function update(){
      const count=checks.filter(c=>c.checked).length;
      start.disabled=!goal.value.trim()||count<2||count>8;
      status.textContent=count>8?'Select at most eight agents.':count<2?'Select at least two agents.':'';
    }
    async function startRoom(){
      const payload={goal:goal.value.trim(),agentIds:checks.filter(c=>c.checked).map(c=>c.value),requireManualApproval:true};
      if(key!==JSON.stringify(payload)){key=JSON.stringify(payload);req=crypto.randomUUID()}
      start.disabled=goal.disabled=true;checks.forEach(c=>c.disabled=true);
      try{
        const target=project||await post('/workspace-project',{});
        if(!current())return;
        const result=await post('/projects/'+encodeURIComponent(target.projectId)+'/huddles',{...payload,requestId:req});
        if(current())location.hash=roomLink(result.huddle||result);
      }catch(error){
        goal.disabled=false;checks.forEach(c=>c.disabled=false);update();status.textContent=error.message;
      }
    }
    goal.oninput=update;checks.forEach(c=>c.onchange=update);update();
    append(card,node('p','Selected agents can plan once connected. This uses no metered API budget. Work requires your approval.'),status,
      box('row',start,project?link('Project settings →',fragment('project',project.projectId)):link('Project setup →','#new-project')));
    return startPanel=box('welcome',askCard(),card,box('flowitem',icon('flow'),box('grow',node('strong','Already have chats in Codex, Claude or Gemini?'),
      small('Link them as one project. The originals stay as they are.')),link('Link chats','#link-sessions')));
  }

  // Who is in this chat. The owner can change it at any time.
  function chatPanel(){
    if(editing)return;
    el('.plantitle').textContent='Agents in this chat';
    const list=node('ol'),here=h.participants.map(p=>p.agentId);
    for(const id of here){
      const state=chatAgent(id)||{status:'waiting-for-host',detail:''};
      list.append(append(node('li',null,'step '+(teamProblem(state)||state.status==='dispatching'?'waiting':'done')),label(teamProblem(state)?'!':state.status==='dispatching'?'••':'✓','bullet'),
        box('',label(name(id)),small(teamStatusLabel(state.status)+(state.detail&&!['Ready.','Answered.'].includes(state.detail)?' · '+state.detail:'')))));
    }
    const change=button('Change agents',edit,'log'),panel=box('',list);
    if(!closed())panel.append(box('row',change,link('Start work →',fragment('project',h.projectId,'start-huddle'),'log')));
    if(!h.isDefault)panel.append(trashButton(h.projectId,h.huddleId,h.title));
    function edit(){
      editing=true;const status=small('','amber'),requestId=crypto.randomUUID();
      const checks=catalog.filter(a=>here.includes(a.agentId)||!a.metered&&TEAM_HOSTS.includes(teamAgent(a).host)).map(a=>{
        const check=node('input');check.type='checkbox';check.value=a.agentId;check.checked=here.includes(a.agentId);return {check,agent:a};
      });
      const finish=()=>{editing=false;lastPlan='';refresh(true)};
      const save=button('Save',async()=>{
        const agentIds=checks.filter(c=>c.check.checked).map(c=>c.agent.agentId);
        if(!agentIds.length||agentIds.length>8){status.textContent='Choose one to eight agents.';return}
        save.disabled=true;
        try{await api('/projects/'+encodeURIComponent(h.projectId)+'/chats/'+encodeURIComponent(h.huddleId)+'/participants',{method:'PUT',body:JSON.stringify({agentIds,requestId})});finish()}
        catch(error){status.textContent=error.message;save.disabled=false}
      },'primary');
      panel.replaceChildren(...checks.map(({check,agent})=>append(node('label',null,'option'),check,avatar(agent.agentId,true),label(name(agent.agentId),'grow'))),status,box('row',save,button('Cancel',finish)));
    }
    el('.steps').replaceChildren(panel);
  }

  function plan(){
    if(isChat()){chatPanel();return}
    el('.plantitle').textContent='Execution plan';
    const items=[];
    const step=(title,owner,status,detail)=>items.push({title,owner,status,detail});
    if(!h){
      step('Choose a project',project?.name||'Use this workspace or choose a folder',project?'done':'now');
      const count=catalog.filter(a=>a.registered||a.metered).length;
      step('Connect agents',count+' available for planning',count>=2?'done':'pending');
      step('Agree on roles','Each agent accepts the same revision','pending');
      step('Review and approve','You decide when work can start','pending');
      step('Track assignments','Progress, blockers and reviews','pending');
    }else{
      const accepted=h.participants.filter(p=>p.acceptedRevision===h.revision).length;
      step('Agree on the plan',accepted+' of '+h.participants.length+' accepted · v'+h.revision,h.allAccepted?'done':'now');
      step('Authorize work',h.workAuthorized?'Revision '+h.revision+' approved':closed()?h.state:h.allAccepted?'Waiting for approval':'Awaiting agreement',
        h.workAuthorized?'done':h.allAccepted&&!closed()?'now':'pending');
      const latest=events().filter(e=>e.revision===h.revision);
      for(const p of h.participants){
        const reports=latest.filter(e=>e.actorId===p.agentId&&e.actorKind==='Agent'&&['work.progress','work.native_reply','work.review'].includes(e.kind));
        const report=reports.findLast(e=>data(e).stepStatus);
        const question=index.threads.find(t=>t.huddleId===h.huddleId)?.questions.find(q=>q.actorId===p.agentId);
        const update=report&&data(report).stepStatus;
        const review=latest.findLast(e=>e.kind==='work.review'&&data(e).targetAgentId===p.agentId);
        const changes=review&&data(review).verdict==='changes_requested'&&review.sequence>(report?.sequence||0);
        const state=closed()?h.state:!h.workAuthorized?(p.acceptedRevision===h.revision?'Accepted':p.role?'Proposed':'Awaiting role'):
          question?'Needs you':changes?'Changes requested':update==='done'?'Done':update==='blocked'?'Blocked':update==='running'?'Running':reports.length?'Update posted':'Assigned';
        step(p.role||'Define contribution',name(p.agentId)+' · '+state,state==='Done'?'done':
          ['Blocked','Needs you','Changes requested','Running','Update posted'].includes(state)?'now':'pending',
          [p.contribution,question?.message||reports.at(-1)?.message].filter(Boolean).join('\n'));
      }
    }
    const meter=box('meter'), list=node('ol');
    for(const i of items){
      meter.append(node('i',null,i.status));
      const text=box('',label(i.title),small(i.owner));
      if(i.detail){
        const details=node('details');append(details,node('summary','Details'),node('p',i.detail));text.append(details);
      }
      list.append(append(node('li',null,'step '+(i.status==='now'?'waiting':i.status)),
        label(i.status==='done'?'✓':i.status==='now'?'••':'','bullet'),text));
    }
    const summary=small(items.filter(i=>i.status==='done').length+' of '+items.length+' steps complete'+(closed()?' · '+h.state:''));
    el('.steps').replaceChildren(summary,meter,list);
    if(h)el('.steps').append(link('Review plan and controls →',roomLink(h)+'/settings','log'));
  }

  function inbox(){
    const cards=[];
    const threads=[...index.threads].sort((a,b)=>Number(b.huddleId===huddleId)-Number(a.huddleId===huddleId));
    for(const t of threads){
      const inRoom=t.huddleId===huddleId;
      const title=small(projectName(t.projectId)+' / '+t.name);
      if(t.needsApproval)cards.push(box('ask',title,node('h3','Approve revision '+t.revision+'?'),
        node('p','All participants have accepted. Check the assignments and destinations before authorizing work.'),
        link('Review plan',roomLink(t)+'/settings','primary')));
      for(const e of t.questions){
        const card=box('ask',box('row',avatar(e.actorId,true),node('strong',name(e.actorId),'grow'),small('v'+t.revision)),
          small(projectName(t.projectId)+' / '+t.name),node('h3',e.message),node('p',data(e).proposedAction));
        if(!inRoom){card.append(link('Open thread',roomLink(t),'primary'));cards.push(card);continue}
        const note=node('textarea');note.placeholder='Write guidance…';note.maxLength=8000;note.hidden=true;note.setAttribute('aria-label','Guidance');
        const result=small('','amber'), submit=button('Send decision',resolve,'primary');
        let decision='', requestId=crypto.randomUUID();
        const options=[['approve','Approve next step'],['guide','Give guidance'],['reject','Reject']].map(([value,title])=>{
          const radio=node('input');radio.type='radio';radio.name='choice-'+e.eventId;radio.value=value;
          radio.onchange=()=>{decision=value;note.hidden=value!=='guide';update()};
          card.append(append(node('label',null,'option'),radio,label(title)));
          return radio;
        });
        function update(){requestId=crypto.randomUUID();submit.disabled=!decision||decision==='guide'&&!note.value.trim()}
        async function resolve(){
          submit.disabled=note.disabled=true;options.forEach(o=>o.disabled=true);
          try{
            await post(base+'/checkpoints/'+encodeURIComponent(e.eventId)+'/resolve',{decision,requestId,note:decision==='guide'?note.value.trim():null});
            card.replaceChildren(small('Decision recorded','good'));refresh(true);
          }catch(error){result.textContent=error.message;submit.disabled=note.disabled=false;options.forEach(o=>o.disabled=false)}
        }
        note.oninput=update;update();append(card,note,submit,result);cards.push(card);
      }
    }
    el('.total').textContent=cards.length;
    el('.questions').replaceChildren(...(cards.length?cards:[box('ask',small('No outstanding decisions.'))]));
  }

  function receipt(e,id){
    if(isChat()){
      // One answer covers every message the agent had not read yet.
      const turn=deliveries.filter(d=>d.agentId===id&&d.targetSequence>=e.sequence).sort((a,b)=>a.targetSequence-b.targetSequence)[0];
      if(turn)return turn.status==='completed'?'answered':teamStatusLabel(turn.status).toLowerCase();
      const state=chatAgent(id);
      return closed()?'unconfirmed':!state?'left the chat':teamProblem(state)&&state.status!=='failed'?'not available':'waiting';
    }
    const ack=events().findLast(r=>r.kind==='handoff.receipt'&&r.actorId===id&&data(r).replyToEventId===e.eventId);
    if(ack&&data(ack).receipt==='answered')return 'answered';
    const delivery=deliveries.find(d=>d.agentId===id&&d.targetSequence===e.sequence&&d.revision===e.revision);
    if(delivery?.replyRecorded)return 'answered';
    if(ack)return data(ack).receipt;
    if(delivery)return 'host '+delivery.status;
    return e.revision===h.revision&&!closed()?'queued':'unconfirmed';
  }
  function messageBlock(value){
    const paragraph=node('p');
    // Keep references clickable, but never render provider text as markup or fetch a preview.
    for(const part of value.split(/(https:\/\/[^\s<>"\x60]+)/g)){
      let url;
      if(part.startsWith('https://'))try{url=new URL(part)}catch{}
      if(url&&!url.username&&!url.password&&!url.port&&
          (url.hostname.endsWith('.slack.com')||['docs.google.com','drive.google.com'].includes(url.hostname))){
        const a=link(part,url.href);a.target='_blank';a.rel='noopener noreferrer';paragraph.append(a);
      }else paragraph.append(part);
    }
    return paragraph;
  }
  function conversation(){
    const rows=[];
    if(filter)rows.push(box('row filterline',label('Messages with '+name(filter)),button('Show all',()=>switchTab('Conversation'))));
    const owner=()=>label(studioOwner.slice(0,1).toUpperCase(),'unit portrait');
    const config=roomLink(h)+'/settings';
    const unavailable=isChat()&&!closed()?chatStatus.filter(d=>d.status==='waiting-for-host'):[];
    if(unavailable.length)rows.push(box('info',...unavailable.map(d=>node('p',name(d.agentId)+' cannot answer. '+d.detail))));
    const missing=isChat()?[]:h.participants.filter(p=>!snapshot.planningRoutes?.some(r=>r.agentId===p.agentId&&r.ready)&&!h.modelProfiles?.[p.agentId]);
    if(missing.length&&!closed()&&!h.workAuthorized)rows.push(box('info',
      box('row',label('','signal amber'),node('strong','Waiting for agent connections')),
      node('p',missing.map(p=>name(p.agentId)).join(', ')+(missing.length===1?' has':' have')+' no active planning route. Messages stay in this shared thread.'),
      link('Manage connections →',config)));
    for(const e of events()){
      const d=data(e), targets=validTargets(e);
      if(filter&&e.actorId!==filter&&!targets.includes(filter)&&d.recipient!==filter)continue;
      if(e.kind==='handoff.receipt'&&!e.message)continue;
      const isOwner=e.actorKind==='Owner', system=e.actorKind==='System';
      const who=isOwner?'You':system?'Huddle':name(e.actorId);
      const headings={'work.approved':'Work authorized','plan.accepted':'Plan accepted','plan.role_proposed':'Proposed a role',
        'work.checkpoint_requested':'Needs your decision','work.checkpoint_resolved':'Decision · '+d.decision,
        'work.review':'Review · '+d.verdict,'work.native_reply':'Native reply','handoff.receipt':'Answer',
        'blackboard.published':'Knowledge · '+d.key+' · v'+d.version,'huddle.created':'Goal','work.progress':d.stepStatus||'Progress'};
      if(isChat())Object.assign(headings,{'huddle.created':'Chat started','chat.participants_changed':'Agents changed','work.native_reply':''});
      const text=e.kind==='chat.participants_changed'?(d.agents||[]).map(name).join(', '):isChat()&&e.kind==='huddle.created'?'':e.kind==='huddle.created'?d.goal||h.goal:e.message||d.roles?.find(p=>p.agentId===e.actorId)?.contribution||'';
      const time=node('time',new Date(e.createdAtUtc).toLocaleTimeString([],{hour:'2-digit',minute:'2-digit'}));time.title=date(e.createdAtUtc);
      const head=box('row posthead',label(who));
      if(targets.length)append(head,icon('arrow'),label(targets.map(name).join(', '),'target'));
      if(d.recipient)append(head,icon('arrow'),label(d.recipient===studioOwner?'You':name(d.recipient),'target'));
      if(!closed()&&!isOwner&&!system)head.append(button('Reply',()=>setReply(e)));
      head.append(time);
      const content=box('',head);
      const caption=headings[e.kind]||(!text?humanWords(e.kind):'');
      if(caption)content.append(small(caption+(isChat()?'':' · v'+e.revision),e.kind==='work.checkpoint_requested'?'amber':''));
      const original=d.replyToEventId&&events().find(x=>x.eventId===d.replyToEventId);
      if(original)content.append(small('↳ '+threadExcerpt(original.message,100)));
      const chunks=text.split(/\x60{3}/);
      chunks.forEach((value,i)=>{if(value.trim())content.append(i%2?node('pre',value.trim()):messageBlock(value.trim()))});
      if(d.artifactRef)content.append(label(d.artifactRef,'log'));
      if(d.proposedAction)content.append(node('p',d.proposedAction));
      if(targets.length)content.append(box('row receipt',label(targets.map(id=>name(id)+' · '+receipt(e,id)).join('  /  '))));
      rows.push(box('post',isOwner?owner():system?label('H','unit'):avatar(e.actorId),content));
    }
    return rows;
  }

  function handoffs(){
    const edges=new Map(), history=[];
    for(const e of events()){
      const from=e.actorKind==='Owner'?'You':name(e.actorId);
      for(const id of validTargets(e)){
        if(e.actorKind==='Agent'&&e.actorId===id)continue;
        const state=receipt(e,id), key=JSON.stringify([e.actorKind,e.actorId,id]);
        if(!edges.has(key))edges.set(key,{from,id,count:0,waiting:0});
        const edge=edges.get(key);edge.count++;
        if(state!=='answered'&&e.revision===h.revision&&!closed())edge.waiting++;
        history.unshift(box('flowitem',avatar(id),box('grow',node('strong',from+' → '+name(id)),
          node('p',threadExcerpt(e.message,190)),small(date(e.createdAtUtc)+' · v'+e.revision+' · #'+e.sequence)),
          label(state,'pill '+(state==='answered'?'approved':''))));
      }
    }
    const graph=box('info',node('h2','Communication map'),node('p','Addressed messages are visible to the entire room. Pending counts reflect unconfirmed answers on this revision.'));
    for(const edge of [...edges.values()].sort((a,b)=>b.waiting-a.waiting))
      graph.append(box('flowitem',label(edge.from),icon('arrow'),avatar(edge.id,true),label(name(edge.id),'grow'),
        small(edge.count+' sent'),label(edge.waiting+' pending',edge.waiting?'amber':'good')));
    if(!history.length)graph.append(small('Select an agent in the composer to start a handoff.'));
    const routes=box('info',node('h2','Delivery routes'));
    for(const r of snapshot.planningRoutes||[])routes.append(box('flowitem',avatar(r.agentId,true),box('grow',label(name(r.agentId)),
      small(r.lastDelivery?planningDeliveryLabel(r.lastDelivery):r.ready?r.mode:'No listening route confirmed'))));
    for(const d of deliveries)routes.append(small(name(d.agentId)+' · '+d.host+' · v'+d.revision+' · '+d.status+(d.targetSequence?' · #'+d.targetSequence:'')));
    return [graph,routes,...history];
  }

  function linkPicker(provider){
    const slack=provider.name==='Slack', title=slack?'Slack':'Google Drive';
    const connected=provider.connected, ready=provider.configured;
    const card=box('info',box('row',icon(provider.name.toLowerCase()),
      node('strong',title,'grow'),small(connected?'Connected':provider.pending?'Awaiting consent':ready?'OAuth ready':'Setup needed',connected?'good':'')),
      node('p',slack?'Find message permalinks in your Slack account.':'Find file links by name. Drive access is limited to metadata.'));
    card.dataset.provider=provider.name;
    const status=small('','amber'), fields=box(''), results=box('');
    const action=button(connected?'Disconnect':provider.pending?'Cancel connection':'Connect '+title,authorize,'log');
    async function authorize(){
      action.disabled=true;
      try{
        const disconnect=connected||provider.pending;
        const result=await post('/links/'+provider.name+(disconnect?'/disconnect':'/connect'),{});
        if(disconnect){refresh(true);return}
        const a=link('Continue to '+title+' ↗',result.url,'log');
        a.target='_blank';a.rel='noopener noreferrer';
        action.replaceWith(a,button('Cancel',async()=>{
          try{await post('/links/'+provider.name+'/disconnect',{});refresh(true)}
          catch(error){status.textContent=error.message}
        },'log'));
        card.dataset.wait='true';
        status.textContent='Complete sign-in within five minutes, then return to this tab.';
        refresh(true);
      }catch(error){status.textContent=error.message;action.disabled=false}
    }
    const setup=node('details');
    const prefix='HUDDLE_'+(slack?'SLACK':'GOOGLE');
    append(setup,node('summary','OAuth setup'),node('p','Set '+prefix+'_CLIENT_ID and '+prefix+'_CLIENT_SECRET on the server. Register the callback below and restart Huddle.'),
      node('pre',provider.callback+'\n'+provider.scope),small(slack?'Requires a trusted HTTPS localhost certificate.':'Enable the Google Drive API on the OAuth project.'));
    append(card,setup,ready&&action,status,fields);
    if(!h||closed()){
      card.append(small('Open an active thread to attach a link.'));return card;
    }
    function attach(value){
      let url;
      try{url=new URL(value)}catch{}
      if(!url||url.protocol!=='https:'||url.port||url.username||url.password||
          !(slack?url.hostname.endsWith('.slack.com')&&/^\/archives\/[A-Za-z0-9]+\/p\d+/.test(url.pathname):
            ['drive.google.com','docs.google.com'].includes(url.hostname))){
        status.textContent='Paste a valid '+title+' link.';return;
      }
      const draft=(input.value+'\n'+title+' · '+url.href.replaceAll('@','%40')).trim();
      if(draft.length>input.maxLength){status.textContent='The message would be too long.';return}
      input.value=draft;draftChanged();switchTab('Conversation');input.focus();
      feedback.textContent='Review the link and recipient before sending. The entire room can see the URL. Access permissions stay unchanged.';
    }
    if(connected){
      const query=node('input');query.type='text';query.maxLength=160;
      query.placeholder=slack?'Search Slack messages':'Search file names';query.setAttribute('aria-label',query.placeholder);
      const find=button('Search '+title,async()=>{
        if(!query.value.trim())return;
        find.disabled=true;results.replaceChildren(small('Searching…'));
        try{
          const matches=await post('/links/'+provider.name+'/search',{query:query.value.trim()});
          results.replaceChildren(...matches.items.map(hit=>box('flowitem',label(hit.title||hit.url,'grow'),button('Add link',()=>attach(hit.url),'log'))));
          if(!matches.items.length)results.append(small('No matching links.'));
        }catch(error){results.replaceChildren(small(error.message,'amber'))}
        finally{find.disabled=false}
      },'log');
      append(fields,query,find,results);
    }
    const pasted=node('input');pasted.type='text';pasted.placeholder='Paste a '+title+' link';pasted.setAttribute('aria-label',pasted.placeholder);
    append(fields,pasted,button('Add link to draft',()=>attach(pasted.value.trim()),'log'),
      small('Only the URL goes into your draft. Anyone opening it needs their own access.'));
    return card;
  }

  function plugin(p){
    const git=p.name==='Git';
    const card=box('info',box('row',icon(p.name.toLowerCase()),node('strong',p.name,'grow'),
      small(git?'Local':p.configured?'Configured':'Setup needed',p.configured?'good':'amber')),
      node('p',p.scope+(p.resource?' · '+p.resource:'')));
    card.dataset.provider=p.name;
    if(!p.configured){
      append(card,small('Set '+p.setup+' on the server and restart Huddle.'),small('Use read-only access. Keep keys out of messages.'));
      return card;
    }
    if(!h){card.append(small('Open a thread to use this plugin.'));return card}
    const ref=node('input');ref.type='text';ref.placeholder=p.example||'';ref.hidden=git;
    ref.setAttribute('aria-label',p.name+' reference');
    const allow=node('input');allow.type='checkbox';
    const run=button(git?'Read Git status':'Look up and check access',lookup,'log');
    const result=box('');
    function toggle(){run.disabled=!allow.checked||(!git&&!ref.value.trim())}
    allow.onchange=toggle;ref.oninput=()=>{allow.checked=false;toggle()};toggle();
    async function lookup(){
      allow.checked=false;toggle();allow.disabled=ref.disabled=true;
      result.replaceChildren(small('Reading…'));
      try{
        const value=await post(base+'/plugins/'+p.name,{reference:ref.value,allowRead:true});
        result.replaceChildren(small('Read succeeded · '+new Date().toLocaleTimeString(),'good'),node('pre',value.summary));
        if(!closed())result.append(button('Add to draft',()=>{
          const draft=(input.value+'\n[Reference · '+p.name+']\n'+value.summary.replaceAll('@','＠')).trim();
          if(draft.length>input.maxLength){feedback.textContent='Result exceeds the message limit. Select a smaller excerpt.';return}
          input.value=draft;draftChanged();switchTab('Conversation');input.focus();
        },'log'));
      }catch(error){result.replaceChildren(small(error.message,'amber'))}
      finally{allow.disabled=ref.disabled=false}
    }
    return append(card,ref,append(node('label',null,'row'),allow,label(git?'Allow one local status read':'Send this ID to '+p.name+' once')),run,result);
  }

  function knowledge(){
    const rows=[box('info',node('h2','Shared blackboard'),node('p','Agents publish versioned contracts, decisions and notes using huddle_blackboard_put. Open an entry to read its latest version.'))];
    for(const item of snapshot.blackboard||[]){
      const value=node('pre');value.hidden=true;
      const open=button('Read entry',async()=>{
        if(!value.hidden){value.hidden=true;open.textContent='Read entry';return}
        open.disabled=true;
        try{
          const entry=await api(base+'/blackboard/'+item.key.split('/').map(encodeURIComponent).join('/'));
          value.textContent=entry.content;value.hidden=false;open.textContent='Hide v'+entry.version;
        }catch(error){feedback.textContent=error.message}finally{open.disabled=false}
      },'log');
      rows.push(box('info',node('strong',item.title),small(item.key+' · v'+item.version+' · '+name(item.authorId)),open,value));
    }
    return rows;
  }
  function tokenUse(){
    if(!usage)return [box('info',small('Loading token use… Only the .NET edition records it.'))];
    const count=n=>Number(n).toLocaleString('en-US'), total=list=>list.reduce((t,u)=>({input:t.input+u.inputTokens,cached:t.cached+u.cachedInputTokens,output:t.output+u.outputTokens}),{input:0,cached:0,output:0});
    const share=t=>t.input?Math.round(100*t.cached/t.input)+'% from cache':'none from cache';
    const line=t=>count(t.input)+' in · '+share(t)+' · '+count(t.output)+' out';
    const rows=[box('info',node('h2',count(total(usage.thread).input+total(usage.thread).output)+' tokens in this thread'),node('p',line(total(usage.thread))),
      small('Whole project: '+line(total(usage.project))),
      small('Reported by each agent’s command-line tool. Cached input costs less and is part of the input. Work in desktop apps is not counted.'))];
    for(const p of h.participants){
      const u=usage.thread.find(x=>x.agentId===p.agentId), missing=u?u.turns-u.reported:0;
      rows.push(box('flowitem',avatar(p.agentId),box('grow',node('strong',name(p.agentId)),
        small(!u?'No turns yet':u.turns+(u.turns===1?' turn':' turns')+(missing?' · '+missing+' without a token count':''))),
        label(u?.reported?line(total([u])):'No token count','muted')));
    }
    return rows;
  }
  function costs(){
    const b=snapshot.budget, t=snapshot.telemetry;
    const usd=n=>'$'+Number(n).toLocaleString('en-US',{minimumFractionDigits:2,maximumFractionDigits:6});
    const rows=[box('info',node('h2',usd(b.reservedUsd)+' reserved of '+usd(b.limitUsd)),node('p',b.calls+' of '+b.maxCalls+' API calls · '+t.outputTokens+' output tokens · '+Math.round(100*t.cacheHitRatio)+'% cached input'),
      small('Reservations protect the planning limit. Estimated usage excludes native subscriptions and third-party fees.'))];
    for(const p of h.participants){
      const calls=b.attempts.filter(a=>a.agentId===p.agentId), priced=calls.filter(a=>a.estimatedUsageUsd!=null);
      const sum=(list,field)=>usd(list.reduce((v,a)=>v+a[field],0));
      rows.push(box('flowitem',avatar(p.agentId),box('grow',node('strong',name(p.agentId)),
        small(calls.length?calls.length+' calls · '+sum(calls,'reservedUsd')+' reserved':'No Huddle API calls')),
        label(priced.length?sum(priced,'estimatedUsageUsd')+' estimated ('+priced.length+'/'+calls.length+')':'No estimate','muted')));
    }
    return rows.concat((b.notices||[]).map(n=>small(n,'amber')));
  }

  function draftChanged(){messageId=crypto.randomUUID();send.disabled=sending||!input.value.trim()||closed()}
  function setReply(e){
    replyId=e?.eventId||null;
    const bar=el('.reply');bar.hidden=!e;bar.replaceChildren();
    if(e){
      to.value=e.actorId;append(bar,label('Reply to '+name(e.actorId)+' · '+threadExcerpt(e.message,50),'grow'),button('Cancel',()=>setReply(null)));
      input.focus();
    }
    draftChanged();
  }
  function livePane(){
    if(live?.key!==h.huddleId){
      endLive();
      live=livePanes({projectId:h.projectId,huddleId:h.huddleId,closed,refresh:()=>refresh(true),say:text=>{feedback.textContent=text},title:()=>project?.name||'Huddle',
        lastMessage:id=>threadExcerpt(events().findLast(e=>e.actorId===id&&e.actorKind==='Agent'&&e.message)?.message,600),
        agents:()=>h.participants.map(p=>({id:p.agentId,name:name(p.agentId),host:catalog.find(a=>a.agentId===p.agentId)?.managedProviderId||planningNativeHostId({agentId:p.agentId}),avatar:()=>avatar(p.agentId,true),
          status:isChat()?teamStatusLabel((chatAgent(p.agentId)||{status:'waiting-for-host'}).status):closed()?h.state:h.workAuthorized?'Work approved':p.acceptedRevision===h.revision?'Accepted the plan':p.role?'Proposed a role':'Planning'}))});
      pane.classList.add('livepane');pane.replaceChildren(live.root);lastPane='';
    }
    live.update();
  }
  input.oninput=draftChanged;to.onchange=()=>setReply(null);
  input.onkeydown=e=>{if(e.key==='Enter'&&!e.shiftKey&&!e.isComposing){e.preventDefault();send.click()}};
  send.onclick=async()=>{
    if(sending||!h||closed()||!input.value.trim())return;
    sending=input.disabled=to.disabled=send.disabled=true;feedback.textContent='';
    try{
      const tokens=Array.from(input.value.toLowerCase().matchAll(/@([a-z0-9_-]+)/g),m=>m[1]);
      const addressed=h.participants.some(p=>tokens.includes(p.agentId.toLowerCase()))||tokens.includes('leader');
      const mentions=to.value==='all'&&addressed?[]:[to.value];
      await post(base+'/messages',{message:input.value.trim(),mentions,requestId:messageId,replyToEventId:replyId});
      input.value='';setReply(null);follow=true;filter='';lastPane='';refresh(true);
    }catch(error){feedback.textContent=error.message+' Check the timeline before retrying.'}
    finally{sending=input.disabled=to.disabled=false;send.disabled=!input.value.trim();input.focus()}
  };
  pane.onscroll=()=>{follow=pane.scrollHeight-pane.scrollTop-pane.clientHeight<50};
  function render(){
    const roster=JSON.stringify([h?.participants.map(p=>p.agentId),chatStatus,h?.huddleId,h?.title,h?.revision,h?.leaderAgentId,catalog,links,snapshot?.planningRoutes,index.plugins,index.projects,index.threads.map(t=>[t.huddleId,t.name,t.state]),filter]);
    if(lastRail!==roster){
      rail();lastRail=roster;
      const people=h?h.participants.map(p=>p.agentId).join():'';
      if(h&&to.dataset.people!==people){
        const chosen=to.value;to.dataset.people=people;to.replaceChildren(new Option('All agents','all'));
        for(const p of h.participants)to.add(new Option(name(p.agentId),p.agentId));
        to.value=h.participants.some(p=>p.agentId===chosen)?chosen:'all';
        input.placeholder=isChat()?'Ask everyone, or @mention an agent…':'Message the team or @mention an agent…';
        draftChanged();
      }
    }
    const planKey=JSON.stringify([chatStatus,h?.lastEventSequence,h?.state,project?.projectId,catalog]);
    if(lastPlan!==planKey){plan();lastPlan=planKey}
    const inboxKey=JSON.stringify(index.threads.filter(t=>t.needsApproval||t.questions.length).map(t=>[t.huddleId,t.revision,t.needsApproval,t.questions]).sort(([a],[b])=>a.localeCompare(b)));
    if(lastInbox!==inboxKey){inbox();lastInbox=inboxKey}
    Array.from(el('.tabs').children).forEach((b,i)=>{b.setAttribute('aria-pressed',String(tab===tabs[i][0]));b.hidden=isChat()&&['Handoffs','Knowledge'].includes(tabs[i][0])});
    composer.hidden=!h||closed()||!['Conversation','Live'].includes(tab);
    if(tab==='Live'&&h){livePane();return}
    endLive();
    const signature=JSON.stringify([tab,filter,h?.huddleId,tab==='Plugins'?index.plugins:tab==='Git'?null:!h?project?.projectId:
      tab==='Usage'?[snapshot.budget,usage]:tab==='Knowledge'?snapshot.blackboard:[h.lastEventSequence,h.state,snapshot.planningRoutes,deliveries,chatStatus]]);
    if(lastPane===signature)return;
    const scroll=lastPane?pane.scrollTop:0;
    let rows;
    if(tab==='Plugins')rows=[node('h2','Plugin access'),...links.map(linkPicker),...index.plugins.map(plugin),plugin({name:'Git',configured:true,scope:'Branch, changed paths and merge conflicts'})];
    else if(tab==='Git'){
      rows=[plugin({name:'Git',configured:true,scope:'Working folder · branch and local changes'}),node('h2','Peer reviews')];
      const reviews=events().filter(e=>e.kind==='work.review');
      for(const e of reviews.reverse())rows.push(box('info',node('strong',name(e.actorId)+' → '+name(data(e).targetAgentId)),small(data(e).verdict+' · v'+e.revision),node('p',e.message),small(data(e).artifactRef||'')));
      if(!reviews.length)rows.push(box('info',small('No reviews submitted.')));
    }
    else if(!h)rows=tab==='Conversation'?[welcome()]:[box('info',node('h2',tab==='Live'?'Watch agents':tab),node('p',({
      Handoffs:'Address one participant or the whole room. Track directed messages, receipts and replies here.',
      Live:'Every agent of a thread works here side by side: its steps, or a terminal you can type in.',
      Knowledge:'The shared blackboard keeps versioned contracts and notes with each thread.',
      Usage:'The tokens each agent used appear here once a thread starts.'
    })[tab]),button('Start planning',()=>switchTab('Conversation'),'log'))];
    else rows=tab==='Conversation'?conversation():tab==='Handoffs'?handoffs():tab==='Knowledge'?knowledge():[...tokenUse(),...(isChat()||!snapshot.budget.limitUsd&&!snapshot.budget.calls?[]:costs())];
    pane.replaceChildren(...rows);
    pane.scrollTop=tab==='Conversation'&&follow&&h?pane.scrollHeight:scroll;
    lastPane=signature;
  }
  async function refresh(force=false){
    if(!current())return;
    if(busy){again=true;return}
    busy=true;clearTimeout(timer);
    let delay=3000;
    try{
      if(document.hidden&&!force)return;
      const [next,accounts]=await Promise.all([api('/studio'),api('/links')]);
      if(!current())return;
      if(!projectId&&next.threads.length){
        const t=next.threads.find(t=>!['Stopped','Expired'].includes(t.state))||next.threads[0];
        projectId=t.projectId;huddleId=t.huddleId;
        history.replaceState(null,'',roomLink(t));
      }
      if(projectId&&!huddleId){
        // A project opens in its General thread, otherwise in its latest open thread.
        const own=next.threads.filter(t=>t.projectId===projectId), t=own.find(t=>t.isDefault)||own.find(t=>!['Stopped','Expired'].includes(t.state));
        if(t){huddleId=t.huddleId;history.replaceState(null,'',roomLink(t))}
        else if(!next.projects.some(p=>p.projectId===projectId)){location.replace('#home');return}
      }
      const target=next.threads.find(t=>t.huddleId===huddleId&&t.projectId===projectId);
      if(huddleId&&!target){location.replace('#studio');return}
      const path=target&&roomPath(projectId,huddleId);
      const full=force||tick%4===0||target?.updatedAtUtc!==h?.updatedAtUtc||target?.lastEventSequence>h?.lastEventSequence||target?.state!==h?.state;
      const chat=target?.kind==='chat';
      const [people,value,historyData,statusData,used]=await Promise.all([
        !catalog.length||tick%10===0?api('/planning-participants'):null,
        path&&full?api(path):null,path&&(full||chat)?api(path+'/deliveries'):null,chat?api(path+'/destinations'):null,
        path&&tab==='Usage'?api(path+'/usage').catch(()=>null):null
      ]);
      if(!current())return;
      for(const p of accounts.items){
        const prior=links.find(old=>old.name===p.name);
        if(tab==='Plugins'&&JSON.stringify(prior)!==JSON.stringify(p)){
          const card=el('.bodypane [data-provider="'+p.name+'"]');
          if(card&&!(card.dataset.wait&&p.pending))card.replaceWith(linkPicker(p));
        }
      }
      links=accounts.items;
      index=next;catalog=people?.items||catalog;snapshot=value||snapshot;deliveries=historyData?.items||deliveries;chatStatus=statusData?.items||[];usage=used;
      h=snapshot?.huddle;base=path;project=index.projects.find(p=>p.projectId===projectId)||index.projects[0];
      render();tick++;
      el('.live').classList.remove('amber');
      el('.live').replaceChildren(label('','signal'),label('Up to date'));
      if(feedback.dataset.retry){feedback.textContent='';delete feedback.dataset.retry}
    }catch(error){
      if(current()){
        delay=6000;el('.live').classList.add('amber');el('.live').textContent='Reconnecting';
        feedback.dataset.retry='true';feedback.textContent=error.message+' Retrying…';
      }
    }finally{
      busy=false;
      if(current()){
        const retry=again;again=false;
        timer=setTimeout(()=>refresh(retry),retry?0:delay);
      }
    }
  }
  await refresh(true);
}
