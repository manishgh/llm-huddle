'use strict';
// The Live tab: one pane per agent, side by side. A pane shows the steps of the agent's turns, or its terminal.
// All text from agents goes through textContent or the terminal renderer.
/** Shows a running terminal in <host> and types into it. <output> events go to show(). */
function terminalScreen(host,session,say){
  const terminal=new Terminal({cols:session.columns,rows:session.rows,scrollback:4000,screenReaderMode:true,fontFamily:'"Cascadia Mono",Consolas,monospace',fontSize:12,theme:{background:'#121216',foreground:'#e3e2ec'},linkHandler:{activate:(_event,text)=>say('Terminal link (not opened automatically): '+text)}});
  terminal.open(host);
  const typing=terminalTyping(session.sessionId,error=>say(error.message)),ended=terminalEnded(session.state),keys=terminal.onData(text=>ended?null:typing(text));
  let timer=null,size=session.columns+'x'+session.rows;
  function fit(){
    const cells=host.querySelector('.xterm-screen')?.getBoundingClientRect();
    if(ended||!cells?.width||!host.clientWidth)return;
    const columns=Math.max(20,Math.min(400,Math.floor((host.clientWidth-26)/(cells.width/terminal.cols)))),rows=Math.max(5,Math.min(200,Math.floor((host.clientHeight-12)/(cells.height/terminal.rows))));
    if(size===columns+'x'+rows)return;
    size=columns+'x'+rows;terminal.resize(columns,rows);
    clearTimeout(timer);timer=setTimeout(()=>api('/sessions/'+encodeURIComponent(session.sessionId)+'/resize',{method:'POST',body:JSON.stringify({columns,rows})}).catch(()=>{}),150);
  }
  const observer=new ResizeObserver(fit);observer.observe(host);
  return {id:session.sessionId,cursor:0,fit,
    show(output){if(output.truncated)terminal.reset();if(output.text)terminal.write(output.text);this.cursor=output.nextCursor},
    focus:()=>terminal.focus(),
    dispose(){clearTimeout(timer);observer.disconnect();keys.dispose();terminal.dispose();host.replaceChildren()}};
}
/** The End button of a terminal. It asks once more before it ends anything. */
function terminalEndButton(name,id,done,say){
  const b=node('button','End','log');b.type='button';b.title='End the terminal of '+name;b.setAttribute('aria-label',b.title);
  b.onclick=async()=>{
    if(!b.dataset.sure){b.dataset.sure='1';b.textContent='End terminal?';setTimeout(()=>{delete b.dataset.sure;b.textContent='End'},4000);return}
    b.disabled=true;
    try{await api('/sessions/'+encodeURIComponent(id())+'/stop',{method:'POST',body:JSON.stringify({requestId:crypto.randomUUID()})});await done()}
    catch(error){say(error.message)}finally{b.disabled=false}
  };
  return b;
}
function tileColumns(root,count){
  const fits=Math.max(1,Math.floor((root.clientWidth||1000)/330));
  root.style.setProperty('--columns',Math.min(fits,count<4?Math.max(count,1):Math.ceil(count/2)));
}
function livePanes(room){
  const root=node('div',null,'tiles'),tiles=new Map(),steps=new Map(),screens=new Map();
  let sessions=[],providers=[],big=null,disposed=false,stopStream=()=>{},watched='',ended=null;
  const button=(text,title,action)=>{const b=node('button',text,'log');b.type='button';b.title=title;b.setAttribute('aria-label',title);b.onclick=action;return b};
  const terminalOf=id=>sessions.find(s=>s.agentId===id&&s.projectId===room.projectId&&!terminalEnded(s.state));
  // Codex starts commands through a shell. Only the command itself is worth reading.
  const command=text=>/^"?[^"]*?(?:powershell|pwsh|bash|zsh|sh|cmd)(?:\.exe)?"?\s+(?:-\w+\s+)*?(?:-Command|-lc|-c|\/c)\s+(['"]?)([\s\S]*)\1$/i.exec(text)?.[2]||text;
  const elapsed=(from,to)=>{const s=Math.max(0,Math.round((to-new Date(from))/1000));return Math.floor(s/60)+':'+String(s%60).padStart(2,'0')};

  function entry(step){
    const line=node('div',null,'did is-'+step.kind+(step.running?' running':''));
    if(step.kind==='run'){const shown=node('code','$ '+command(step.text));shown.title=step.text;line.append(shown);if(step.detail)line.append(node('pre',step.detail))}
    else if(step.kind==='turn')line.append(node('small',step.running?step.text+'…':step.text+' · '+elapsed(step.atUtc,new Date(step.endedAtUtc))));
    else{
      const label={edit:'Edits ',search:'Searches ',tool:'Uses '}[step.kind];
      line.append(node('p',(label||'')+step.text));if(step.detail)line.append(node('pre',step.detail));
    }
    return line;
  }
  function feed(tile){
    const mine=[...steps.values()].filter(s=>s.agentId===tile.id);
    // The line that opened a turn becomes the line that closes it, so it belongs below the turn's steps.
    const turnOf=s=>s.id.split(':')[0],rows=[];
    for(const turn of new Set(mine.map(turnOf))){const all=mine.filter(s=>turnOf(s)===turn);rows.push(...all.filter(s=>s.id!==turn),...all.filter(s=>s.id===turn))}
    if(rows.length)tile.feed.replaceChildren(...rows.map(entry));
    else{
      const last=room.lastMessage(tile.id);
      tile.feed.replaceChildren(...(last?[node('p',last,'did is-say')]:[]),node('small',last?'Last message. The steps of its next turn appear here.':'The steps of its turns appear here while it works.'));
    }
    if(tile.follow)tile.feed.scrollTop=tile.feed.scrollHeight;
  }
  function head(tile){
    const agent=room.agents().find(a=>a.id===tile.id),terminal=terminalOf(tile.id);
    const turn=[...steps.values()].findLast(s=>s.agentId===tile.id&&!s.id.includes(':')&&s.running);
    tile.root.classList.toggle('busy',Boolean(turn));
    tile.status.textContent=turn?turn.text+' · '+elapsed(turn.atUtc,Date.now()):agent?.status||'';
    const showing=tile.view==='terminal'&&terminal;
    tile.open.hidden=Boolean(terminal)||room.closed()||!(agent?.computer||providers.some(p=>p.providerId===agent?.host&&p.available));
    tile.swap.hidden=!terminal;tile.swap.textContent=showing?'Show steps':'Show terminal';
    tile.end.hidden=!showing;
    tile.grow.textContent=big===tile.id?'Show all':'Enlarge';tile.grow.hidden=tiles.size<2;
    tile.feed.hidden=Boolean(showing);tile.host.hidden=!showing;
    if(showing)attach(tile,terminal);else detach(tile);
  }
  function attach(tile,session){
    if(tile.screen?.id===session.sessionId)return;
    detach(tile);
    if(typeof Terminal!=='function'){tile.host.replaceChildren(node('p','The terminal renderer could not be loaded. Refresh this page.'));return}
    tile.screen=terminalScreen(tile.host,session,text=>room.say(text));
    screens.set(session.sessionId,tile.screen);tile.screen.fit();watch();
  }
  function detach(tile){if(!tile.screen)return;screens.delete(tile.screen.id);tile.screen.dispose();tile.screen=null;watch()}
  // Terminals that are shown decide what the connection carries.
  function watch(){
    const now=[...screens.keys()].sort().join();
    if(disposed||watched===now)return;
    watched=now;stopStream();
    stopStream=openLive(()=>'/live?projectId='+encodeURIComponent(room.projectId)+'&huddleId='+encodeURIComponent(room.huddleId)+'&terminals='+[...screens].map(([id,s])=>id+':'+s.cursor).join(','),line=>{
      if(line.type==='start'){steps.clear();tiles.forEach(t=>{feed(t);head(t)})}
      else if(line.type==='terminal'){screens.get(line.sessionId)?.show(line);if(terminalEnded(line.state))load()}
      else if(line.type==='activity'){
        const step=line.entry,key=step.agentId+' '+step.id,before=steps.get(key);steps.set(key,step);
        const tile=tiles.get(step.agentId);if(tile){feed(tile);if(!step.id.includes(':'))head(tile)}
        // The finished answer is now in the thread.
        if(before?.running&&!step.running&&!step.id.includes(':')){clearTimeout(ended);ended=setTimeout(room.refresh,200)}
      }
    },()=>room.say('This server has no live view.'));
  }
  async function load(){
    try{
      const [list,known]=await Promise.all([api('/sessions?limit=100'),providers.length?null:api('/sessions/providers')]);
      if(disposed)return;
      sessions=list.items;providers=known?.items||providers;tiles.forEach(head);
    }catch(error){if(!disposed)room.say(error.message)}
  }
  function tile(agent){
    const t={id:agent.id,view:'terminal',follow:true,screen:null,root:node('section',null,'tile'),status:node('small'),feed:node('div',null,'feed'),host:node('div',null,'screen')};
    t.root.setAttribute('aria-label',agent.name);t.feed.tabIndex=0;t.host.setAttribute('aria-label',agent.name+' terminal');
    t.open=button('Open terminal','Open a terminal for '+agent.name+' in the project folder',async()=>{
      t.open.disabled=true;
      try{
        const session=await api('/sessions',{method:'POST',body:JSON.stringify({providerId:agent.host,name:(agent.name+' · '+room.title()).slice(0,100),agentId:agent.id,projectId:room.projectId,requestId:crypto.randomUUID(),columns:100,rows:30})});
        if(disposed)return;
        sessions=[session,...sessions];t.view='terminal';head(t);t.screen?.focus();
      }catch(error){room.say(error.message)}finally{t.open.disabled=false}
    });
    t.swap=button('','Switch between the steps and the terminal of '+agent.name,()=>{t.view=t.view==='terminal'?'steps':'terminal';head(t);feed(t);t.screen?.focus()});
    t.end=terminalEndButton(agent.name,()=>t.screen.id,load,text=>room.say(text));
    t.grow=button('Enlarge','Show only '+agent.name+', or all agents again',()=>{big=big===t.id?null:t.id;arrange()});
    t.feed.onscroll=()=>{t.follow=t.feed.scrollHeight-t.feed.scrollTop-t.feed.clientHeight<40};
    append(t.root,append(node('div',null,'row tilehead'),agent.avatar(),append(node('div',null,'grow'),node('strong',agent.name),t.status),t.open,t.swap,t.end,t.grow),t.feed,t.host);
    return t;
  }
  function arrange(){
    if(big&&!tiles.has(big))big=null;
    tileColumns(root,big?1:tiles.size);
    tiles.forEach(t=>{t.root.hidden=Boolean(big)&&big!==t.id;head(t)});
  }
  function update(){
    const agents=room.agents(),ids=agents.map(a=>a.id);
    let changed=false;
    for(const [id,t] of tiles)if(!ids.includes(id)){detach(t);t.root.remove();tiles.delete(id);changed=true}
    for(const agent of agents)if(!tiles.has(agent.id)){const t=tile(agent);tiles.set(agent.id,t);root.append(t.root);changed=true}
    tiles.forEach(t=>{if(![...steps.values()].some(s=>s.agentId===t.id))feed(t);head(t)});
    if(changed)arrange();
  }
  const width=new ResizeObserver(arrange);width.observe(root);
  const clock=setInterval(()=>tiles.forEach(t=>{if(t.root.classList.contains('busy'))head(t)}),1000),list=setInterval(load,10000);
  watched=null;update();watch();load();
  return {root,key:room.huddleId,update,dispose(){disposed=true;clearInterval(clock);clearInterval(list);clearTimeout(ended);width.disconnect();stopStream();tiles.forEach(t=>t.screen?.dispose())}};
}
