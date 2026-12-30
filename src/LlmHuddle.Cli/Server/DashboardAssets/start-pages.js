'use strict';
// Two more ways to start: pair chats that already exist, and connect two related repositories. Both use the same request as a new project.
const START_AGENTS=[['codex','Codex'],['claude','Claude'],['gemini','Gemini']];
const startAgentName=host=>START_AGENTS.find(a=>a[0]===host)?.[1]||host;
/** What every way to start asks: roles, approval and edits. */
function startOptions(){
  const key='huddle-approval',saved=(()=>{try{return localStorage.getItem(key)}catch{return null}})();
  const approval=hu.select([['auto','Start automatically when the agents agree'],['ask','Ask me before every plan starts']]),edits=node('input'),roles=roleFields([]);
  approval.value=saved==='ask'?'ask':'auto';edits.type='checkbox';edits.checked=true;
  return {roles,element:hu.box('startoptions',hu.field('When the agents have a plan',approval),append(node('label',undefined,'remember'),edits,node('span','Agents can edit files for approved plans')),roles.element),
    value(){try{localStorage.setItem(key,approval.value)}catch{}return {approval:approval.value,allowEdits:edits.checked,roles:roles.value()}}};
}
async function sendStart(request,status,version,wait){
  status.textContent=wait;
  const started=await api('/start-project',{method:'POST',body:JSON.stringify(request)});
  await workspaceRefreshProjects(true).catch(()=>{});
  if(version!==routeVersion)return;
  const target=started.threadId?fragment('project',started.projectId,'huddle',started.threadId):fragment('project',started.projectId);
  if(!started.problems.length){location.hash=target;return true}
  status.replaceChildren(node('span','Project created. '+started.problems.join(' ')+' '),hu.link('Open project',target,'link'));return true;
}
function startForm(submitTitle,run){
  const form=node('form',undefined,'hu startform'),status=node('p',undefined,'help'),submit=node('button',submitTitle,'primary');
  submit.type='submit';status.setAttribute('role','status');let id=crypto.randomUUID(),sent='';
  form.onsubmit=async event=>{
    event.preventDefault();if(submit.disabled)return;
    submit.disabled=true;let done=false;
    try{
      const request=run();
      // Trying the same request again continues it. A changed one is new.
      const now=JSON.stringify(request);if(sent&&now!==sent)id=crypto.randomUUID();sent=now;
      done=await sendStart({...request,requestId:id},status,routeVersion,'Setting up the project. This can take a minute.');
    }catch(error){status.textContent=error.message}
    submit.disabled=Boolean(done);
  };
  return {form,status,submit};
}

/** One project on each side, and one Huddle thread for each pair of chats. */
async function pairChatsPage(version){
  append(view,heading('Start','Pair chats you already have. Each pair becomes one thread where both agents talk.'),startWays('#pair-chats'));
  const found=await api('/existing-sessions');if(version!==routeVersion)return;
  const groups=new Map();
  for(const s of (found.items||[]).filter(s=>!s.problem&&START_AGENTS.some(a=>a[0]===s.host))){const key=s.host+'|'+s.folder.toLowerCase();if(!groups.has(key))groups.set(key,{host:s.host,folder:s.folder,chats:[]});groups.get(key).chats.push(s)}
  const all=[...groups.values()];
  const several=append(node('p',undefined,'help'),node('span','Do you want several chats in one thread instead? '),hu.link('Link them together','#link-sessions','link'));
  if(new Set(all.map(g=>g.host)).size<2){append(view,node('p','Pairing needs chats of two different agents on this computer, such as one of Codex and one of Claude.','help'),several);return}
  const folderName=f=>f.replace(/[\\/]+$/,'').split(/[\\/]/).pop();
  const left=hu.select(all.map((g,i)=>[String(i),startAgentName(g.host)+' · '+folderName(g.folder)+' ('+g.chats.length+')'])),right=node('select'),pairs=hu.box('pairs'),add=hu.button('+ Add a pair',()=>addPair(),'link'),name=hu.input('e.g. Shop and app'),options=startOptions(),message=node('textarea');
  message.rows=3;message.maxLength=8000;message.placeholder='Optional. What should they do first, in the first thread?';
  const side=select=>all[Number(select.value)],rows=[];let ownName=false;name.oninput=()=>{ownName=true};
  function fillRight(){
    const options=all.map((g,i)=>[g,i]).filter(([g])=>g.host!==side(left).host),same=options.find(([g])=>g.folder.toLowerCase()===side(left).folder.toLowerCase());
    right.replaceChildren(...options.map(([g,i])=>{const o=node('option',startAgentName(g.host)+' · '+folderName(g.folder)+' ('+g.chats.length+')');o.value=String(i);return o}));right.value=String((same||options[0])[1]);
  }
  const chatSelect=(group,index)=>{const select=hu.select([...group.chats.map(c=>[c.sessionId,c.title]),['','Start a new chat']]);select.value=group.chats[index]?.sessionId||'';return select};
  function addPair(){
    if(rows.length>=20)return;
    const a=chatSelect(side(left),rows.length),b=chatSelect(side(right),rows.length),row=hu.box('pair');
    a.setAttribute('aria-label',startAgentName(side(left).host)+' chat');b.setAttribute('aria-label',startAgentName(side(right).host)+' chat');
    const entry={a,b};rows.push(entry);
    append(row,a,node('span','↔','pairmark'),b,hu.button('Remove',()=>{rows.splice(rows.indexOf(entry),1);row.remove()},'link'));pairs.append(row);
  }
  function restart(){
    rows.length=0;pairs.replaceChildren();addPair();
    options.roles.show([left,right].map(s=>({id:side(s).host,name:startAgentName(side(s).host)})));
    if(!ownName)name.value=[...new Set([left,right].map(s=>folderName(side(s).folder)))].join(' and ');
  }
  left.onchange=()=>{fillRight();restart()};right.onchange=restart;fillRight();restart();
  const {form,status,submit}=startForm('Pair and open',()=>{
    const a=side(left),b=side(right),threads=rows.map(r=>({title:(r.a.value?r.a:r.b).selectedOptions?.[0]?.textContent||'Paired chats',chats:Object.fromEntries([[a.host,r.a.value],[b.host,r.b.value]].filter(x=>x[1]))}));
    if(!threads.length)throw new Error('Add at least one pair.');
    if(threads.some(t=>!Object.keys(t.chats).length))throw new Error('Choose at least one existing chat in each pair.');
    const used=threads.flatMap(t=>Object.values(t.chats));if(new Set(used).size!==used.length)throw new Error('A chat can be in one pair only.');
    if(!name.value.trim())throw new Error('Enter a project name.');
    return {name:name.value.trim(),workspacePath:a.folder,createFolder:false,agents:[{host:a.host,folder:a.folder},{host:b.host,folder:b.folder}],threads,message:message.value.trim()||null,...options.value()};
  });
  append(form,hu.box('sides',hu.field('First project',left),hu.field('Second project',right)),append(node('fieldset'),node('legend','Pairs'),pairs,add),
    hu.field('First message',message),hu.field('Project name',name),options.element,node('p','Each agent continues from a copy, so your original chats stay as they are. Agents share the project brief and what they write in the thread, not their old conversations.','help'),status,submit);
  append(view,form,several);
}

/** Two repositories that belong together, with one agent in each. */
async function relatedProjectsPage(version){
  append(view,heading('Start','Connect two related repositories. One agent works in each, and they talk in one thread.'),startWays('#related-projects'));
  const hosts=await api('/native-project-hosts');if(version!==routeVersion)return;
  const usable=START_AGENTS.filter(([host])=>hosts.items.some(h=>h.host===host&&h.available)||host==='gemini'&&hosts.items.some(h=>h.host==='antigravity'&&h.available));
  if(usable.length<2){view.append(node('p','This needs two installed agents, such as Codex and Claude.','help'));return}
  const options=startOptions(),name=hu.input('e.g. Shop'),place=hu.input('Folder for the copy',4096),message=node('textarea'),isAddress=v=>/^(https|ssh):\/\//i.test(v)||/^[\w.-]{2,}@[\w.-]+:\S+$/.test(v);let ownName=false;
  message.rows=4;message.maxLength=8000;message.placeholder='e.g. Add delivery times to the shop API and show them in the app.';place.value=projectsFolder;
  const base=v=>v.trim().replace(/[\\/]+$/,'').split(/[\\/:]/).pop().replace(/\.git$/i,'');
  const placeField=hu.field('Put the Git copy in',place);
  const sides=['First repository','Second repository'].map((title,i)=>{
    const source=hu.input('C:\\projects\\shop or https://github.com/you/shop',4096),agent=hu.select(usable),{browse,browser}=projectDirectoryBrowser(source,'/local-directories',changed);
    agent.value=usable[i][0];source.oninput=changed;
    return {source,agent,element:append(node('fieldset'),node('legend',title),hu.field('Folder or Git address',source),browse,browser,hu.field('Agent',agent))};
  });
  function changed(){
    placeField.hidden=!sides.some(s=>isAddress(s.source.value.trim()));
    if(!ownName)name.value=sides.map(s=>base(s.source.value)).filter(Boolean).join(' and ');
  }
  function agents(){options.roles.show(sides.map(s=>({id:s.agent.value,name:startAgentName(s.agent.value)})))}
  sides.forEach((s,i)=>{s.agent.onchange=()=>{const other=sides[1-i];if(other.agent.value===s.agent.value)other.agent.value=usable.find(a=>a[0]!==s.agent.value)[0];agents()}});
  name.oninput=()=>{ownName=true};changed();agents();
  const {form,status,submit}=startForm('Connect and start',()=>{
    if(sides.some(s=>!s.source.value.trim()))throw new Error('Enter a folder or a Git address for both repositories.');
    if(!name.value.trim())throw new Error('Enter a project name.');
    return {name:name.value.trim(),workspacePath:place.value.trim()||null,createFolder:false,message:message.value.trim()||null,
      agents:sides.map(s=>({host:s.agent.value==='gemini'&&!hosts.items.some(h=>h.host==='gemini'&&h.available)?'antigravity':s.agent.value,folder:s.source.value.trim()})),...options.value()};
  });
  append(form,hu.box('sides',...sides.map(s=>s.element)),placeField,hu.field('What do you want to do?',message),hu.field('Project name',name),options.element,status,submit);
  view.append(form);
}
