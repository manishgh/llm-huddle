'use strict';
// Plans inside a chat thread: the switch that says who approves them, and the card of each plan in the conversation.
// All text from agents goes through textContent.

const gitNote=folder=>'Codex edits files only in a Git repository, and '+folder+' is not one. Run “git init” there first.';

/** "Asks before work" or "Works automatically", for the whole project. The button opens a small panel with the choice.
 *  <open> keeps the panel open, as the project settings do. */
function workModeControl({open=false,changed=()=>{}}={}){
  const root=node('div',null,'workmode'+(open?' stays':'')),face=node('button',null,'mode'),panel=node('form',null,'modepanel'),small=(text,cls)=>node('small',text,cls);
  const name='approval-'+crypto.randomUUID(),lines=node('div'),folder=small(''),git=small('','amber'),effect=small('','amber'),status=small('','amber'),save=node('button','Save','primary');
  let project='',mode=null,dirty=false,requestId=crypto.randomUUID();
  const choice=(type,value,title,note)=>{
    const input=node('input');input.type=type;input.value=value;if(type==='radio')input.name=name;
    input.onchange=()=>{dirty=true;requestId=crypto.randomUUID();status.textContent='';explain()};
    const text=append(node('span',null,'grow'),node('strong',title),note);
    lines.append(append(node('label',null,'option'),input,text));return input;
  };
  const ask=choice('radio','ask','Ask me first',small('Every plan waits until you approve it.')),
    auto=choice('radio','auto','Approve automatically',small('Work starts as soon as all agents agree on the plan.')),
    edits=choice('checkbox','edits','Agents may edit files',folder);
  face.type='button';face.setAttribute('aria-expanded',String(open));face.title='Who approves plans in this project';save.type='submit';status.setAttribute('role','status');
  append(root,face,append(panel,!open&&node('strong','Work in this project'),lines,git,effect,status,save));face.hidden=open;panel.hidden=!open;root.hidden=true;
  function explain(){
    git.textContent=edits.checked&&mode?.needsGit?gitNote(mode.needsGit):'';
    effect.textContent=auto.checked?(edits.checked?'Agents will change files here without asking you first. ':'')+'This applies to plans made from now on.':
      mode?.approval==='auto'?'Automatic work that has not finished stops and waits for you.':'';
    save.disabled=!dirty;
  }
  function draw(){
    root.hidden=!mode;if(!mode)return;
    face.className='mode '+mode.approval;
    face.replaceChildren(node('span','','signal'),node('span',(mode.approval==='auto'?'Approves automatically':'Asks before work')+' · '+(mode.allowEdits?'Can edit files':'Read only')),node('span','▾'));
    if(!dirty){ask.checked=mode.approval!=='auto';auto.checked=!ask.checked;edits.checked=mode.allowEdits}
    folder.textContent=mode.folder?'In '+mode.folder:'In the project folder';explain();
  }
  function show(on){if(open)return;panel.hidden=!on;face.setAttribute('aria-expanded',String(on));if(!on){dirty=false;status.textContent='';draw()}}
  face.onclick=()=>show(panel.hidden);
  const away=e=>{if(!panel.hidden&&!root.contains(e.target))show(false)},key=e=>{if(e.key==='Escape')show(false)};
  if(!open){document.addEventListener('pointerdown',away);root.onkeydown=key}
  panel.onsubmit=async e=>{
    e.preventDefault();const asked=project;save.disabled=true;status.textContent='';
    try{
      const next=await api('/projects/'+encodeURIComponent(asked)+'/work-mode',{method:'PUT',body:JSON.stringify({approval:auto.checked?'auto':'ask',allowEdits:edits.checked,requestId})});
      if(asked!==project)return;
      mode=next;dirty=false;requestId=crypto.randomUUID();draw();show(false);if(open)status.textContent='Saved.';changed();
    }catch(error){if(asked===project){status.textContent=error.message;save.disabled=false}}
  };
  return {root,get mode(){return mode},
    async load(id){
      if(project!==id){project=id||'';mode=null;dirty=false;show(false);draw()}
      if(!id)return;
      const next=await api('/projects/'+encodeURIComponent(id)+'/work-mode').catch(()=>null);
      if(project===id&&next){mode=next;draw()}
    },
    dispose(){document.removeEventListener('pointerdown',away)}};
}

/** The cards of the plans in one thread. A card keeps its element, so a half-written answer survives a refresh. */
function planCards(room){
  const cards=new Map(),small=(text,cls)=>node('small',text,cls),row=(...children)=>append(node('div',null,'row'),...children);
  const button=(title,action,cls='log')=>{const b=node('button',title,cls);b.type='button';b.onclick=action;return b};
  const waiting=['Planning','ChangesRequested'];
  const workLabel=w=>!w?'Waiting to start':w.status==='completed'&&w.started?'Done':w.status==='dispatching'?'Working…':['failed','uncertain'].includes(w.status)?'Stopped with a problem':w.status.startsWith('waiting')?'Waiting for its tool':'Starting';
  /** One short state for the whole plan: [text, whether it is good news]. */
  function state(plan){
    const h=plan.huddle;
    if(waiting.includes(h.state))return h.allAccepted?['Waiting for your approval',false]:[h.state==='ChangesRequested'?'Agents are changing the plan':'Agents are planning',false];
    if(h.state!=='Approved')return [h.state==='Expired'?'Expired without an approval':'Dropped',false];
    const labels=h.participants.map(p=>workLabel(plan.work.find(w=>w.agentId===p.agentId)));
    return labels.every(l=>l==='Done')?['Done',true]:labels.includes('Stopped with a problem')?['Needs a look',false]:['Working',true];
  }
  function create(id){
    const card={root:node('div',null,'info plancard'),body:node('div'),talk:node('details'),status:small('','amber'),change:node('div'),note:node('textarea'),edits:node('input'),picked:null,busy:false};
    card.root.id='plan-'+id;card.edits.type='checkbox';card.edits.onchange=()=>{card.picked=card.edits.checked};
    card.note.maxLength=8000;card.note.rows=3;card.note.placeholder='What should be different?';card.note.setAttribute('aria-label','What should be different?');
    card.change.hidden=true;card.status.setAttribute('role','status');
    const run=async action=>{
      if(card.busy)return;card.busy=true;card.status.textContent='';card.root.classList.add('busy');
      try{await action();card.change.hidden=true;card.note.value='';room.refresh()}
      catch(error){card.status.textContent=error.message}
      finally{card.busy=false;card.root.classList.remove('busy')}
    };
    const decide=(decision,reason=null)=>run(()=>room.post(room.path(id)+'/decision',{decision,expectedRevision:card.plan.huddle.revision,reason,requestId:crypto.randomUUID()}));
    card.approve=()=>run(()=>room.post(room.chatPath()+'/plans/'+encodeURIComponent(id)+'/approve',{expectedRevision:card.plan.huddle.revision,allowEdits:card.edits.checked,requestId:crypto.randomUUID()}));
    card.stop=()=>decide('Stop');
    append(card.change,card.note,row(button('Send to the agents',()=>{if(card.note.value.trim())decide('RequestChanges',card.note.value.trim());else card.note.focus()},'primary'),button('Cancel',()=>{card.change.hidden=true})));
    append(card.root,card.body,card.change,card.status,card.talk);
    cards.set(id,card);return card;
  }
  function draw(plan,event){
    const h=plan.huddle,card=cards.get(h.huddleId)||create(h.huddleId),[title,good]=state(plan),closed=!['Planning','ChangesRequested','Approved'].includes(h.state);
    card.plan=plan;
    const by=event.actorKind==='Agent'?room.name(event.actorId)+' suggested this plan':'You asked for this plan';
    const parts=h.participants.map(p=>{
      const work=plan.work.find(w=>w.agentId===p.agentId),problem=h.state==='Approved'&&work&&(['failed','uncertain'].includes(work.status)||work.status.startsWith('waiting'))?work.detail:'';
      const note=closed?'':h.state==='Approved'?workLabel(work):p.acceptedRevision===h.revision?'Agrees':plan.notConnected.includes(p.agentId)?'Not connected':p.role?'Has proposed its part':'Is thinking';
      return append(node('div',null,'part'),room.avatar(p.agentId),append(node('div',null,'grow'),row(node('strong',room.name(p.agentId)+(p.role?' · '+p.role:''),'grow'),small(note,note==='Done'||note==='Agrees'?'good':'')),
        p.contribution&&node('p',p.contribution),problem&&small(problem,'amber')));
    });
    const actions=[],folder=plan.work.find(w=>w.workspacePath)?.workspacePath;
    if(waiting.includes(h.state)){
      if(h.allAccepted){
        if(card.picked===null)card.edits.checked=plan.work.some(w=>w.allowWorkspaceEdits);
        actions.push(append(node('label',null,'row'),card.edits,append(node('span',null,'grow'),node('span','Agents may edit files'+(folder?' in '+folder:'')),small('Without this they can only read.'),plan.needsGit&&small(gitNote(plan.needsGit),'amber'))),
          row(button('Approve',card.approve,'primary'),button('Request changes',()=>{card.change.hidden=false;card.note.focus()}),button('Drop plan',card.stop)));
        if(room.automatic(h)&&!h.requiresFreshApproval&&!h.requireManualApproval)actions.unshift(small('Your approval setting starts this work by itself. You can also approve it here.'));
      }else actions.push(small(h.ownerFeedback&&h.state==='ChangesRequested'?'You asked: '+h.ownerFeedback:'The agents agree on who does what. Nothing changes in your files until the plan is approved.'),row(button('Drop plan',card.stop)));
    }else if(h.state==='Approved'&&title!=='Done')actions.push(row(button('Stop work',card.stop)));
    if(title==='Needs a look')actions.unshift(small('To try again, stop this plan and make a new one.','amber'));
    for(const q of room.questions(h.huddleId))actions.unshift(small(room.name(q.actorId)+' asks: '+q.message+' Answer in “Needs you”.','amber'));
    card.body.replaceChildren(row(room.icon('flow'),node('strong','Plan','grow'),node('span',title,'pill '+(good?'approved':''))),node('p',h.goal),small(by),...parts,...actions);
    const said=plan.events.filter(e=>e.message);
    card.talk.hidden=!said.length;
    const shown=card.talk.children[0]||append(card.talk,node('summary'),node('div')).children[0];
    shown.textContent='How the agents got there ('+said.length+')';
    card.talk.children[1].replaceChildren(...said.map(e=>node('p',(e.actorKind==='Owner'?'You':e.actorKind==='System'?'Huddle':room.name(e.actorId))+': '+e.message)),
      Object.assign(node('a','All details of this plan →','link'),{href:room.link(h.huddleId)}));
    return card.root;
  }
  return {draw,state,clear:()=>cards.clear(),show(id){cards.get(id)?.root.scrollIntoView({block:'center'})}};
}
