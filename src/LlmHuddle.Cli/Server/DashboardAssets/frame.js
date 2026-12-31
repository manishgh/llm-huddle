'use strict';
// What every page shares: icons, agent pictures, and the sidebar with projects, LLMs and plugins.
// The Python edition has no overview endpoint and keeps the plain sidebar of index.html.
const framePaths={
  search:'M18 10a8 8 0 1 1-16 0 8 8 0 0 1 16 0M16 16l6 6',
  settings:'M3 7h3m5 0h10M3 17h10m5 0h3M6 4h5v6H6zM13 14h5v6h-5z',
  plus:'M5 12h14M12 5v14',menu:'M3 5h18M3 12h18M3 19h18',
  folder:'M2 5h8l2 3h10v12H2z',
  plug:'M6 8h12v3a6 6 0 0 1-12 0zM9 8V3m6 5V3m-3 14v5',
  send:'M12 20V4m-7 7 7-7 7 7',chat:'M3 4h18v13H9l-6 4z',
  flow:'M3 3h6v6H3zM15 15h6v6h-6zM6 9v9h9M9 6h9v4',
  book:'M4 20V5q0-2 2-2h14v18H6q-4 0-1-4h15',
  git:'M6 3v14m0 0c0-6 12 0 12-10M9 19a3 3 0 1 1-6 0 3 3 0 0 1 6 0M21 5a3 3 0 1 1-6 0 3 3 0 0 1 6 0',
  panes:'M3 4h8v16H3zM13 4h8v7h-8zM13 13h8v7h-8z',
  costs:'M3 3v18h18M8 16v-4m5 4V6m5 10V9',arrow:'M3 12h18m-6-6 6 6-6 6',
  home:'M3 11 12 4l9 7v9h-6v-6H9v6H3z',terminal:'M3 4h18v16H3zM7 9l3 3-3 3m5 0h4',
  trash:'M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13',computer:'M3 5h18v11H3zM8 20h8m-4-4v4'
};
function frameIcon(key){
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
  }else if(Object.hasOwn(framePaths,key)){
    const path=svg('path');path.setAttribute('d',framePaths[key]);path.setAttribute('fill','none');
    path.setAttribute('stroke','currentColor');path.setAttribute('stroke-width','1.75');
    path.setAttribute('stroke-linecap','round');path.setAttribute('stroke-linejoin','round');image.append(path);
  }else{
    const use=svg('use');use.setAttribute('href','#huc-'+key);image.append(use);
  }
  return image;
}
/** The picture of an agent. <info> is its entry in the list of agents, when there is one. */
function frameAvatar(id,info,mini=false,title=''){
  const host=planningNativeHostId(info||{agentId:id}),key=host==='agy'?'antigravity':host;
  const known=['codex','gemini','claude'].includes(key),unit=node('span','','unit '+(mini?'mini ':'')+(known||key==='antigravity'?key:''));
  unit.append(known?frameIcon(key):key==='antigravity'?'A':(info?.displayName||agentName(id)).slice(0,1));
  if(title)unit.title=title;
  return unit;
}
// Agents on another computer have a folder only in the projects they were added to.
const agentInProject=(agent,projectId)=>!agent.computer||Boolean(projectId&&agent.projects?.includes(projectId));

// The last known content of the sidebar. Pages show it at once and then read it again.
const frameData={index:null,links:[],catalog:[],team:{}};
let frameStartTab=null;

/** The thread a project opens in: General, otherwise its latest open thread. */
function mainThread(index,projectId){
  const own=index.threads.filter(t=>t.projectId===projectId);
  return own.find(t=>t.isDefault)||own.find(t=>!['Stopped','Expired'].includes(t.state));
}

/** What a list says next to a thread. A chat only speaks up when one of its plans does. */
function threadNote(t){
  if(t.questions?.length)return 'Has a question';
  if(t.needsApproval)return 'Waiting for you';
  if(t.kind!=='chat')return planningStateLabel(t.state);
  return ['Planning','ChangesRequested'].includes(t.plan?.state)?'Planning':'';
}

/** One sidebar. <page> says what is open: {project, huddleId, at, count, roster, settings, plugin}. */
function createRail(openMenu=()=>{}){
  const root=$('rail-template').content.firstElementChild.cloneNode(true),el=selector=>root.querySelector(selector);
  const label=(title,cls)=>node('span',title,cls),small=(text,cls)=>node('small',text,cls);
  const link=(href,cls,key,title)=>{const a=node('a',null,cls);a.href=href;return append(a,frameIcon(key),label(title,'grow'))};
  const search=el('.search input'),matches=el('.matches');
  root.querySelectorAll('[data-icon]').forEach(n=>n.append(frameIcon(n.dataset.icon)));
  el('.identity').textContent=studioOwner;el('.portrait').textContent=studioOwner.slice(0,1).toUpperCase();
  function searchRooms(){
    const index=frameData.index;if(!index)return;
    const term=search.value.toLowerCase(),projectName=id=>index.projects.find(p=>p.projectId===id)?.name||'Workspace',rows=[];
    for(const t of index.threads){
      if(!(projectName(t.projectId)+' / '+t.name).toLowerCase().includes(term))continue;
      const a=node('a',t.name,'plug');a.href=fragment('project',t.projectId,'huddle',t.huddleId);rows.push(append(a,small(projectName(t.projectId))));
    }
    for(const p of index.projects)if(p.name.toLowerCase().includes(term)){const a=node('a',p.name,'plug');a.href=projectHome(p.projectId);rows.push(a)}
    if(!rows.length){const a=node('a','＋ Create a project','plug');a.href='#new-project';rows.push(a)}
    matches.replaceChildren(...rows);
  }
  search.oninput=search.onfocus=searchRooms;
  search.onkeydown=e=>{if(e.key==='Enter')el('.matches a')?.click()};
  root.addEventListener('focusout',e=>{if(!e.relatedTarget?.closest('.search,.matches'))matches.replaceChildren()});
  root.addEventListener('click',e=>{if(e.target.closest('.matches a')){matches.replaceChildren();search.value=''}});
  function keydown(e){
    if((e.ctrlKey||e.metaKey)&&e.key.toLowerCase()==='k'){e.preventDefault();openMenu();search.focus();search.select()}
    if(e.key==='Escape'){search.blur();matches.replaceChildren()}
  }
  window.addEventListener('keydown',keydown);

  function update(page){
    const index=frameData.index||{projects:[],threads:[],plugins:[]},{project,huddleId}=page;
    el('.navigate').replaceChildren(...[['home','#home','Home'],['terminal','#sessions','Agent terminals']].map(([key,href,title])=>{
      const a=link(href,'plug',key,title);if(page.at===href)a.setAttribute('aria-current','page');return a;
    }));
    const trash=link('#trash','plug','trash','Trash');if(page.at==='#trash')trash.setAttribute('aria-current','page');el('.trash').replaceChildren(trash);
    // The open project's threads, General first.
    const own=project?index.threads.filter(t=>t.projectId===project.projectId&&(t.huddleId===huddleId||!['Stopped','Expired'].includes(t.state))):[];
    own.sort((a,b)=>Number(Boolean(b.isDefault))-Number(Boolean(a.isDefault)));
    const rooms=own.slice(0,12).map(t=>{
      const a=link(fragment('project',t.projectId,'huddle',t.huddleId),'plug thread',t.kind==='chat'?'chat':'flow',t.name);
      if(t.huddleId===huddleId)a.setAttribute('aria-current','page');
      const note=threadNote(t);return append(a,small(note,note==='Waiting for you'||note==='Has a question'?'amber':''));
    });
    // General exists from the first question on. Until then its row opens the page that asks it.
    if(project&&frameData.index&&!own.some(t=>t.isDefault)){
      const a=link(fragment('studio',project.projectId,'general'),'plug thread','chat','General');
      if(!huddleId&&page.at==='')a.setAttribute('aria-current','page');
      rooms.unshift(a);
    }
    // Every project is one click away. The open one shows its threads.
    const shown=index.projects.filter((p,i)=>i<8||p.projectId===project?.projectId),more=index.projects.length-shown.length;
    const projects=shown.flatMap(p=>{
      const here=p.projectId===project?.projectId,open=link(projectHome(p.projectId),here?'project':'plug','folder',p.name);open.title='Open '+p.name;
      if(!here)return [open];
      open.setAttribute('aria-current','true');
      const gear=node('a',null,'gear');gear.href=fragment('project',p.projectId);gear.append(frameIcon('settings'));gear.title='Project settings';gear.setAttribute('aria-label','Settings of '+p.name);
      if(page.at==='settings')gear.setAttribute('aria-current','page');
      return [append(node('div',null,'row'),open,gear),...rooms];
    });
    if(more)projects.push(link('#home','plug','folder',more+' more projects'));
    if(frameData.index&&!index.projects.length)projects.push(link('#new-project','project','folder','Create a project'));
    el('.selection').replaceChildren(...projects);
    el('.agentcaption').hidden=el('.roster').hidden=!page.roster.length||Boolean(page.huddleId);el('.count').textContent=page.roster.length;
    el('.config').hidden=!page.settings;if(page.settings)el('.config').href=page.settings;
    el('.roster').replaceChildren(...page.roster.map(agent=>{
      const row=node(agent.action?'button':'div',null,'agent row');
      if(agent.action){row.type='button';row.onclick=agent.action;row.setAttribute('aria-pressed',String(Boolean(agent.pressed)))}
      if(agent.title)row.title=agent.title;
      return append(row,frameAvatar(agent.id,agent.info),append(label(agent.name,'grow'),small(agent.note)),label('','signal '+(agent.ready?'':'off')));
    }));
    // Plugins that are not set up are offered on a thread's Plugins page only.
    const plugins=[...index.plugins.map(p=>[p.name,p.name,p.configured?'Configured':'Set up',p.configured]),
      ...frameData.links.map(p=>[p.name,p.name==='Slack'?'Slack':'Google Drive',p.connected?'Connected':p.configured?'Connect':'Set up',p.connected])].filter(([,,state])=>state!=='Set up');
    el('.plugincaption').hidden=!plugins.length;
    el('.providers').replaceChildren(...plugins.map(([key,title,state,good])=>{
      const b=node('button',null,'plug');b.type='button';b.onclick=()=>page.plugin(key);
      return append(b,frameIcon(key.toLowerCase()),label(title,'grow'),small(state,good?'good':''));
    }));
  }
  return {root,update,blur(){search.blur();matches.replaceChildren()},dispose:()=>window.removeEventListener('keydown',keydown)};
}

// The sidebar beside every page except the thread page, which has its own.
let frameRail=null,frameShown='',frameFlight=null,frameCatalogAt=0,frameAt=0;
const frameRoute=()=>location.hash.slice(1).split('/').map(decodeURIComponent);
function frameRender(){
  const [area,projectId,part,huddleId]=frameRoute(),index=frameData.index;
  const project=area==='project'?index?.projects.find(p=>p.projectId===projectId):null;
  const at=project?part?'':'settings':['sessions','trash'].includes(area)?'#'+area:area==='home'?'#home':'';
  const team=project?frameData.team[projectId]:null,info=id=>frameData.catalog.find(a=>a.agentId===id);
  const roster=project?(team?.agents||[]).map(a=>({id:a.agentId,info:info(a.agentId)||{agentId:a.agentId,nativeHost:a.host},name:a.displayName||agentName(a.agentId),ready:!teamProblem(a),title:a.detail,
      note:teamStatusLabel(a.status)+(a.place?' · '+info(a.agentId)?.computer:'')})):
    frameData.catalog.filter(a=>!a.metered&&(a.registered||a.canLaunch||a.missing)&&TEAM_HOSTS.includes(teamAgent(a).host)).map(a=>({id:a.agentId,info:a,name:a.displayName,ready:a.canLaunch||a.listening,title:a.missing,
      note:a.missing?'Needs its agy tool':a.computer?'On '+a.computer:a.canLaunch?'Installed':'Registered'}));
  const page={project,huddleId:part==='huddle'?huddleId:null,at,roster,settings:project?fragment('project',projectId):null,
    plugin:()=>{const target=project||index?.projects[0];frameStartTab=target?'Plugins':null;location.hash=target?projectHome(target.projectId):'#new-project'}};
  const signature=JSON.stringify([area,projectId,part,huddleId,at,roster,index?.projects,index?.plugins,frameData.links,index?.threads.map(t=>[t.huddleId,t.name,threadNote(t)])]);
  if(signature===frameShown)return;
  frameShown=signature;frameRail.update(page);
}
function frameMenu(open){$('workspace').classList.toggle('menu',open)}
/** Shows the shared sidebar next to this page, first with what is known and then with fresh content. */
function frameOpen(thread){
  if(!frameRail){
    frameRail=createRail(()=>frameMenu(true));
    const side=node('aside',null,'hu railhost'),shade=node('button',null,'framecover'),bar=node('div',null,'hu framebar row'),menu=node('button');
    side.append(frameRail.root);side.addEventListener('click',e=>{if(e.target.closest('a'))frameMenu(false)});
    shade.type=menu.type='button';shade.setAttribute('aria-label','Close menu');shade.onclick=()=>frameMenu(false);
    menu.setAttribute('aria-label','Workspace menu');menu.append(frameIcon('menu'));menu.onclick=()=>frameMenu(true);append(bar,menu,node('strong','LLM Huddle'));
    $('workspace').insertBefore(side,$('main'));$('workspace').insertBefore(bar,$('main'));$('workspace').append(shade);
  }
  // The thread page brings its own copy of the sidebar and takes this away when it is there.
  if(!thread||!document.getElementById('studio'))document.body.classList.add('framed');
  frameMenu(false);frameRail.blur();
  if(thread)return;
  frameRender();frameRefresh().catch(error=>notice(error.message));
}
const frameTick=()=>Date.now()-frameAt<3000?Promise.resolve():frameRefresh();
function frameRefresh(){
  if(!frameRail||!workspaceOpen||document.getElementById('studio'))return Promise.resolve();
  return frameFlight??=(async()=>{
    const [area,projectId]=frameRoute(),people=!frameData.catalog.length||Date.now()-frameCatalogAt>30000;
    const [index,links,catalog,team]=await Promise.all([api('/studio'),api('/links').catch(()=>null),people?api('/planning-participants'):null,
      area==='project'&&projectId?api('/projects/'+encodeURIComponent(projectId)+'/team').catch(()=>null):null]);
    if(!frameRail)return;
    frameAt=Date.now();
    frameData.index=index;frameData.links=links?.items||frameData.links;
    if(catalog){frameData.catalog=catalog.items;frameCatalogAt=Date.now()}
    if(team)frameData.team[projectId]=team;
    frameRender();
  })().finally(()=>{frameFlight=null});
}
