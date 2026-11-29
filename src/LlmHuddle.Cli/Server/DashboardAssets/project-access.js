'use strict';
async function renderProjectAccess(project,version,mount) {
  const section=node('section',undefined,'project-access'),status=node('p','Loading project permissions…','help');append(section,node('h3','Project settings'),status);mount.append(section);const base='/projects/'+encodeURIComponent(project.projectId),current=()=>signedIn&&version===routeVersion&&section.isConnected;
  try{const [initial,catalog,hosts,folder,initialPolicy]=await Promise.all([api(base+'/work-destinations'),api('/planning-participants'),api('/native-hosts'),api(base+'/working-folder'),api(base+'/auto-approval-policy')]);if(!current())return;status.textContent='';let destinations=initial.items||[],policy=initialPolicy.policy||null;
    const progress = node('div', undefined, 'project-progress');
    progress.hidden=true;section.append(progress);
    function showProgress(items) {
      progress.replaceChildren();
      for (const item of items?.length ? items : [{agentId: 'codex', workspacePath: folder.workspacePath || '', enabled: false}]) {
        const row = node('div'), label = node('label', undefined, 'remember'), toggle = node('input');
        const hint = node('p', undefined, 'help'), message = node('span', undefined, 'meta');
        row.dataset.agentId=item.agentId;const name = item.agentId === 'codex' ? 'Codex' : 'Codex (' + item.agentId + ')';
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
            if (folderInput) {
              folderInput.remove();
              folderInput = null;
              hint.textContent = item.workspacePath === folder.workspacePath ? 'Applies to approved work in the project folder.' : 'For approved work in ';
              if (item.workspacePath !== folder.workspacePath) hint.append(node('code', item.workspacePath));
            }
            message.textContent = saved.enabled ? 'Saved · on for future work' : 'Saved · off for future work';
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
    const nameFor=id=>id==='carbon'?'Carbon':catalog.items.find(item=>item.agentId===id)?.displayName||nativeHostName(id);
    let folderRow;function refreshFolderRow(){if(typeof projectFolderSettings!=='function')return;const next=projectFolderSettings(project,folder,destinations,policy,async()=>{if(current())await renderRoute()});if(folderRow){section.insertBefore(next,folderRow);folderRow.remove()}else section.append(next);folderRow=next}refreshFolderRow();
    const reusable=node('details',undefined,'project-access-section'),saved=node('div'),form=node('form',undefined,'project-access-form'),agentLabel=node('label','Participant'),agent=node('select'),hostLabel=node('label','App'),host=node('select'),modeLabel=node('label','Chat for future threads'),mode=node('select'),pathLabel=node('label','Work folder'),path=node('input'),idLabel=node('label','Existing native chat ID'),nativeId=node('input'),editsLabel=node('label',undefined,'remember'),edits=node('input'),ackLabel=node('label',undefined,'remember'),ack=node('input'),save=node('button','Save work chat'),formStatus=node('p',undefined,'help'),capability=node('p',undefined,'help');
    reusable.open=false;append(reusable,node('summary','Work chats for future threads'),node('p','Choose where each agent works after a new thread is approved. Existing threads list their participants below.','help'),saved,form);section.append(reusable);form.hidden=true;
    agent.setAttribute('aria-label','Reusable destination participant');host.setAttribute('aria-label','Reusable destination host');mode.setAttribute('aria-label','Reusable destination chat choice');path.setAttribute('aria-label','Reusable destination folder');nativeId.setAttribute('aria-label','Reusable destination native chat ID');path.value=folder.workspacePath||'';path.placeholder='Existing absolute folder';nativeId.placeholder='Native session UUID';const choose=node('option','Choose an agent');choose.value='';agent.append(choose);for(const item of catalog.items.filter(item=>!item.metered)){const option=node('option',item.displayName||item.agentId);option.value=item.agentId;agent.append(option)}for(const item of hosts.items){const option=node('option',item.label||item.host);option.value=item.host;host.append(option)}for(const [value,text] of [['','Choose new or existing'],['new','New chat for each future huddle'],['existing','Reuse this exact chat']]){const option=node('option',text);option.value=value;mode.append(option)}mode.value='';host.value='';edits.type=ack.type='checkbox';save.type='submit';save.disabled=true;idLabel.hidden=true;editsLabel.hidden=true;
    const folderChoice=node('details'),folderSummary=node('summary');
    function showFormFolder(){
      folderSummary.textContent=path.value.trim()===folder.workspacePath && path.value.trim() ? 'Use project folder · '+folder.workspacePath : path.value.trim() ? 'Work folder · '+path.value.trim() : 'Choose a work folder';
    }
    append(folderChoice,folderSummary,pathLabel);folderChoice.open=!folder.workspacePath;showFormFolder();
    agentLabel.append(agent);hostLabel.append(host);modeLabel.append(mode);pathLabel.append(path);idLabel.append(nativeId);append(editsLabel,edits,node('span','Allow workspace edits within this folder; native permissions still apply.'));append(ackLabel,ack,node('span','Use this chat and folder for future threads in '+project.name+'.'));append(form,agentLabel,hostLabel,modeLabel,folderChoice,idLabel,editsLabel,capability,ackLabel,save,formStatus);
    const browse=node('button','Find verified chats in this folder'),search=node('input'),matches=node('select'),preview=node('p',undefined,'help');browse.type='button';search.type='search';search.placeholder='Search chat titles and summaries';search.setAttribute('aria-label','Find reusable work chat');matches.setAttribute('aria-label','Verified reusable work chat');search.hidden=matches.hidden=true;append(idLabel,browse,search,matches,preview);let choices=[],browseEpoch=0,pickedId=null;
    function invalidateBrowse(){browseEpoch++;choices=[];search.hidden=matches.hidden=true;matches.replaceChildren();preview.textContent='';if(pickedId&&nativeId.value===pickedId)nativeId.value='';pickedId=null}
    function showChoices(){const query=search.value.toLowerCase(),previous=matches.value;matches.replaceChildren();const blank=node('option','Choose an exact chat');blank.value='';matches.append(blank);for(const item of choices.filter(item=>[item.title,item.summary,item.preview,item.label,item.nativeId].join(' ').toLowerCase().includes(query))){const label=item.title||item.summary||(item.preview?'Preview: '+item.preview:item.label)||'Untitled chat',option=node('option',label.slice(0,80)+' · '+item.nativeId.slice(0,8));option.value=item.nativeId;matches.append(option)}matches.value=Array.from(matches.options).some(option=>option.value===previous)?previous:''}
    browse.onclick=async()=>{if(!agent.value||!host.value||!path.value.trim()){preview.textContent='Choose a participant, host and existing work folder first.';return}const epoch=++browseEpoch;browse.disabled=true;try{const result=await api(base+'/work-destinations/chats?agentId='+encodeURIComponent(agent.value)+'&host='+encodeURIComponent(host.value)+'&workspacePath='+encodeURIComponent(path.value.trim()));if(epoch!==browseEpoch||!current())return;choices=result.items||[];search.hidden=matches.hidden=!choices.length;preview.textContent=choices.length?'Choose by title or preview; the exact native chat and folder are verified again when saving.':'No verified chats are available in this exact folder. Check the host connection, or enter a verified native UUID below.';showChoices()}catch(error){if(epoch===browseEpoch)preview.textContent=error.message}finally{browse.disabled=false}};
    search.oninput=showChoices;matches.onchange=()=>{const item=choices.find(item=>item.nativeId===matches.value);if(!item)return;nativeId.value=pickedId=item.nativeId;preview.textContent=(item.summary?'Host summary: '+item.summary:item.preview?'Metadata preview: '+item.preview:item.title||item.label||'Native chat')+' · '+item.nativeId;invalidate(true)};
    const invalidate=(revokeEdits=false)=>{ack.checked=false;save.disabled=true;if(revokeEdits)edits.checked=false};const updateHost=()=>{invalidateBrowse();const selected=hosts.items.find(item=>item.host===host.value);editsLabel.hidden=!selected?.canRequestWorkspaceEdits;capability.textContent=selected?.detail||'';for(const option of mode.options){if(option.value==='new')option.disabled=!selected?.available||!selected.canCreate;if(option.value==='existing')option.disabled=!selected?.available||!selected.canResume}invalidate(true)};
    agent.onchange=()=>{const info=catalog.items.find(item=>item.agentId===agent.value),family=info?planningNativeHostId(info):null;host.value=family||'';updateHost()};host.onchange=updateHost;mode.onchange=()=>{invalidateBrowse();idLabel.hidden=mode.value!=='existing';invalidate(true)};path.oninput=()=>{showFormFolder();invalidateBrowse();invalidate(true)};nativeId.oninput=()=>{pickedId=null;invalidate(true)};edits.onchange=()=>invalidate();ack.onchange=()=>save.disabled=!ack.checked;let fingerprint='',requestId='';
    form.onsubmit=async event=>{event.preventDefault();if(!ack.checked)return;try{if(!agent.value||!host.value||!['new','existing'].includes(mode.value)||!path.value.trim())throw new Error('Choose a participant, host, chat choice and work folder.');const payload={host:host.value,mode:mode.value,nativeId:mode.value==='existing'?nativeId.value.trim():null,workspacePath:path.value.trim(),allowWorkspaceEdits:Boolean(edits.checked),acknowledgeProjectScope:true},serialized=JSON.stringify({agentId:agent.value,...payload});if(serialized!==fingerprint){fingerprint=serialized;requestId=crypto.randomUUID()}save.disabled=true;await api(base+'/work-destinations/'+encodeURIComponent(agent.value),{method:'PUT',body:JSON.stringify({...payload,requestId})});await refreshDestinations();formStatus.textContent='Work chat saved for future threads.';invalidate()}catch(error){formStatus.textContent=error.message;save.disabled=!ack.checked}};
    const automatic=node('details',undefined,'project-access-section'),policyState=node('p',undefined,'help'),policyTerms=node('div'),policyForm=node('form',undefined,'project-access-form'),candidates=node('fieldset'),policyAckLabel=node('label',undefined,'remember'),policyAck=node('input'),enable=node('button','Enable project automatic approval'),disable=node('button','Disable project automatic approval'),policyStatus=node('p',undefined,'help');append(automatic,node('summary','Automatic approval'),node('p','Start work when the selected agents agree on the same plan, using their saved chats and folder access.','help'),policyState,policyTerms,policyForm);section.append(automatic);const switchLabel=node('label',undefined,'remember project-policy-switch'),policyToggle=node('input');policyToggle.type='checkbox';policyToggle.setAttribute('role','switch');policyToggle.setAttribute('aria-label','Automatic approval');append(switchLabel,policyToggle);automatic.children[0].append(switchLabel);switchLabel.onclick=event=>event.stopPropagation();policyForm.hidden=true;policyToggle.onchange=()=>{if(policy?.enabled){policyToggle.checked=true;return decidePolicy(false)}automatic.open=true;policyForm.hidden=false;policyToggle.checked=false;resetPolicyConsent()};policyAck.type='checkbox';enable.type='submit';disable.type='button';enable.disabled=disable.disabled=true;append(policyAckLabel,policyAck,node('span','Automatically approve future huddles in '+project.name+' only for the selected exact participant set and displayed work scopes.'));append(policyForm,candidates,policyAckLabel,enable);automatic.append(policyStatus);let policyChoices=[],policyFingerprint='',policyRequestId='';
    const setupHint=node('div',undefined,'project-approval-setup'),setupMessage=node('p',undefined,'help'),setupAction=node('button','Choose work chats');setupAction.type='button';append(setupHint,setupMessage,setupAction);automatic.insertBefore(setupHint,policyForm);
    function newWorkChat(agentId=''){
      form.hidden=false; agent.value=agentId; agent.onchange(); mode.value=''; mode.onchange();
      path.value=folder.workspacePath||''; showFormFolder(); folderChoice.open=!folder.workspacePath;
      nativeId.value=''; edits.checked=false; formStatus.textContent=''; agent.focus();
    }
    setupAction.onclick=()=>{reusable.open=true;newWorkChat()};
    function resetPolicyConsent(){
      const selected=policyChoices.filter(entry=>entry.check.checked).length;
      policyAck.checked=false;policyAck.disabled=selected<2||selected>3;enable.disabled=true;
    }
    function policyFields(){
      const missing=Math.max(0,2-destinations.length);
      setupHint.hidden=missing===0;
      setupMessage.textContent=missing===2?'Choose work chats for at least two agents to turn this on.':missing===1?'Choose a work chat for one more agent to turn this on.':'';
      candidates.hidden=policyAckLabel.hidden=enable.hidden=missing>0;
      candidates.replaceChildren(node('legend','Choose exactly two or three saved participants'));policyChoices=[];for(const item of destinations){const label=node('label',undefined,'remember'),check=node('input');check.type='checkbox';check.value=item.agentId;check.checked=policy?.participants?.some(scope=>scope.agentId===item.agentId)||(!policy?.enabled&&destinations.length===2);append(label,check,node('span',nameFor(item.agentId)+' · '+nativeHostName(item.host)+' · '+item.workspacePath+' · '+(item.mode==='new'?'new chat per huddle':'existing '+item.nativeId)+(item.allowWorkspaceEdits?' · workspace edits':' · read-only')));check.onchange=resetPolicyConsent;candidates.append(label);policyChoices.push({check,item})}resetPolicyConsent()}
    function renderPolicy() {
      refreshFolderRow();
      const participantsSummary = reusable.children[0];
      participantsSummary.className = 'settings-row';
      const chatChoices = destinations.map(item => nameFor(item.agentId) + ' · ' + (item.mode === 'new' ? 'new chat' : 'linked chat'));
      participantsSummary.replaceChildren(node('strong','Work chats for future threads'), node('span',chatChoices.join('   /   ') || 'Choose chats per thread','settings-value'), node('span','Edit','settings-action'));

      const members = policy?.participants || [];
      const matches = scope => destinations.some(item =>
        ['agentId','host','workspacePath','mode'].every(key => scope[key] === item[key]) &&
        (scope.nativeId || null) === (item.nativeId || null) &&
        (!item.allowWorkspaceEdits || scope.allowWorkspaceEdits));
      const active = policy?.enabled && members.length >= 2 && members.length <= 3 && members.every(matches);
      let description = 'Off · You approve each new plan';
      if (active) description = 'On · When ' + members.map(item => nameFor(item.agentId)).join(' + ') + ' agree';
      else if (policy?.enabled) description = 'Review needed · Saved destinations changed';

      const heading = automatic.children[0];
      heading.className = 'settings-row';
      heading.replaceChildren(node('strong','Automatic approval'), node('span',description,'settings-value'), switchLabel);
      policyToggle.checked = Boolean(policy?.enabled);
      policyToggle.title = policy?.enabled ? 'Turn off and withdraw current automatic approvals' : 'Review automatic approval';
      status.textContent = '';
      policyState.textContent = active ? 'Automatic approval is enabled for this project.' : '';
      if (policy?.enabled && !active) policyState.textContent = 'Turn automatic approval off and review the saved destinations before enabling it again.';
      policyTerms.replaceChildren();
      if (policy?.enabled) {
        for (const item of members) policyTerms.append(node('p',nameFor(item.agentId) + ' · ' + nativeHostName(item.host) + ' · ' + item.workspacePath + (item.allowWorkspaceEdits ? ' · can edit' : ' · read only'),'meta'));
      }
      disable.hidden = true;
      disable.disabled = false;
    }
    async function refreshDestinations(){const [result,latest]=await Promise.all([api(base+'/work-destinations'),api(base+'/auto-approval-policy')]);if(!current())return;destinations=result.items||[];policy=latest.policy||null;showProgress(result.progressPermissions);renderSaved();policyFields();renderPolicy()}
    function editDestination(item){form.hidden=false;agent.value=item.agentId;agent.onchange();host.value=item.host;updateHost();mode.value=item.mode;mode.onchange();path.value=item.workspacePath;showFormFolder();folderChoice.open=path.value!==folder.workspacePath;nativeId.value=item.nativeId||'';edits.checked=Boolean(item.allowWorkspaceEdits);invalidate();agent.focus()}
    function renderSaved(){
      saved.replaceChildren();const grants=Array.from(progress.children);progress.hidden=true;
      const ids=Array.from(new Set([...destinations.map(item=>item.agentId),...grants.map(grant=>grant.dataset.agentId)]));
      for(const agentId of ids){
        const item=destinations.find(item=>item.agentId===agentId),row=node('details',undefined,'project-access-destination');row.append(node('summary',nameFor(agentId)+' · '+(item?(item.mode==='new'?'New chat per thread':'Linked chat'):'Choose a chat per thread')));
        if(item){append(row,node('code',item.workspacePath),node('p',item.allowWorkspaceEdits?'Workspace edits allowed within this folder.':'Read-only workspace request.','meta'));
          if(item.nativeId){const metadata=node('p','Open to load verified chat details.','help');append(row,metadata,node('code',item.nativeId));let loaded=false;row.ontoggle=async()=>{if(!row.open||loaded)return;loaded=true;try{const result=await api(base+'/work-destinations/chats?agentId='+encodeURIComponent(item.agentId)+'&host='+encodeURIComponent(item.host)+'&workspacePath='+encodeURIComponent(item.workspacePath));if(!current())return;const chat=(result.items||[]).find(chat=>chat.nativeId===item.nativeId);metadata.textContent=chat?[chat.title,chat.summary||chat.preview].filter(Boolean).join(' · '):'Verified chat metadata unavailable.'}catch(error){if(current())metadata.textContent=error.message}}}
          const edit=node('button','Edit '+nameFor(agentId)),revoke=node('button','Remove destination for '+agentId);edit.type=revoke.type='button';edit.onclick=()=>editDestination(item);const revokeId=crypto.randomUUID();revoke.onclick=async()=>{revoke.disabled=true;try{await api(base+'/work-destinations/'+encodeURIComponent(agentId),{method:'DELETE',body:JSON.stringify({requestId:revokeId})});await refreshDestinations()}catch(error){if(current()){formStatus.textContent=error.message;revoke.disabled=false}}};append(row,edit,revoke);
          const manual=node('details');manual.append(node('summary','Open chat'));let loaded=false;manual.ontoggle=()=>{if(manual.open&&!loaded){loaded=true;renderProjectHostWorkspace(project,version,manual,item.host)}};row.append(manual);
        }else{const setup=node('button','Set up '+nameFor(agentId));setup.type='button';setup.onclick=()=>newWorkChat(agentId);row.append(setup)}
        for(const grant of grants.filter(grant=>grant.dataset.agentId===agentId))row.append(grant);saved.append(row);
      }
      const add=node('button','Choose a work chat');add.type='button';add.onclick=()=>newWorkChat();saved.append(add);
      const other=node('details');other.append(node('summary','Open another app'));let loaded=false;other.ontoggle=()=>{if(other.open&&!loaded){loaded=true;renderProjectHostWorkspace(project,version,other)}};saved.append(other);
    }
    policyAck.onchange=()=>enable.disabled=policyAck.disabled||!policyAck.checked;
    async function decidePolicy(enabled){try{if(!current())return;if(enabled&&!policyAck.checked)return;const selected=policyChoices.filter(entry=>entry.check.checked).map(entry=>entry.item);if(enabled&&(selected.length<2||selected.length>3))throw new Error('Choose exactly two or three saved participants.');const payload={enabled,expectedVersion:policy?.version||0,...(enabled?{participants:selected.map(item=>({agentId:item.agentId,host:item.host,workspacePath:item.workspacePath,mode:item.mode,nativeId:item.nativeId||null,allowWorkspaceEdits:Boolean(item.allowWorkspaceEdits)})),acknowledgeAutomaticApproval:true}:{})},serialized=JSON.stringify(payload);if(serialized!==policyFingerprint){policyFingerprint=serialized;policyRequestId=crypto.randomUUID()}policyToggle.disabled=true;enable.disabled=disable.disabled=true;const result=await api(base+'/auto-approval-policy',{method:'PUT',body:JSON.stringify({...payload,requestId:policyRequestId})});if(!current())return;policy=result.policy||result;policyToggle.disabled=false;renderPolicy();policyForm.hidden=true;policyAck.checked=false;enable.disabled=true;policyStatus.textContent=enabled?'Project automatic approval enabled for the displayed scope.':'Automatic approval disabled. Current automatic approvals are withdrawn; specific manual approvals remain.'}catch(error){if(!current())return;policyToggle.disabled=false;policyStatus.textContent=error.message;try{const latest=await api(base+'/auto-approval-policy');if(!current())return;policy=latest.policy||null;renderPolicy();policyFields()}catch{}enable.disabled=true;disable.disabled=false}}
    policyForm.onsubmit=event=>{event.preventDefault();return decidePolicy(true)};disable.onclick=()=>decidePolicy(false);renderSaved();policyFields();renderPolicy();
  }catch(error){if(current())status.textContent='Project permissions could not be loaded. '+error.message}
}
