'use strict';

function connectedProjectName(projectId) {
  const link=Array.from($('projects').children).find(item=>item.getAttribute('href')===fragment('project',projectId));
  return link?.querySelector('strong')?.textContent || 'This project';
}
function connectionIsRevoked(connection) { return connection.revoked===true || Boolean(connection.revokedAtUtc); }
function registeredChatLabel(chat, ambiguous=false) {
  return (chat.title || 'Untitled chat')+' · '+(chat.host || 'Unknown host')+' · '+chat.agentId+
    (chat.projectHint?' · '+chat.projectHint:'')+(ambiguous?' · ID '+chat.chatId:'');
}
function registeredChatCard(chat, label) {
  const card=node('section',undefined,'connected-chat-source');
  append(card,node('span',label,'field-label'),node('strong',chat?.title || 'Chat no longer registered'),
    node('p',chat?(chat.host || 'Unknown host')+' · '+chat.agentId:'Refresh the registered chats before creating a new connection.','help'));
  if(chat)append(card,node('p',chat.projectHint?'Project hint: '+chat.projectHint:'No project hint supplied','meta'),
    node('p',chat.lastActiveUtc?'Last active '+date(chat.lastActiveUtc):'Activity not reported','meta'),node('code','Chat ID: '+chat.chatId));
  return card;
}
function connectedChatRegistrationHelp(projectId) {
  const help=node('details',undefined,'connected-chat-help');
  append(help,node('summary','A chat is missing? Register it from its own host'),
    node('p','In each intended chat, ask the agent to call huddle_chat_register with a host and title. Compare the returned chat ID here. The local adapter needs a host-provided per-chat identity or a dedicated connection for that one chat.','help'),
    node('p','Titles and project hints are self-described. Use chat IDs to disambiguate. Registration never imports native history or other chats. Refresh this page after both intended chats register.','help'));
  if(projectId)help.append(node('p','Use this project as the hint: '+projectId,'meta'));
  return help;
}
async function connectedChatsProjectPickerPage(version) {
  append(view,heading('Connect chats','Choose the project that defines this connection’s scope.'));
  const list=node('div',undefined,'list-section');view.append(list);
  const more=node('button','More projects');more.hidden=true;view.append(more);let next=null;
  async function load(offset){const projects=await api('/projects?offset='+offset+'&limit=30');if(version!==routeVersion)return;
    projects.items.forEach(project=>{const link=node('a',undefined,'conversation-row');link.href=fragment('project',project.projectId,'connect-chats');
      append(link,append(node('div'),node('h3',project.name),node('p',project.description || project.kind)),node('span','Connect chats →','meta'));list.append(link)});
    if(!projects.items.length&&!offset)empty(list,'Create a project with one of your connected agents first. Then return here to connect two registered chats with explicit roles and an assignment. Nothing is connected automatically.');
    next=projects.nextOffset??null;more.hidden=next===null;
  }
  more.onclick=async()=>{if(next===null)return;more.disabled=true;try{await load(next)}catch(error){notice(error.message)}finally{more.disabled=false}};
  await load(0);if(version!==routeVersion)return;
  view.append(connectedChatRegistrationHelp());
}
async function renderProjectChatConnections(projectId,version,mount) {
  const section=node('section',undefined,'project-chat-connections');
  const top=node('div',undefined,'connected-chat-section-head'),action=node('a','Connect chats','button-link primary-link');
  action.href=fragment('project',projectId,'connect-chats');append(top,node('h3','Connected chats'),action);
  append(section,top,node('p','Project-scoped links between two explicitly registered host chats. Shared messages stay separate from native chat history.','help'));
  mount.append(section);
  try {
    const [result,registered]=await Promise.all([api('/projects/'+encodeURIComponent(projectId)+'/chat-connections'),api('/connected-chats')]);
    if(version!==routeVersion)return;
    const byId=new Map(registered.items.map(chat=>[chat.chatId,chat])),list=node('div',undefined,'list-section');section.append(list);
    result.items.forEach(connection=>{
      const left=byId.get(connection.leftChatId),right=byId.get(connection.rightChatId),revoked=connectionIsRevoked(connection);
      const link=node('a',undefined,'conversation-row');link.href=fragment('project',projectId,'chat-connection',connection.connectionId);
      const text=node('div');append(text,node('h3',(left?.title || connection.leftChatId)+' + '+(right?.title || connection.rightChatId)),
        node('p',connection.assignment),node('small',connection.leftRole+' ↔ '+connection.rightRole,'meta'));
      const badge=node('span',revoked?'Revoked':'Connected','tag');badge.setAttribute('data-tone',revoked?'negative':'positive');append(link,text,badge);list.append(link);
    });
    if(!result.items.length)empty(list,'No chats connected to this project yet. Choose Connect chats to review two registered chats, set their roles and confirm the assignment.');
  } catch(error) { if(version===routeVersion)empty(section,error.message); }
}
async function connectChatsPage(projectId,version) {
  const [project,registered]=await Promise.all([api('/projects/'+encodeURIComponent(projectId)),api('/connected-chats')]);if(version!==routeVersion)return;
  const back=node('a','← '+project.name,'breadcrumb');back.href=fragment('project',projectId);view.append(back);
  append(view,heading('Connect chats',project.name+' · one project, two registered chats, one explicit assignment'));
  const chats=registered.items;
  if(chats.length<2){
    empty(view,chats.length?'One registered chat is available.':'No registered chats are available yet.');
    const start=node('a','Start a huddle','button-link primary-link');
    start.href=fragment('project',projectId,'start-huddle');
    append(view,node('p','For a new conversation, choose participants by name and give them a goal.'),start,connectedChatRegistrationHelp(projectId));
    return;
  }
  const form=node('form',undefined,'connected-chat-form'),choices=node('div',undefined,'connected-chat-choices'),sources=node('div',undefined,'connected-chat-choices');
  const leftLabel=node('label','First chat'),left=node('select'),rightLabel=node('label','Second chat'),right=node('select');left.required=right.required=true;
  left.setAttribute('aria-label','First chat');right.setAttribute('aria-label','Second chat');
  const duplicateKeys=new Map();for(const chat of chats){const key=(chat.title || '')+'|'+(chat.host || '');duplicateKeys.set(key,(duplicateKeys.get(key)||0)+1)}
  for(const select of [left,right]){const option=node('option','Choose a registered chat');option.value='';select.append(option);chats.forEach(chat=>{const item=node('option',registeredChatLabel(chat,duplicateKeys.get((chat.title || '')+'|'+(chat.host || ''))>1));item.value=chat.chatId;select.append(item)})}
  leftLabel.append(left);rightLabel.append(right);append(choices,leftLabel,rightLabel);
  const roles=node('div',undefined,'connected-chat-choices'),leftRoleLabel=node('label','First chat’s role'),leftRole=node('input'),rightRoleLabel=node('label','Second chat’s role'),rightRole=node('input');
  for(const input of [leftRole,rightRole]){input.required=true;input.maxLength=120}leftRole.placeholder='For example: implementation lead';rightRole.placeholder='For example: reviewer';leftRoleLabel.append(leftRole);rightRoleLabel.append(rightRole);append(roles,leftRoleLabel,rightRoleLabel);
  const workLabel=node('label','Assignment for this project'),work=node('textarea');work.required=true;work.maxLength=8000;work.placeholder='Describe the work these two chats may share in this project.';workLabel.append(work);
  const review=node('button','Review connection','primary');review.type='submit';append(form,choices,sources,roles,workLabel,review);view.append(form);
  const confirmation=node('section',undefined,'connected-chat-confirmation');confirmation.hidden=true;confirmation.setAttribute('tabindex','-1');view.append(confirmation);
  let reviewed=null;
  const invalidate=()=>{reviewed=null;confirmation.hidden=true;confirmation.replaceChildren()};
  const selected=()=>{invalidate();sources.replaceChildren();const a=chats.find(chat=>chat.chatId===left.value),b=chats.find(chat=>chat.chatId===right.value);if(a)sources.append(registeredChatCard(a,'First chat'));if(b)sources.append(registeredChatCard(b,'Second chat'))};
  left.onchange=right.onchange=selected;for(const input of [leftRole,rightRole,work])input.oninput=invalidate;
  form.onsubmit=event=>{
    event.preventDefault();invalidate();
    if(!left.value||!right.value||left.value===right.value){notice('Choose two different registered chats.');return}
    if(!leftRole.value.trim()||!rightRole.value.trim()||!work.value.trim()){notice('Set both roles and the assignment before reviewing.');return}
    reviewed={leftChatId:left.value,rightChatId:right.value,leftRole:leftRole.value.trim(),rightRole:rightRole.value.trim(),assignment:work.value.trim()};
    const a=chats.find(chat=>chat.chatId===left.value),b=chats.find(chat=>chat.chatId===right.value);
    append(confirmation,node('h3','Confirm connection for '+project.name),field('Project',project.name),node('p','Only these two chats are connected for this project and the assignment below. This does not grant account-wide access, import other chats or authorize a different pair.','help'),
      append(node('div',undefined,'connected-chat-choices'),registeredChatCard(a,reviewed.leftRole),registeredChatCard(b,reviewed.rightRole)),field('Assignment',reviewed.assignment));
    const consentLabel=node('label',undefined,'remember'),consent=node('input');consent.type='checkbox';append(consentLabel,consent,node('span','I authorize only these two chats for this project and assignment.'));
    const confirm=node('button','Confirm & connect these chats','primary');confirm.type='button';confirm.disabled=true;consent.onchange=()=>confirm.disabled=!consent.checked;
    confirm.onclick=async()=>{if(!reviewed||!consent.checked)return;confirm.disabled=true;try{const result=await api('/projects/'+encodeURIComponent(projectId)+'/chat-connections',{method:'POST',body:JSON.stringify(reviewed)});const connection=result.connection || result;notice('Project chat connection created.');location.hash=fragment('project',projectId,'chat-connection',connection.connectionId)}catch(error){notice(error.message);confirm.disabled=false}};
    append(confirmation,consentLabel,confirm);confirmation.hidden=false;notice('');confirmation.focus();
  };
  view.append(connectedChatRegistrationHelp(projectId));
}
async function chatConnectionPage(projectId,connectionId,version) {
  const [project,connections,registered]=await Promise.all([api('/projects/'+encodeURIComponent(projectId)),api('/projects/'+encodeURIComponent(projectId)+'/chat-connections'),api('/connected-chats')]);if(version!==routeVersion)return;
  const connection=connections.items.find(item=>item.connectionId===connectionId);if(!connection)throw new Error('This chat connection was not found in this project.');
  const byId=new Map(registered.items.map(chat=>[chat.chatId,chat])),left=byId.get(connection.leftChatId),right=byId.get(connection.rightChatId),revoked=connectionIsRevoked(connection);
  const back=node('a','← '+project.name,'breadcrumb');back.href=fragment('project',projectId);append(view,back,heading('Connected chat transcript',project.name));
  const summary=node('section',undefined,'connected-chat-summary'),badge=node('span',revoked?'Revoked':'Connected for this project','tag');badge.setAttribute('data-tone',revoked?'negative':'positive');
  append(summary,badge,append(node('div',undefined,'connected-chat-choices'),registeredChatCard(left,connection.leftRole),registeredChatCard(right,connection.rightRole)),field('Assignment',connection.assignment));
  if(!left)summary.append(node('code','First chat ID: '+connection.leftChatId));if(!right)summary.append(node('code','Second chat ID: '+connection.rightChatId));
  if(revoked)summary.append(node('p','This connection is revoked. Its recorded shared transcript remains available.','help'));
  else {
    const manage=node('details'),label=node('label',undefined,'remember'),check=node('input');check.type='checkbox';append(label,check,node('span','Revoke only this project’s connection between these two chats.'));
    const stop=node('button','Revoke this chat connection','danger');stop.type='button';stop.disabled=true;check.onchange=()=>stop.disabled=!check.checked;
    stop.onclick=async()=>{if(!check.checked)return;stop.disabled=true;try{await api('/projects/'+encodeURIComponent(projectId)+'/chat-connections/'+encodeURIComponent(connectionId)+'/revoke',{method:'POST',body:'{}'});notice('This project chat connection was revoked.');await renderRoute(false)}catch(error){notice(error.message);stop.disabled=false}};
    append(manage,node('summary','Manage connection'),node('p','Revocation applies to this connection only. It does not close either native host chat or import or change unrelated conversations.','help'),label,stop);summary.append(manage);
  }
  append(view,summary,node('h3','Shared transcript'),node('p','Only messages explicitly shared through this connection appear here. Native chat history is not imported.','help'));
  const transcript=node('div',undefined,'timeline');view.append(transcript);
  const messages=await api('/projects/'+encodeURIComponent(projectId)+'/chat-connections/'+encodeURIComponent(connectionId)+'/messages');if(version!==routeVersion)return;
  for(const item of messages.items){const chat=byId.get(item.chatId),article=node('article',undefined,'event');
    append(article,node('strong',(chat?.title || item.agentId || item.chatId)+(chat?.host?' · '+chat.host:'')),node('div',date(item.createdAtUtc),'meta'));
    const text=typeof item.message==='string'?item.message:item.message?.body || item.message?.text || JSON.stringify(item.message,null,2);article.append(node('p',text));transcript.append(article);
  }
  if(!messages.items.length)empty(transcript,'No messages have been shared through this connection yet. Ask the two registered chats to share their progress here.');
}
