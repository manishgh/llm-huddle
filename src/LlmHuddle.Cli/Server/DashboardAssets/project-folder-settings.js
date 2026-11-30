'use strict';

function projectDirectoryBrowser(input, endpoint, onSelected) {
  const browse = node('button', 'Browse local folders');
  browse.type = 'button';
  const browser = node('div', undefined, 'directory-browser');
  let epoch = 0;
  function close() {
    epoch++;
    browser.replaceChildren();
  }
  function folderButton(text, action) {
    const button = node('button', text);
    button.type = 'button';
    button.onclick = action;
    browser.append(button);
  }
  async function list(path) {
    const ticket = ++epoch;
    browser.textContent = 'Loading folders…';
    try {
      const result = await api(endpoint + (path ? '?path=' + encodeURIComponent(path) : ''));
      if (ticket !== epoch) return;
      browser.replaceChildren();
      if (result.path) folderButton('Use ' + result.path, () => {
        input.value = result.path;
        close();
        onSelected();
      });
      if (result.parent) folderButton('Parent folder', () => list(result.parent));
      if (result.path && !result.parent) folderButton('Local roots', () => list(''));
      for (const child of result.items) folderButton(child, () => list(child));
      if (result.items.length === 200) browser.append(node('p', 'Showing 200 folders. You can also enter the path above.', 'help'));
    } catch (error) {
      if (ticket === epoch) {
        browser.textContent = error.message;
        folderButton('Browse from local roots', () => list(''));
      }
    }
  }
  browse.onclick = () => list(input.value.trim());
  return {browse, browser, close};
}

function projectFolderSettings(project, folder, destinations, policy, onSaved) {
  const details = node('details', undefined, 'project-access-section');
  const summary = node('summary', undefined, 'settings-row');
  append(summary, node('strong', 'Project folder'), node('span', folder.workspacePath || 'Not set', 'settings-value'), node('span', 'Change', 'settings-action'));
  const form = node('form', undefined, 'project-access-form');
  const label = node('label', 'Project work folder');
  const input = node('input');
  input.value = folder.workspacePath || '';
  input.placeholder = 'Absolute path on this computer';
  label.append(input);
  const base = '/projects/' + encodeURIComponent(project.projectId) + '/working-folder';
  const {browse, browser, close} = projectDirectoryBrowser(input, base + '/directories', update);
  const scopes = node('fieldset');
  scopes.hidden = !destinations.length;
  scopes.append(node('legend', 'Also use this folder for'));
  const choices = destinations.map(item => {
    const label = node('label', undefined, 'remember');
    const check = node('input');
    check.type = 'checkbox';
    const access = item.allowWorkspaceEdits ? 'can edit' : 'read only';
    const mode = item.mode === 'new' ? 'new chat per huddle' : 'linked chat';
    append(label, check, node('span', item.agentId + ' · ' + nativeHostName(item.host) + ' · ' + mode + ' · ' + access));
    scopes.append(label);
    return {item, check};
  });

  const carryLabel = node('label', undefined, 'remember');
  const carry = node('input');
  carry.type = 'checkbox';
  append(carryLabel, carry, node('span', 'Keep automatic approval for this team in the new folder'));
  const warning = node('p', undefined, 'help');
  const save = node('button', 'Save folder');
  save.type = 'submit';
  const status = node('p', undefined, 'help');
  status.setAttribute('role', 'status');
  append(form, label, browse, browser, scopes, warning, carryLabel, save, status);
  append(details, summary, form);

  function update() {
    const target = input.value.trim();
    const selected = choices.filter(entry => entry.check.checked).map(entry => entry.item);
    const moved = selected.filter(item => item.workspacePath !== target);
    const members = policy?.enabled ? policy.participants : [];
    const affectsPolicy = moved.some(item => members.some(member => member.agentId === item.agentId));
    carry.checked = false;
    carryLabel.hidden = !affectsPolicy || !members.every(member => selected.some(item => item.agentId === member.agentId));
    save.disabled = (target === (folder.workspacePath || '') && !moved.length) || (!target && selected.length > 0);
    if (affectsPolicy) {
      warning.textContent = 'Moving this team withdraws its current automatic approvals. Select all policy members to keep automatic approval for future huddles.';
    } else if (moved.length) {
      warning.textContent = 'Future huddles use the selected access in ' + target + '. Existing chats must be verified there. Progress permissions stay with their original folder.';
    } else {
      warning.textContent = 'Save a default folder for future setup. Select participants above to move their work access too.';
    }
    status.textContent = '';
  }
  input.oninput = update;
  for (const choice of choices) choice.check.onchange = update;
  update();

  form.onsubmit = async event => {
    event.preventDefault();
    if (save.disabled) return;
    save.disabled = browse.disabled = true;
    close();
    status.textContent = 'Saving…';
    const selection = {
      workspacePath: input.value.trim() || null,
      expectedWorkspacePath: folder.workspacePath || null,
      participants: choices.filter(entry => entry.check.checked).map(entry => entry.item),
      expectedPolicyVersion: policy?.version || 0,
      carryAutomaticApproval: !carryLabel.hidden && carry.checked
    };
    try {
      const result = await api(base + '/change', {method: 'PUT', body: JSON.stringify(selection)});
      if (result.warning) {
        status.textContent = result.warning;
        const reload = node('button', 'Reload project settings');
        reload.type = 'button';
        reload.onclick = onSaved;
        form.append(reload);
      } else {
        await onSaved();
      }
    } catch (error) {
      status.textContent = error.message;
      save.disabled = browse.disabled = false;
    }
  };
  return details;
}
