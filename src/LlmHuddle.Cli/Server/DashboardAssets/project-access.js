'use strict';
async function renderProjectAccess(project,version,mount,refreshProjectLinks) {
  const section=node('section',undefined,'project-access'),status=node('p','Loading project permissions…','help');append(section,node('h3','Project settings'),status);mount.append(section);const base='/projects/'+encodeURIComponent(project.projectId),current=()=>version===routeVersion&&section.isConnected;
  try{const [initial,catalog,hosts,folder,initialPolicy]=await Promise.all([api(base+'/work-destinations'),api('/planning-participants'),api('/native-hosts'),api(base+'/working-folder'),api(base+'/auto-approval-policy')]);if(!current())return;status.textContent='';let destinations=initial.items||[],policy=initialPolicy.policy||null;
    const progressSettings = node('details', undefined, 'project-access-section');
    const progressHeading = node('summary', undefined, 'settings-row');
    const progressState = node('span', undefined, 'settings-value');
    const progress = node('div', undefined, 'project-progress');
    append(progressHeading, node('strong', 'Codex progress'), progressState, node('span', 'Edit', 'settings-action'));
    append(progressSettings, progressHeading, progress);
    function showProgress(items) {
      progress.replaceChildren();
      progressState.textContent=items?.some(item=>item.enabled)?'On for approved work':'Off';
      for (const item of items?.length ? items : [{agentId: 'codex', workspacePath: folder.workspacePath || '', enabled: false}]) {
        const row = node('div'), label = node('label', undefined, 'remember'), toggle = node('input');
        const hint = node('p', undefined, 'help'), message = node('span', undefined, 'meta');
        const name = item.agentId === 'codex' ? 'Codex' : 'Codex (' + item.agentId + ')';
        toggle.type = 'checkbox';
        toggle.checked = item.enabled;
        append(label, toggle, node('strong', 'Allow ' + name + ' to post progress'));
        append(row, label, hint);
        let folderInput;
        if (item.workspacePath) {
          hint.textContent = item.workspacePath === folder.workspacePath ? 'Applies to approved work in the project folder.' : 'For approved work in ';
          if (item.workspacePath !== folder.workspacePath) hint.append(node('code', item.workspacePath));
        } else {
          folderInput = node('input');
          folderInput.setAttribute('aria-label', 'Codex work folder');
          folderInput.placeholder = 'Absolute path to the work folder';
          hint.textContent = 'Enter the folder Codex will use, then check the box.';
          toggle.disabled = true;
          folderInput.oninput = () => { toggle.disabled = !folderInput.value.trim(); };
          row.append(folderInput);
        }
        message.setAttribute('role', 'status');
        row.append(message);
        progress.append(row);
        toggle.onchange = async () => {
          if(!current())return;
          toggle.disabled = true;
          if (folderInput) folderInput.disabled = true;
          message.textContent = 'Saving…';
          try {
            const workspacePath = item.workspacePath || folderInput.value.trim();
            const saved = await api(base + '/work-destinations/progress/codex', {
              method: 'PUT', body: JSON.stringify({agentId: item.agentId, workspacePath, enabled: toggle.checked})
            });
            if(!current())return;
            item.enabled = toggle.checked = saved.enabled;
            item.workspacePath = saved.workspacePath;
            progressState.textContent=item.enabled||items?.some(entry=>entry.enabled)?'On for approved work':'Off';
            if (folderInput) {
              folderInput.remove();
              folderInput = null;
              hint.textContent = item.workspacePath === folder.workspacePath ? 'Applies to approved work in the project folder.' : 'For approved work in ';
              if (item.workspacePath !== folder.workspacePath) hint.append(node('code', item.workspacePath));
            }
            message.textContent = name + (saved.enabled ? ' progress enabled for future assignments.' : ' progress disabled for future assignments.');
          } catch (error) {
            toggle.checked = item.enabled;
            message.textContent = 'Could not confirm the change. ' + error.message;
          } finally {
            toggle.disabled = false;
            if (folderInput) folderInput.disabled = false;
          }
        };
      }
    }
    showProgress(initial.progressPermissions);
    const nameFor=id=>catalog.items.find(item=>item.agentId===id)?.displayName||agentName(id);
    let folderRow;function refreshFolderRow(){if(typeof projectFolderSettings!=='function')return;const next=projectFolderSettings(project,folder,destinations,policy,async()=>{if(current())await renderRoute()});if(folderRow){section.insertBefore(next,folderRow);folderRow.remove()}else section.append(next);folderRow=next}refreshFolderRow();
    const reusable=node('details',undefined,'project-access-section'),saved=node('div'),form=node('form',undefined,'project-access-form'),agentLabel=node('label','Participant'),agent=node('select'),hostLabel=node('label','App'),host=node('select'),modeLabel=node('label','Chat for future threads'),mode=node('select'),pathLabel=node('label','Work folder'),path=node('input'),idLabel=node('label','Existing native chat ID'),nativeId=node('input'),editsLabel=node('label',undefined,'remember'),edits=node('input'),ackLabel=node('label',undefined,'remember'),ack=node('input'),save=node('button','Save work chat'),formStatus=node('p',undefined,'help'),capability=node('p',undefined,'help');
    const destinationStatus=node('p',undefined,'help'),cancel=node('button','Cancel');
    destinationStatus.setAttribute('role','status');cancel.type='button';
    reusable.open=false;append(reusable,node('summary','Work chats for future threads'),node('p','Save a default chat and folder for an agent in this project. Work begins after a plan is approved in a future thread. To set up an existing thread, open its Thread options.','help'),saved,destinationStatus,form);section.append(reusable,progressSettings);form.hidden=true;
    agent.setAttribute('aria-label','Reusable destination participant');host.setAttribute('aria-label','Reusable destination host');mode.setAttribute('aria-label','Reusable destination chat choice');path.setAttribute('aria-label','Reusable destination folder');nativeId.setAttribute('aria-label','Reusable destination native chat ID');
    path.value=folder.workspacePath||'';path.placeholder='Existing absolute folder';nativeId.placeholder='Native session UUID';
    const participants=catalog.items.filter(item=>!item.metered);
    const choose=node('option','Choose an agent');choose.value='';agent.append(choose);
    for(const item of participants){
      const option=node('option',(item.displayName||item.agentId)+(item.registered?'':' · registration required'));
      option.value=item.agentId;agent.append(option);
    }
    const chooseHost=node('option','Choose an app');chooseHost.value='';host.append(chooseHost);
    for(const item of hosts.items){const option=node('option',item.label||item.host);option.value=item.host;host.append(option)}
    for(const [value,text] of [['','Choose new or existing'],['new','New chat for each future thread'],['existing','Reuse an existing chat']]){
      const option=node('option',text);option.value=value;mode.append(option);
    }
    mode.value='';host.value='';edits.type=ack.type='checkbox';save.type='submit';save.disabled=true;editsLabel.hidden=true;
    const folderChoice=node('details'),folderSummary=node('summary');
    function showFormFolder(){
      folderSummary.textContent=path.value.trim()===folder.workspacePath && path.value.trim() ? 'Use project folder · '+folder.workspacePath : path.value.trim() ? 'Work folder · '+path.value.trim() : 'Choose a work folder';
    }
    append(folderChoice,folderSummary,pathLabel);folderChoice.open=!folder.workspacePath;showFormFolder();
    const existingChat=node('div'),manualId=node('details'),scope=node('p',undefined,'help');
    agentLabel.append(agent);hostLabel.append(host);modeLabel.append(mode);pathLabel.append(path);idLabel.append(nativeId);
    existingChat.hidden=true;append(manualId,node('summary','Enter a chat ID'),idLabel);
    append(editsLabel,edits,node('span','Allow workspace edits within this folder. The app may require additional approval.'));
    append(ackLabel,ack,node('span','Use this chat and folder for future threads in '+project.name+'.'));
    formStatus.setAttribute('role','status');
    append(form,agentLabel,hostLabel,modeLabel,folderChoice,existingChat,editsLabel,capability,scope,ackLabel,save,cancel,formStatus);
    const browse=node('button','Find verified chats in this folder'),search=node('input'),matches=node('select'),preview=node('p',undefined,'help');browse.type='button';search.type='search';search.placeholder='Search chat titles and summaries';search.setAttribute('aria-label','Find reusable work chat');matches.setAttribute('aria-label','Verified reusable work chat');search.hidden=matches.hidden=true;append(existingChat,browse,search,matches,preview,manualId);let choices=[],browseEpoch=0,pickedId=null;
    function invalidateBrowse(){browseEpoch++;choices=[];search.hidden=matches.hidden=true;matches.replaceChildren();preview.textContent='';if(pickedId&&nativeId.value===pickedId)nativeId.value='';pickedId=null}
    function showChoices(){const query=search.value.toLowerCase(),previous=matches.value;matches.replaceChildren();const blank=node('option','Choose an exact chat');blank.value='';matches.append(blank);for(const item of choices.filter(item=>[item.title,item.summary,item.preview,item.label,item.nativeId].join(' ').toLowerCase().includes(query))){const label=item.title||item.summary||(item.preview?'Preview: '+item.preview:item.label)||'Untitled chat',option=node('option',label.slice(0,80)+' · '+item.nativeId.slice(0,8));option.value=item.nativeId;matches.append(option)}matches.value=Array.from(matches.options).some(option=>option.value===previous)?previous:''}
    browse.onclick=async()=>{if(!agent.value||!host.value||!path.value.trim()){preview.textContent='Choose a participant, app, and work folder first.';return}const epoch=++browseEpoch;browse.disabled=true;preview.textContent='Finding chats…';try{const result=await api(base+'/work-destinations/chats?agentId='+encodeURIComponent(agent.value)+'&host='+encodeURIComponent(host.value)+'&workspacePath='+encodeURIComponent(path.value.trim()));if(epoch!==browseEpoch||!current())return;choices=result.items||[];search.hidden=matches.hidden=!choices.length;preview.textContent=choices.length?'Choose the chat you want to reuse.':'No verified chats found in this folder. Check the folder or enter a chat ID.';showChoices()}catch(error){if(epoch===browseEpoch)preview.textContent=error.message}finally{browse.disabled=false}};
    search.oninput=showChoices;
    matches.onchange=()=>{
      const item=choices.find(item=>item.nativeId===matches.value);
      nativeId.value=pickedId=item?.nativeId||'';
      preview.textContent=item?((item.summary||item.preview||item.title||item.label||'Native chat').slice(0,240)+' · '+item.nativeId.slice(0,8)):'Choose the chat you want to reuse.';
      invalidate(true);
    };

    let fingerprint='',requestId='',saving=false;
    const selectedHost=()=>planningHostsFor(participants.find(item=>item.agentId===agent.value),hosts).items.find(item=>item.host===host.value);
    const fields=[agent,host,mode,path,nativeId,edits,browse,search,matches,cancel];
    function updateSave(){
      const app=selectedHost(),workFolder=path.value.trim(),id=nativeId.value.trim();
      let message='Choose a registered participant.';
      if(agent.value){
        if(!participants.find(item=>item.agentId===agent.value)?.registered)message='Register '+nameFor(agent.value)+' before saving a work chat.';
        else if(!app)message='Choose the app where this agent works.';
        else if(!app.available||(!app.canCreate&&!app.canResume))message=nativeHostName(app.host)+' is unavailable for work handoff.';
        else if(!mode.value)message='Choose a new chat or reuse an existing chat.';
        else if((mode.value==='new'&&!app.canCreate)||(mode.value==='existing'&&!app.canResume))message='Choose a chat option supported by '+nativeHostName(app.host)+'.';
        else if(!workFolder)message='Choose a work folder.';
        else if(mode.value==='existing'&&!id)message='Select a verified chat or enter its ID.';
        else message='';
      }
      scope.textContent=message||nameFor(agent.value)+' · '+(mode.value==='new'?'New '+nativeHostName(app.host)+' chat per thread':'Reuse '+nativeHostName(app.host)+' chat '+id.slice(0,8))+' · '+workFolder+' · '+(edits.checked?'Workspace edits allowed':'Read only');
      ack.disabled=saving||Boolean(message);
      save.disabled=ack.disabled||!ack.checked;
    }
    function invalidate(revokeEdits=false){
      ack.checked=false;
      if(revokeEdits)edits.checked=false;
      formStatus.textContent='';
      updateSave();
    }
    function updateHost(){
      const app=selectedHost();
      editsLabel.hidden=!app?.canRequestWorkspaceEdits;
      capability.textContent=app?.available&&!app.canCreate&&app.canResume?'Choose an existing chat in '+nativeHostName(app.host)+'.':'';
      for(const option of mode.options){
        if(option.value==='new')option.disabled=!app?.available||!app.canCreate;
        if(option.value==='existing')option.disabled=!app?.available||!app.canResume;
      }
      mode.value='';
      mode.onchange();
    }
    agent.onchange=()=>{
      const info=catalog.items.find(item=>item.agentId===agent.value);
      host.value=info?planningNativeHostId(info)||'':'';
      updateHost();
    };
    host.onchange=updateHost;
    mode.onchange=()=>{
      nativeId.value='';
      invalidateBrowse();
      existingChat.hidden=mode.value!=='existing';
      manualId.open=false;
      invalidate(true);
    };
    path.oninput=()=>{showFormFolder();invalidateBrowse();nativeId.value='';invalidate(true)};
    nativeId.oninput=()=>{pickedId=null;matches.value='';preview.textContent='';invalidate(true)};
    edits.onchange=()=>invalidate();
    ack.onchange=updateSave;
    cancel.onclick=()=>{form.hidden=true;formStatus.textContent='';destinationStatus.textContent='';reusable.children[0].focus()};
    form.onsubmit=async event=>{
      event.preventDefault();
      if(!current()||save.disabled||saving)return;
      const agentId=agent.value;
      const payload={host:host.value,mode:mode.value,nativeId:mode.value==='existing'?nativeId.value.trim():null,workspacePath:path.value.trim(),allowWorkspaceEdits:Boolean(edits.checked),acknowledgeProjectScope:true};
      const serialized=JSON.stringify({agentId,...payload});
      if(serialized!==fingerprint){fingerprint=serialized;requestId=crypto.randomUUID()}
      saving=true;
      for(const control of fields)control.disabled=true;
      updateSave();
      formStatus.textContent='Saving '+nameFor(agentId)+' work chat…';
      save.textContent='Saving…';
      let confirmed;
      try{
        confirmed=await api(base+'/work-destinations/'+encodeURIComponent(agentId),{method:'PUT',body:JSON.stringify({...payload,requestId})});
        if(!current())return;
        destinations=destinations.filter(item=>item.agentId!==agentId).concat(confirmed);
        fingerprint='';
        updateDestinationsView();
        form.hidden=true;
        destinationStatus.textContent='Saved '+nameFor(agentId)+' work chat for future threads. Work starts after plan approval.';
        const start=node('a','New thread');start.href=fragment('project',project.projectId,'start-huddle');
        append(destinationStatus,node('span',' '),start);
        destinationStatus.setAttribute('tabindex','-1');
        destinationStatus.focus();
        await refreshDestinations(confirmed);
      }catch(error){
        if(current()){
          if(confirmed)destinationStatus.textContent='Saved '+nameFor(agentId)+' work chat. Reload the project to review the latest settings.';
          else formStatus.textContent='Could not save the work chat. '+error.message;
        }
      }finally{
        saving=false;
        for(const control of fields)control.disabled=false;
        save.textContent='Save work chat';
        updateSave();
      }
    };
    const automatic=node('details',undefined,'project-access-section'),policyState=node('p',undefined,'help'),policyTerms=node('div'),policyForm=node('form',undefined,'project-access-form'),candidates=node('fieldset'),policyAckLabel=node('label',undefined,'remember'),policyAck=node('input'),enable=node('button','Enable project automatic approval'),disable=node('button','Disable project automatic approval'),policyStatus=node('p',undefined,'help');append(automatic,node('summary','Automatic approval'),node('p','Agents can start work when they agree on a plan within the permissions you choose.','help'),policyState,policyTerms,policyForm);section.append(automatic);const switchLabel=node('label',undefined,'remember project-policy-switch'),policyToggle=node('input');policyToggle.type='checkbox';policyToggle.setAttribute('role','switch');policyToggle.setAttribute('aria-label','Automatic approval');append(switchLabel,policyToggle);automatic.children[0].append(switchLabel);switchLabel.onclick=event=>event.stopPropagation();policyForm.hidden=true;policyToggle.onchange=()=>{if(policy?.enabled){policyToggle.checked=true;return decidePolicy(false)}automatic.open=true;policyForm.hidden=false;policyToggle.checked=false;resetPolicyConsent()};policyAck.type='checkbox';enable.type='submit';disable.type='button';enable.disabled=disable.disabled=true;append(policyAckLabel,policyAck,node('span','Automatically approve future huddles in '+project.name+' only for the selected exact participant set and displayed work scopes.'));append(policyForm,candidates,policyAckLabel,enable);automatic.append(policyStatus);let policyChoices=[],policyFingerprint='',policyRequestId='';
    // The .NET edition has one switch for this, on the thread page and in the project settings.
    if(studioEnabled)automatic.hidden=true;
    const setupHint=node('div',undefined,'project-approval-setup'),setupMessage=node('p',undefined,'help'),setupAction=node('button','Choose work chats');setupAction.type='button';append(setupHint,setupMessage,setupAction);automatic.insertBefore(setupHint,policyForm);
    function newWorkChat(agentId=''){
      if(saving)return;
      destinationStatus.textContent='';form.hidden=false; agent.value=agentId; agent.onchange();
      path.value=folder.workspacePath||''; showFormFolder(); folderChoice.open=!folder.workspacePath;
      invalidate(true);agent.focus();
    }
    setupAction.onclick=()=>{automatic.open=false;reusable.open=true;newWorkChat()};
    function resetPolicyConsent(){
      const selected=policyChoices.filter(entry=>entry.check.checked).length;
      policyAck.checked=false;policyAck.disabled=selected<2||selected>8;enable.disabled=true;
    }
    function policyFields(){
      const missing=Math.max(0,2-destinations.length);
      setupHint.hidden=missing===0;
      setupMessage.textContent=missing===2?'Automatic approval needs two agents with saved work chats.':missing===1?'Save a work chat for one more agent.':'';
      candidates.hidden=policyAckLabel.hidden=enable.hidden=missing>0;
      candidates.replaceChildren(node('legend','Choose 2 to 8 saved participants'));policyChoices=[];for(const item of destinations){const label=node('label',undefined,'remember'),check=node('input');check.type='checkbox';check.value=item.agentId;check.checked=policy?.participants?.some(scope=>scope.agentId===item.agentId)||(!policy?.enabled&&destinations.length===2);append(label,check,node('span',nameFor(item.agentId)+' · '+nativeHostName(item.host)+' · '+item.workspacePath+' · '+(item.mode==='new'?'new chat per huddle':'existing '+item.nativeId)+(item.allowWorkspaceEdits?' · workspace edits':' · read-only')));check.onchange=resetPolicyConsent;candidates.append(label);policyChoices.push({check,item})}resetPolicyConsent()}
    function renderPolicy() {
      refreshFolderRow();
      const participantsSummary = reusable.children[0];
      participantsSummary.className = 'settings-row';
      const chatChoices = destinations.map(item => nameFor(item.agentId) + ' · ' + (item.mode === 'new' ? 'new chat' : 'linked chat'));
      participantsSummary.replaceChildren(node('strong','Work chats for future threads'), node('span',chatChoices.join('   /   ') || 'No defaults saved','settings-value'), node('span','Edit','settings-action'));

      const members = policy?.participants || [];
      const matches = scope => destinations.some(item =>
        ['agentId','host','workspacePath','mode'].every(key => scope[key] === item[key]) &&
        (scope.nativeId || null) === (item.nativeId || null) &&
        (!item.allowWorkspaceEdits || scope.allowWorkspaceEdits));
      const active = policy?.enabled && members.length >= 2 && members.length <= 8 && members.every(matches);
      let description = 'Off · You review each plan';
      if (active) description = 'On · When ' + members.map(item => nameFor(item.agentId)).join(' + ') + ' agree';
      else if (policy?.enabled) description = 'Review needed · Saved destinations changed';

      const heading = automatic.children[0];
      heading.className = 'settings-row';
      heading.replaceChildren(node('strong','Automatic approval'), node('span',description,'settings-value'), switchLabel);
      policyToggle.checked = Boolean(policy?.enabled);
      policyToggle.title = policy?.enabled ? 'Turn off and withdraw current automatic approvals' : 'Review automatic approval';
      status.textContent = '';
      policyState.textContent = '';
      if (policy?.enabled && !active) policyState.textContent = 'Turn automatic approval off and review the saved destinations before enabling it again.';
      policyTerms.replaceChildren();
      if (policy?.enabled) {
        for (const item of members) policyTerms.append(node('p',nameFor(item.agentId) + ' · ' + nativeHostName(item.host) + ' · ' + item.workspacePath + (item.allowWorkspaceEdits ? ' · can edit' : ' · read only'),'meta'));
      }
      disable.hidden = true;
      disable.disabled = false;
    }
    function updateDestinationsView(){renderSaved();policyFields();renderPolicy()}
    async function refreshDestinations(confirmed){
      const [result,latest]=await Promise.allSettled([api(base+'/work-destinations'),api(base+'/auto-approval-policy')]);
      if(!current())return;
      if(result.status==='fulfilled'){
        destinations=result.value.items||[];
        const item=confirmed&&destinations.find(entry=>entry.agentId===confirmed.agentId);
        if(confirmed&&(!item||['host','mode','nativeId','workspacePath','allowWorkspaceEdits'].some(key=>item[key]!==confirmed[key]))){
          destinationStatus.textContent='The saved work chat changed. Review the current settings.';
        }
      }
      if(latest.status==='fulfilled')policy=latest.value.policy||null;
      if(result.status==='rejected'||latest.status==='rejected'){
        destinationStatus.append(node('span',' Some settings could not be refreshed. Reload the project to check the latest settings.'));
      }
      updateDestinationsView();
    }
    function editDestination(item){
      if(saving)return;
      newWorkChat(item.agentId);host.value=item.host;updateHost();mode.value=item.mode;mode.onchange();
      path.value=item.workspacePath;showFormFolder();folderChoice.open=path.value!==folder.workspacePath;nativeId.value=item.nativeId||'';
      edits.checked=Boolean(item.allowWorkspaceEdits);invalidate();
    }
    function renderSaved(){
      const openRows=Array.from(saved.children).filter(row=>row.open).map(row=>row.dataset.agentId);
      saved.replaceChildren();
      for(const item of destinations){
        const {agentId}=item,row=node('details',undefined,'project-access-destination');
        row.dataset.agentId=agentId;row.open=openRows.includes(agentId);
        row.append(node('summary',nameFor(agentId)+' · '+(item.mode==='new'?'New chat per thread':'Linked chat')));
        append(row,node('code',item.workspacePath),node('p',item.allowWorkspaceEdits?'Workspace edits allowed within this folder.':'Read-only workspace request.','meta'));
          if(item.nativeId){const metadata=node('p','Open to load verified chat details.','help');append(row,metadata,node('code',item.nativeId));let loaded=false;row.ontoggle=async()=>{if(!row.open||loaded)return;loaded=true;try{const result=await api(base+'/work-destinations/chats?agentId='+encodeURIComponent(item.agentId)+'&host='+encodeURIComponent(item.host)+'&workspacePath='+encodeURIComponent(item.workspacePath));if(!current())return;const chat=(result.items||[]).find(chat=>chat.nativeId===item.nativeId);metadata.textContent=chat?[chat.title,chat.summary||chat.preview].filter(Boolean).join(' · '):'Verified chat metadata unavailable.'}catch(error){if(current())metadata.textContent=error.message}}}
        const edit=node('button','Edit '+nameFor(agentId)),revoke=node('button','Remove destination for '+agentId);
        edit.type=revoke.type='button';edit.onclick=()=>editDestination(item);
        const revokeId=crypto.randomUUID();
        revoke.onclick=async()=>{
          if(saving)return;
          saving=true;revoke.disabled=true;
          destinationStatus.textContent='Removing '+nameFor(agentId)+' work chat…';
          try{
            await api(base+'/work-destinations/'+encodeURIComponent(agentId),{method:'DELETE',body:JSON.stringify({requestId:revokeId})});
            if(!current())return;
            destinations=destinations.filter(entry=>entry.agentId!==agentId);
            destinationStatus.textContent='Removed '+nameFor(agentId)+' work chat for future threads.';
            updateDestinationsView();
            await refreshDestinations();
          }catch(error){
            if(current())destinationStatus.textContent='Could not remove the work chat. '+error.message;
          }finally{saving=false;revoke.disabled=false;updateSave()}
        };
        append(row,edit,revoke);saved.append(row);
      }
      const add=node('button','Choose a work chat');add.type='button';add.onclick=()=>newWorkChat();saved.append(add);
    }
    policyAck.onchange=()=>enable.disabled=policyAck.disabled||!policyAck.checked;
    async function decidePolicy(enabled){try{if(!current())return;if(enabled&&!policyAck.checked)return;const selected=policyChoices.filter(entry=>entry.check.checked).map(entry=>entry.item);if(enabled&&(selected.length<2||selected.length>8))throw new Error('Choose 2 to 8 saved participants.');const payload={enabled,expectedVersion:policy?.version||0,...(enabled?{participants:selected.map(item=>({agentId:item.agentId,host:item.host,workspacePath:item.workspacePath,mode:item.mode,nativeId:item.nativeId||null,allowWorkspaceEdits:Boolean(item.allowWorkspaceEdits)})),acknowledgeAutomaticApproval:true}:{})},serialized=JSON.stringify(payload);if(serialized!==policyFingerprint){policyFingerprint=serialized;policyRequestId=crypto.randomUUID()}policyToggle.disabled=true;enable.disabled=disable.disabled=true;const result=await api(base+'/auto-approval-policy',{method:'PUT',body:JSON.stringify({...payload,requestId:policyRequestId})});if(!current())return;policy=result.policy||result;policyToggle.disabled=false;renderPolicy();policyForm.hidden=true;policyAck.checked=false;enable.disabled=true;policyStatus.textContent=enabled?'Project automatic approval enabled for the displayed scope.':'Automatic approval disabled. Current automatic approvals are withdrawn; specific manual approvals remain.'}catch(error){if(!current())return;policyToggle.disabled=false;policyStatus.textContent=error.message;try{const latest=await api(base+'/auto-approval-policy');if(!current())return;policy=latest.policy||null;renderPolicy();policyFields()}catch{}enable.disabled=true;disable.disabled=false}}
    policyForm.onsubmit=event=>{event.preventDefault();return decidePolicy(true)};disable.onclick=()=>decidePolicy(false);updateDestinationsView();
    const manual=node('details',undefined,'project-access-section native-project-workspace');
    manual.append(node('summary','Agent chats'));
    manual.ontoggle=()=>{
      if(!manual.open)return;
      manual.ontoggle=null;
      renderProjectHostWorkspace(project,version,manual,refreshProjectLinks);
    };
    section.append(manual);
  }catch(error){if(current())status.textContent='Project permissions could not be loaded. '+error.message}
}
