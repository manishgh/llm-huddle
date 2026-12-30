'use strict';
// What all agents of a project share: the brief, their roles, and linked projects. Shown beside a thread and in the project settings.
const PROJECT_ROLES={manager:'Project manager',reviewer:'Reviewer',builder:'Builder'};
/** The three ways to give roles. <agents> is a list of {id,name}. */
function roleFields(agents,roles={mode:'none',roles:{}}){
  const mode=hu.select([['none','No fixed roles'],['agents','Let the agents decide'],['chosen','I choose']]),rows=hu.box('rolerows');
  mode.value=roles.mode;const picked={...roles.roles};
  function show(list=agents){
    agents=list;
    rows.replaceChildren(...agents.map(a=>{
      const select=hu.select([['','No fixed role'],...Object.entries(PROJECT_ROLES)]);select.value=picked[a.id]||'';
      select.onchange=()=>{if(select.value)picked[a.id]=select.value;else delete picked[a.id]};
      return hu.field(a.name,select);
    }));
    rows.hidden=mode.value!=='chosen';
  }
  // The usual pair: one leads and the other checks.
  mode.onchange=()=>{if(mode.value==='chosen'&&!Object.keys(picked).length&&agents.length>1){picked[agents[0].id]='manager';picked[agents[1].id]='reviewer'}show()};
  show();
  return {element:hu.box('roles',hu.field('Roles',mode),rows),show,
    value:()=>({mode:mode.value,roles:mode.value==='chosen'?Object.fromEntries(agents.filter(a=>picked[a.id]).map(a=>[a.id,picked[a.id]])):{}})};
}
function projectContextPanel(agents){
  const root=hu.box('info context'),status=hu.text('','amber');root.hidden=true;
  let project='',data=null,shown='',editing='';
  const path=()=>'/projects/'+encodeURIComponent(project);
  async function send(method,url,body){
    status.textContent='';
    try{data=await api(path()+url,{method,...(body?{body:JSON.stringify(body)}:{})});editing='';shown='';draw();return true}
    catch(error){status.textContent=error.message;return false}
  }
  const cancel=()=>hu.button('Cancel',()=>{editing='';shown='';status.textContent='';draw()});
  function editBrief(){
    editing='brief';const text=node('textarea'),count=hu.text(''),version=data.brief?.version||0;
    text.rows=10;text.value=data.brief?.text||'';text.placeholder='The goal, decisions and constraints that every agent must know.';text.setAttribute('aria-label','Project brief');
    text.oninput=()=>{const words=text.value.trim()?text.value.trim().split(/\s+/).length:0;count.textContent=words+' of '+data.maxWords+' words'};text.oninput();
    root.replaceChildren(hu.head('Project brief'),text,count,status,hu.box('row',hu.button('Save',()=>send('PUT','/brief',{text:text.value,expectedVersion:version}),'primary'),cancel()));text.focus();
  }
  function versions(){
    editing='versions';
    root.replaceChildren(hu.head('Earlier versions'),...data.history.map((b,i)=>hu.box('version',hu.text('Version '+b.version+' · '+(b.author==='owner'?'You':agentName(b.author))+' · '+date(b.at)),node('p',b.text||'(empty)'),
      i?hu.button('Use this version',()=>send('PUT','/brief',{text:b.text,expectedVersion:data.brief.version})):null)),status,hu.box('row',cancel()));
  }
  function editRoles(){
    editing='roles';const fields=roleFields(agents(),data.roles);
    root.replaceChildren(hu.head('Roles'),fields.element,status,hu.box('row',hu.button('Save',()=>send('PUT','/roles',fields.value()),'primary'),cancel()));
  }
  function addLink(){
    const others=(frameData.index?.projects||[]).filter(p=>p.projectId!==project&&!data.links.some(l=>l.projectId===p.projectId));
    if(!others.length){status.textContent='There is no other project to link.';return}
    editing='link';const select=hu.select(others.map(p=>[p.projectId,p.name]));
    root.replaceChildren(hu.head('Link a project'),hu.text('Agents that are in both projects can read both briefs. Nothing else is shared.'),hu.field('Project',select),status,
      hu.box('row',hu.button('Link',()=>send('PUT','/links/'+encodeURIComponent(select.value)),'primary'),cancel()));
  }
  function draw(){
    if(!data||editing)return;
    const known=JSON.stringify([data,agents()]);if(known===shown)return;shown=known;root.hidden=false;
    const name=id=>agents().find(a=>a.id===id)?.name||agentName(id),parts=[hu.head('Project brief',hu.button(data.brief?.text?'Edit':'Write',editBrief))];
    const text=node('p',data.brief?.text||'Nothing yet. Every agent of this project reads what you write here.','brieftext');parts.push(text);
    if(data.brief)parts.push(hu.box('row',hu.text('Version '+data.brief.version+' · '+data.words+' of '+data.maxWords+' words','grow'),data.history.length>1?hu.button('Earlier versions',versions,'link'):null));
    for(const p of data.proposals)parts.push(hu.box('ask',hu.text(name(p.agentId)+' suggests'),node('p',p.text),
      hu.box('row',hu.button('Keep',()=>send('POST','/brief/proposals/'+encodeURIComponent(p.id),{keep:true}),'primary'),hu.button('Dismiss',()=>send('POST','/brief/proposals/'+encodeURIComponent(p.id),{keep:false})))));
    const roles=data.roles.mode==='none'?'No fixed roles':data.roles.mode==='agents'?'The agents decide':Object.entries(data.roles.roles).map(([id,role])=>name(id)+': '+PROJECT_ROLES[role]).join(', ');
    parts.push(hu.box('row contextline',node('strong','Roles'),hu.text(roles,'grow'),hu.button('Change',editRoles,'link')));
    for(const [agent,folder] of Object.entries(data.folders))parts.push(hu.box('row contextline',node('strong',name(agent)),hu.text(folder,'grow folder')));
    for(const l of data.links)parts.push(hu.box('row contextline',node('strong','Linked'),hu.text(l.name,'grow'),hu.button('Unlink',()=>send('DELETE','/links/'+encodeURIComponent(l.projectId)),'link')));
    if(data.searchesThreads)parts.push(hu.box('row contextline',node('strong','Earlier threads'),hu.text('Searched on this computer','grow')));
    parts.push(hu.box('row',hu.button('+ Link a project',addLink,'link')),status);
    root.replaceChildren(...parts);
  }
  return {root,draw,add:text=>send('POST','/brief/notes',{text}),
    async load(id){
      if(id!==project){project=id;data=null;shown=editing='';root.hidden=true}
      const next=await api(path()+'/context').catch(()=>null);
      if(next?.roles&&id===project&&!editing){data=next;draw()}
    }};
}
