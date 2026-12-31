'use strict';
let managedPaneCleanup=()=>{};
const terminalEnded=state=>['Exited','Stopped','Failed','Interrupted'].includes(state);
// Keeps one connection open and hands every line to onLine. It connects again with fresh cursors when the server or terminal process restarts.
// path() returns null when nothing is left to watch. unsupported() runs once if this server has no live connection.
function openLive(path,onLine,unsupported=()=>{}){
 const control=new AbortController();let timer=null,worked=false;
 async function connect(){
  const target=path();if(!target||control.signal.aborted)return;
  let delay=2000;
  try{
   const response=await fetch('/api/operator'+target,{headers:desktopHeaders,cache:'no-store',credentials:'same-origin',signal:control.signal});
   if(response.status===401){showSignedOut();return}
   if(!response.ok||!response.body?.getReader){if(!worked){unsupported();return}throw new Error('Live output is not available.')}
   const reader=response.body.getReader(),decoder=new TextDecoder();let rest='';worked=true;
   while(true){
    const part=await reader.read();if(part.done)break;
    const lines=(rest+decoder.decode(part.value,{stream:true})).split('\n');rest=lines.pop();
    for(const line of lines)if(line&&!control.signal.aborted)onLine(JSON.parse(line));
    delay=300;
   }
  }catch{}
  if(!control.signal.aborted)timer=setTimeout(connect,delay);
 }
 connect();
 return()=>{clearTimeout(timer);control.abort()};
}
// Sends what is typed in order. Keys pressed while a request is on its way go out together with the next one.
function terminalTyping(sessionId,failed){
 let waiting='',sending=false;
 async function flush(){
  if(sending)return;sending=true;
  try{while(waiting){const input=waiting.slice(0,65536);waiting=waiting.slice(input.length);await api('/sessions/'+encodeURIComponent(sessionId)+'/input',{method:'POST',body:JSON.stringify({input,requestId:crypto.randomUUID()})})}}
  catch(error){waiting='';failed(error)}finally{sending=false}
 }
 return text=>{waiting+=text;return flush()};
}
async function managedSessionsPage(version,sessionId,compareId){
 managedPaneCleanup();managedPaneCleanup=()=>{};
 const [listing,providers]=await Promise.all([api('/sessions?limit=100'),api('/sessions/providers')]);if(version!==routeVersion)return;
 append(view,heading('Agent terminals','Open live interactive terminal tabs in your browser for Claude Code, OpenAI Codex, or Gemini CLI. (Optional — normal Huddle threads coordinate automatically over MCP without opening a terminal here.)'));
 if(!sessionId){
  const launch=node('section',undefined,'card'),form=node('form'),grid=node('div',undefined,'form-grid'),providerLabel=node('label','AI CLI tool'),provider=node('select'),nameLabel=node('label','Session name'),name=node('input');
  append(launch,node('h3','Open a live agent terminal'),node('p','Choose an installed CLI and name the session. No prompt is sent at launch. You can check your login, inspect output, or compare two sessions side by side.','help'));
  provider.required=true;const placeholder=node('option','Choose an installed CLI (e.g., Claude, Codex, Gemini)');placeholder.value='';provider.append(placeholder);
  providers.items.forEach(p=>{const option=node('option',p.displayName+(p.available?' · installed':' · not found on PATH'));option.value=p.providerId;option.disabled=!p.available;provider.append(option)});providerLabel.append(provider);
  name.required=true;name.maxLength=80;name.placeholder='e.g., Claude DB Designer, Codex Test Runner, Gemini Review';nameLabel.append(name);append(grid,providerLabel,nameLabel);const start=node('button','Open agent terminal','primary');start.type='submit';append(form,grid,start);launch.append(form);view.append(launch);
  form.onsubmit=async event=>{event.preventDefault();start.disabled=true;try{const session=await api('/sessions',{method:'POST',body:JSON.stringify({providerId:provider.value,name:name.value,requestId:crypto.randomUUID(),columns:100,rows:30})});location.hash=fragment('sessions',session.sessionId)}catch(error){notice(error.message);start.disabled=false}};
  const running=listing.items.filter(s=>s.state==='Running');if(running.length>1){const all=node('a','Show all '+running.length+' side by side','button-link');all.href=fragment('sessions','all');view.append(all)}
  const list=node('div');view.append(list);const render=sessions=>sessions.forEach(s=>{const a=node('a',undefined,'card card-link');a.href=fragment('sessions',s.sessionId);append(a,node('h3',s.name),node('span',s.state,'tag'),node('p',s.providerName+' · '+date(s.createdAtUtc),'meta'));list.append(a)});render(listing.items);
  if(!listing.items.length)empty(list,'No open agent terminals right now. Launch Claude, Codex, or Gemini CLI above whenever you want an interactive browser terminal.');
  let next=listing.nextOffset??null;const more=node('button','More sessions');more.hidden=next===null;view.append(more);more.onclick=async()=>{try{const result=await api('/sessions?offset='+next+'&limit=100');render(result.items);next=result.nextOffset??null;more.hidden=next===null}catch(error){notice(error.message)}};return
 }
 const back=node('a','All sessions');back.href=fragment('sessions');view.append(back);
 const selectors=node('div',undefined,'form-grid'),switchLabel=node('label','Active session'),switcher=node('select'),compareLabel=node('label','View a second session alongside'),compare=node('select');
 const together=sessionId==='all'?listing.items.filter(s=>s.state==='Running').slice(0,8).map(s=>s.sessionId):[sessionId,compareId].filter((id,index,all)=>id&&all.indexOf(id)===index);
 if(sessionId==='all'){switchLabel.hidden=compareLabel.hidden=true;if(!together.length)empty(view,'No terminal is running.')}
 listing.items.forEach(s=>{const option=node('option',s.name+' · '+s.providerName);option.value=s.sessionId;switcher.append(option)});if(!listing.items.some(s=>s.sessionId===sessionId)){const option=node('option',sessionId);option.value=sessionId;switcher.append(option)}switcher.value=sessionId;switcher.onchange=()=>{location.hash=fragment('sessions',switcher.value)};switchLabel.append(switcher);
 const none=node('option','One terminal only');none.value='';compare.append(none);listing.items.filter(s=>s.sessionId!==sessionId).forEach(s=>{const option=node('option',s.name+' · '+s.providerName);option.value=s.sessionId;compare.append(option)});compare.value=compareId||'';compare.onchange=()=>{location.hash=compare.value?fragment('sessions',sessionId,'compare',compare.value):fragment('sessions',sessionId)};compareLabel.append(compare);append(selectors,switchLabel,compareLabel);view.append(selectors);
 const panes=node('div',undefined,'terminal-grid');view.append(panes);const cleanups=[],screens=new Map();managedPaneCleanup=()=>cleanups.forEach(cleanup=>cleanup());
 for(const id of together){
  const session=await api('/sessions/'+encodeURIComponent(id));if(version!==routeVersion)return;
  const pane=node('section',undefined,'card terminal-pane'),title=node('h3',session.name+' · '+session.providerName),status=node('span',session.state,'tag'),host=node('div',undefined,'terminal-host');host.setAttribute('aria-label',session.name+' terminal');
  append(pane,title,status,node('p','This is the native CLI screen, not a shared conversation. Switching pages or signing out does not stop the process.','help'),host);panes.append(pane);
  if(typeof Terminal!=='function'){empty(host,'The bundled terminal renderer could not be loaded. Refresh this page.');continue}
  const terminal=new Terminal({cols:session.columns,rows:session.rows,scrollback:2000,screenReaderMode:true,disableStdin:true,fontFamily:'Consolas, monospace',fontSize:13,theme:{background:'#121216',foreground:'#e3e2ec'},linkHandler:{activate:(_event,text)=>notice('Terminal link (not opened automatically): '+text)}});terminal.open(host);
  let stopped=false,timer=null,inputQueue=Promise.resolve();const isCurrent=()=>!stopped&&version===routeVersion&&host.isConnected;
  const controls=node('div',undefined,'terminal-controls'),keyboardLabel=node('label',undefined,'remember'),keyboard=node('input');keyboard.type='checkbox';append(keyboardLabel,keyboard,node('span','Enable direct keyboard input to this terminal'));controls.append(keyboardLabel);keyboard.onchange=()=>{terminal.options.disableStdin=!keyboard.checked;if(keyboard.checked)terminal.focus()};
  function send(input){if(!isCurrent())return Promise.reject(new Error('This terminal is no longer active.'));const requestId=crypto.randomUUID();inputQueue=inputQueue.catch(()=>{}).then(()=>api('/sessions/'+encodeURIComponent(id)+'/input',{method:'POST',body:JSON.stringify({input,requestId})}));inputQueue.catch(error=>notice(error.message));return inputQueue}
  const onData=terminal.onData(data=>{if(keyboard.checked)send(data).catch(()=>{})});
  const keys=node('div',undefined,'terminal-keys');[['Enter','\r'],['Esc','\x1b'],['↑','\x1b[A'],['↓','\x1b[B'],['←','\x1b[D'],['→','\x1b[C'],['Interrupt (Ctrl+C)','\x03']].forEach(([label,input])=>{const button=node('button',label);button.type='button';button.setAttribute('aria-label',label==='↑'?'Up arrow':label==='↓'?'Down arrow':label==='←'?'Left arrow':label==='→'?'Right arrow':label);button.onclick=()=>send(input).catch(()=>{});keys.append(button)});controls.append(keys);
  const composeLabel=node('label','Send text to this session'),compose=node('textarea');compose.maxLength=65536;composeLabel.append(compose);controls.append(composeLabel);const sendButtons=node('div',undefined,'terminal-keys');[['Send text',false],['Send text + Enter',true]].forEach(([label,enter])=>{const button=node('button',label);button.onclick=async()=>{const text=compose.value;if(!text&&!enter)return;button.disabled=true;try{await send(text+(enter?'\r':''));if(compose.value===text)compose.value=''}catch{}finally{button.disabled=false}};sendButtons.append(button)});controls.append(sendButtons);
  const resize=node('button','Fit terminal to pane');resize.onclick=async()=>{const columns=Math.max(40,Math.min(200,Math.floor(host.clientWidth/8))),rows=30;try{await api('/sessions/'+encodeURIComponent(id)+'/resize',{method:'POST',body:JSON.stringify({columns,rows})});terminal.resize(columns,rows)}catch(error){notice(error.message)}};controls.append(resize);
  const stop=node('button','Stop this session');stop.onclick=async()=>{stop.disabled=true;try{const result=await api('/sessions/'+encodeURIComponent(id)+'/stop',{method:'POST',body:JSON.stringify({requestId:crypto.randomUUID()})});status.textContent=result.state;keyboard.checked=false;terminal.options.disableStdin=true}catch(error){notice(error.message);stop.disabled=false}};controls.append(stop);pane.append(controls);
  const follow=node('p','Following live output…','help');pane.append(follow);
  const screen={cursor:0,ended:false,show(output){if(!isCurrent())return;if(output.truncated){terminal.reset();follow.textContent='Earlier output was truncated. Showing the retained terminal output.'}if(output.text)terminal.write(output.text);screen.cursor=output.nextCursor;status.textContent=output.state;if(terminalEnded(output.state)&&!output.hasMore){screen.ended=true;follow.textContent='Session ended. Retained output remains readable.';keyboard.checked=false;terminal.options.disableStdin=true;controls.querySelectorAll('button,input,textarea').forEach(control=>control.disabled=true)}},
   async poll(){if(!isCurrent())return;try{const output=await api('/sessions/'+encodeURIComponent(id)+'/output?afterCursor='+screen.cursor+'&maxCharacters=32768');screen.show(output);if(isCurrent()&&!screen.ended)timer=setTimeout(screen.poll,output.hasMore?0:900)}catch(error){if(isCurrent())follow.textContent=error.message}}};
  screens.set(id,screen);
  cleanups.push(()=>{stopped=true;if(timer)clearTimeout(timer);onData.dispose();terminal.dispose()});
 }
 // Without a live connection, terminals are read about once a second.
 cleanups.push(openLive(()=>{const open=[...screens].filter(([,s])=>!s.ended);return open.length?'/live?terminals='+open.map(([id,s])=>id+':'+s.cursor).join(','):null},
  line=>{if(line.type==='terminal')screens.get(line.sessionId)?.show(line)},()=>screens.forEach(s=>s.poll())));
}

