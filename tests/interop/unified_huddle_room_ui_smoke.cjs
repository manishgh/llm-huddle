// Unified Huddle Room smoke test: 2-8 multi-model setup, leader crown & 1-click override,
// adaptive workspace topology & worktree provisioning, cross-model peer reviews, actionable
// human checkpoints, persistent @mention chat composer during active approved work,
// blackboard contracts drawer, token-cache telemetry, and XSS-safe fenced code blocks.
const assert = require('node:assert/strict');
const {scenario} = require('./dashboard_ui_smoke.cjs');

const nodes = app => app.elements.get('view').descendants();
const findAria = (app, label) => nodes(app).find(n => n['aria-label'] === label);
const button = (app, text) => nodes(app).find(n => n.tagName === 'button' && n.textContent === text);

const nineModelCatalog = {
  items: [
    {agentId: 'codex', displayName: 'Codex', nativeHost: 'codex', registered: true},
    {agentId: 'neon', displayName: 'Neon', nativeHost: 'gemini', family: 'gemini', registered: true},
    {agentId: 'astra', displayName: 'Astra', nativeHost: 'codex', family: 'openai', registered: true},
    {agentId: 'opus', displayName: 'Opus', nativeHost: 'claude', family: 'claude', registered: true},
    {agentId: 'carbon', displayName: 'Carbon', nativeHost: 'antigravity', registered: true},
    {agentId: 'sonnet', displayName: 'Sonnet', nativeHost: 'claude', registered: true},
    {agentId: 'agy', displayName: 'AGY', nativeHost: 'agy', registered: true},
    {agentId: 'gemini', displayName: 'Gemini', nativeHost: 'gemini', registered: true},
    {agentId: 'claude', displayName: 'Claude', nativeHost: 'claude', registered: true}
  ],
  maxCalls: 20,
  outputCap: 1024
};

(async () => {
  // 1. 4+ models (up to 8) on start-huddle + workspaceMode & leader selection
  const startDefault = await scenario('#project/one/start-huddle', true, {participantCatalog: nineModelCatalog});
  assert.equal(startDefault.calls.filter(c => c.options.method && c.options.method !== 'GET').length, 0, 'Zero automatic mutations on page open');
  assert(nodes(startDefault).some(n => n.tagName === 'legend' && n.textContent === 'Choose 2 to 8 participants'));

  const defaultForm = nodes(startDefault).find(n => n.tagName === 'form');
  const defaultGoal = defaultForm.descendants().find(n => n.tagName === 'textarea');
  const defaultChecks = defaultForm.descendants().filter(n => n.tagName === 'input' && n.type === 'checkbox');
  defaultGoal.value = 'Default 4-model architecture review';
  // Select 4 models: codex, neon, astra, opus
  for (let i = 0; i < 4; i++) {
    defaultChecks[i].checked = true;
    defaultChecks[i].onchange();
  }
  assert.equal(defaultChecks[4].disabled, false, '5th model remains selectable under 8-participant cap');

  // Verify 8-participant cap disables 9th checkbox
  for (let i = 4; i < 8; i++) {
    defaultChecks[i].checked = true;
    defaultChecks[i].onchange();
  }
  assert.equal(defaultChecks[8].disabled, true, '9th model is disabled once 8 participants are selected');
  const count = nodes(startDefault).find(n => n.className === 'participant-count');
  assert.equal(count.textContent, '8 selected · Limit reached');
  for (let i = 4; i < 8; i++) {
    defaultChecks[i].checked = false;
    defaultChecks[i].onchange();
  }
  assert.equal(defaultChecks[8].disabled, false);
  assert.equal(count.textContent, '4 selected');

  // Default workspaceMode ('auto') and leader ('') are omitted from POST /huddles body
  await defaultForm.onsubmit({preventDefault() {}});
  const defaultCreate = startDefault.calls.find(c => c.options.method === 'POST' && c.url.endsWith('/huddles'));
  assert(defaultCreate, 'Huddle creation POST should fire');
  const defaultBody = JSON.parse(defaultCreate.options.body);
  assert.deepEqual(defaultBody.agentIds, ['codex', 'neon', 'astra', 'opus']);
  assert(!('workspaceMode' in defaultBody), 'Default auto workspaceMode must not be added to POST body');
  assert(!('leaderAgentId' in defaultBody), 'Default auto leaderAgentId must not be added to POST body');

  // Explicit workspaceMode + leaderAgentId on start-huddle
  const startCustom = await scenario('#project/one/start-huddle', true, {participantCatalog: nineModelCatalog});
  const customForm = nodes(startCustom).find(n => n.tagName === 'form');
  customForm.descendants().find(n => n.tagName === 'textarea').value = 'Build distributed rate limiter in parallel worktrees';
  const customChecks = customForm.descendants().filter(n => n.tagName === 'input' && n.type === 'checkbox');
  for (let i = 0; i < 4; i++) {
    customChecks[i].checked = true;
    customChecks[i].onchange();
  }
  const modePicker = findAria(startCustom, 'Workspace mode');
  const leaderPicker = findAria(startCustom, 'Thread leader');
  assert(modePicker && leaderPicker, 'Workspace mode and Thread leader pickers must be rendered');
  assert(leaderPicker.options.some(o => o.value === 'opus' && o.textContent === 'Opus'));
  modePicker.value = 'worktree';
  modePicker.onchange();
  leaderPicker.value = 'opus';
  leaderPicker.onchange();
  await customForm.onsubmit({preventDefault() {}});
  const customCreate = startCustom.calls.find(c => c.options.method === 'POST' && c.url.endsWith('/huddles'));
  const customBody = JSON.parse(customCreate.options.body);
  assert.deepEqual(customBody.agentIds, ['codex', 'neon', 'astra', 'opus']);
  assert.equal(customBody.workspaceMode, 'worktree');
  assert.equal(customBody.leaderAgentId, 'opus');

  // 2. Unified Huddle Room: Leader Crown & 1-click override, Workspace Topology & Worktrees,
  //    Peer Review Card, Actionable Checkpoint Card, Live Composer, Blackboard & Telemetry
  const roomFixture = {
    workingFolder: 'C:/project/rate-limiter',
    participantCatalog: nineModelCatalog,
    blackboardEntries: {
      'api/rate-limiter-contract': {
        key: 'api/rate-limiter-contract',
        version: 2,
        authorId: 'opus',
        title: 'Rate Limiter Interface & Redis Lua Spec',
        contentType: 'text/markdown',
        byteLength: 148,
        updatedAtUtc: '2026-12-13T20:15:00Z',
        content: '## Sliding Window Contract\n- Key format: `rl:{tenant}:{window}`\n- Atomic Lua check <script>no-xss</script>'
      }
    },
    planning: {
      huddle: {
        huddleId: 'room-1',
        projectId: 'one',
        title: 'Distributed Rate Limiter',
        goal: 'Design and implement a Redis-backed sliding-window rate limiter across API and storage layers.',
        revision: 2,
        state: 'Approved',
        leaderAgentId: 'opus',
        workspaceMode: 'shared-leases',
        pathLeases: {
          neon: ['src/Storage/**'],
          astra: ['tests/Integration/**']
        },
        allRolesProposed: true,
        allAccepted: true,
        workAuthorized: true,
        participants: [
          {agentId: 'opus', role: 'Architect', contribution: 'Define blackboard contract and coordinate milestones.', acceptedRevision: 2, discussionCount: 2, remainingContributions: 16},
          {agentId: 'neon', role: 'Storage Engineer', contribution: 'Implement sliding-window Redis adapter.', acceptedRevision: 2, discussionCount: 3, remainingContributions: 15},
          {agentId: 'astra', role: 'Security Reviewer', contribution: 'Audit concurrency and edge-case tests.', acceptedRevision: 2, discussionCount: 2, remainingContributions: 16},
          {agentId: 'codex', role: 'CLI Integrator', contribution: 'Wire CLI benchmark harness.', acceptedRevision: 2, discussionCount: 1, remainingContributions: 17}
        ]
      },
      blackboard: [
        {
          key: 'api/rate-limiter-contract',
          version: 2,
          authorId: 'opus',
          title: 'Rate Limiter Interface & Redis Lua Spec',
          contentType: 'text/markdown',
          byteLength: 148,
          updatedAtUtc: '2026-12-13T20:15:00Z'
        }
      ],
      telemetry: {
        cachedReadTokens: 18400,
        uncachedInputTokens: 2600,
        cacheWriteTokens: 1200,
        outputTokens: 1450,
        cacheHitRatio: 0.876,
        blackboardEntries: 1,
        totalEvents: 5
      },
      workThreads: [
        {revision: 2, approvedBy: 'test-user', approvedAtUtc: '2026-12-13T20:10:00Z', progressCount: 1, active: true}
      ],
      events: [
        {
          sequence: 1,
          eventId: 'ev-suggest',
          revision: 2,
          actorKind: 'Agent',
          actorId: 'opus',
          kind: 'plan.role_suggested',
          message: 'Own the Redis Lua atomic script',
          dataJson: JSON.stringify({targetAgentId: 'neon', role: 'Storage Engineer', contribution: 'Own the Redis Lua atomic script'}),
          createdAtUtc: '2026-12-13T20:05:00Z'
        },
        {
          sequence: 2,
          eventId: 'ev-approved',
          revision: 2,
          actorKind: 'Owner',
          actorId: 'test-user',
          kind: 'work.approved',
          dataJson: JSON.stringify({approvalSource: 'manual-owner'}),
          createdAtUtc: '2026-12-13T20:10:00Z'
        },
        {
          sequence: 3,
          eventId: 'ev-bb',
          revision: 2,
          actorKind: 'Agent',
          actorId: 'opus',
          kind: 'blackboard.published',
          message: 'Rate Limiter Interface & Redis Lua Spec',
          dataJson: JSON.stringify({key: 'api/rate-limiter-contract', version: 2, title: 'Rate Limiter Interface & Redis Lua Spec'}),
          createdAtUtc: '2026-12-13T20:15:00Z'
        },
        {
          sequence: 4,
          eventId: 'ev-code',
          revision: 2,
          actorKind: 'Agent',
          actorId: 'neon',
          kind: 'work.progress',
          message: 'Drafted Lua check:\n```lua\nlocal current = redis.call("ZCARD", KEYS[1])\n-- <script>literal</script>\n```',
          dataJson: JSON.stringify({mentions: ['astra']}),
          createdAtUtc: '2026-12-13T20:18:00Z'
        },
        {
          sequence: 5,
          eventId: 'ev-review',
          revision: 2,
          actorKind: 'Agent',
          actorId: 'astra',
          kind: 'work.review',
          message: 'Verified atomic window eviction and clock-skew bounds.',
          dataJson: JSON.stringify({targetAgentId: 'neon', verdict: 'approved', mentions: ['neon'], artifactRef: 'api/rate-limiter-contract'}),
          createdAtUtc: '2026-12-13T20:20:00Z'
        },
        {
          sequence: 6,
          eventId: 'ev-cp-1',
          revision: 2,
          actorKind: 'Agent',
          actorId: 'neon',
          kind: 'work.checkpoint_requested',
          message: 'Should tenant burst quotas fall back to local memory if Redis is unreachable?',
          dataJson: JSON.stringify({proposedAction: 'Enable fail-open bounded in-memory token bucket fallback', status: 'pending', mentions: ['owner']}),
          createdAtUtc: '2026-12-13T20:22:00Z'
        },
        {
          sequence: 7,
          eventId: 'ev-cp-2',
          revision: 2,
          actorKind: 'Agent',
          actorId: 'astra',
          kind: 'work.checkpoint_requested',
          message: 'What max cap should apply to the local fallback bucket during Redis failover?',
          dataJson: JSON.stringify({proposedAction: 'Default to 500 req/min per tenant during failover', status: 'pending', mentions: ['owner']}),
          createdAtUtc: '2026-12-13T20:23:00Z'
        },
        {
          sequence: 8,
          eventId: 'ev-cp-default-provided',
          revision: 2,
          actorKind: 'Owner',
          actorId: 'test-user',
          kind: 'work.checkpoint_resolved',
          message: 'Guidance provided',
          dataJson: JSON.stringify({checkpointEventId: 'ev-cp-legacy', decision: 'guide', targetAgentId: 'codex', mentions: ['codex']}),
          createdAtUtc: '2026-12-13T20:23:30Z'
        }
      ]
    }
  };

  const room = await scenario('#project/one/huddle/room-1', true, roomFixture);
  assert.equal(room.calls.filter(c => c.options.method && c.options.method !== 'GET').length, 0, 'Opening Unified Huddle Room must make zero automatic writes');

  // Verify Agent terminals shortcut link
  assert(nodes(room).some(n => n.tagName === 'a' && n.href === '#sessions' && n.textContent === 'Agent terminals'));

  // Verify Leader Crown badge on Opus & path leases on Neon/Astra
  const participantRows = () => nodes(room).filter(n => n.className === 'planning-participant-row');
  assert.equal(participantRows().length, 4);
  const opusRow = participantRows().find(r => r.dataset.agentId === 'opus');
  const astraRow = participantRows().find(r => r.dataset.agentId === 'astra');
  const neonRow = participantRows().find(r => r.dataset.agentId === 'neon');
  assert.equal(opusRow.dataset.leader, 'true');
  const opusCrown = opusRow.children[0].descendants().find(n => n.className === 'leader-crown-badge');
  assert.equal(opusCrown.hidden, false);
  assert.equal(opusCrown.textContent, '👑 Leader');
  assert.equal(astraRow.children[0].descendants().find(n => n.className === 'leader-crown-badge').hidden, true);
  assert(neonRow.descendants().some(n => n.textContent === 'Path leases: src/Storage/**'));

  // Click Make leader on Astra -> 1-click crown override without resetting plan revision or revoking approval!
  const makeAstraLeader = astraRow.descendants().find(n => n.tagName === 'button' && n.textContent === 'Make leader');
  assert.equal(makeAstraLeader.hidden, false);
  assert.equal(opusRow.descendants().find(n => n.tagName === 'button' && n.textContent === 'Make leader').hidden, true);
  await makeAstraLeader.onclick();

  const leaderPut = room.calls.find(c => c.options.method === 'PUT' && c.url.endsWith('/leader'));
  assert(leaderPut, 'Make leader must send PUT .../leader');
  assert.equal(JSON.parse(leaderPut.options.body).leaderAgentId, 'astra');
  assert.equal(roomFixture.planning.huddle.revision, 2, 'Leader override must not reset plan revision');
  assert.equal(roomFixture.planning.huddle.state, 'Approved', 'Leader override must keep Approved state');
  assert.equal(roomFixture.planning.huddle.workAuthorized, true);
  assert.equal(astraRow.children[0].descendants().find(n => n.className === 'leader-crown-badge').hidden, false);
  assert.equal(opusRow.children[0].descendants().find(n => n.className === 'leader-crown-badge').hidden, true);

  // Verify Workspace Topology & Provision Git Worktrees
  assert(nodes(room).some(n => n.tagName === 'summary' && n.textContent === 'Workspace: Shared Folder + Path Leases'));
  const provisionBtn = button(room, 'Provision Git worktrees');
  assert(provisionBtn && !provisionBtn.hidden, 'Provision Git worktrees button is available when folder is configured');
  await provisionBtn.onclick();
  assert(room.calls.some(c => c.options.method === 'POST' && c.url.endsWith('/worktrees')));
  assert(nodes(room).some(n => n.tagName === 'summary' && n.textContent === 'Workspace: Git Worktrees'));
  assert(nodes(room).some(n => n.className === 'worktree-status-item' && n.textContent.includes('Neon · huddle/room-1/neon')));

  // 3. Verify Token Cache Telemetry & Collapsible Blackboard Contracts Viewer
  const telemetry = findAria(room, 'Token and cache telemetry');
  assert(telemetry && !telemetry.hidden, 'Telemetry strip must be visible');
  assert(telemetry.descendants().some(n => n.textContent === '⚡ Cache hit: 88%'));
  assert(telemetry.descendants().some(n => n.textContent.includes('18,400') || n.textContent.includes('18400')));
  assert(telemetry.descendants().some(n => n.textContent === 'Blackboard: 1 contract'));

  const bbDrawer = nodes(room).find(n => n.className === 'huddle-blackboard-drawer');
  assert(bbDrawer && !bbDrawer.hidden);
  assert.equal(bbDrawer.children[0].textContent, 'Blackboard Contracts (1)');
  assert(bbDrawer.descendants().some(n => n.textContent === '📄 api/rate-limiter-contract · Rate Limiter Interface & Redis Lua Spec · v2 by Opus'));
  const viewContractBtn = bbDrawer.descendants().find(n => n.tagName === 'button' && n.textContent === 'View contract');
  await viewContractBtn.onclick();
  assert(room.calls.some(c => c.url.endsWith('/blackboard/api%2Frate-limiter-contract')));
  const bbPre = bbDrawer.descendants().find(n => n.className === 'blackboard-entry-content');
  assert.equal(bbPre.hidden, false);
  assert(bbPre.textContent.includes('<script>no-xss</script>'));
  assert.equal(viewContractBtn.textContent, 'Hide contract');

  // 4. Verify Rich Directed Conversation Stream:
  //    - Role suggestion attribution
  //    - Blackboard publication card
  //    - Fenced code block rendered safely into <pre><code> with literal <script> text
  //    - Astra -> @Neon Peer Review Card (Approved verdict + artifactRef)
  //    - Neon -> @Owner Checkpoint Card + clicking 'Approve next step' without revoking Approved state
  const conversation = findAria(room, 'Conversation');
  assert(conversation.descendants().some(n => n.textContent.includes('Opus suggested role for Neon: Storage Engineer — Own the Redis Lua atomic script')));
  assert(conversation.descendants().some(n => n.textContent === '📄 Published blackboard contract: api/rate-limiter-contract (v2) — Rate Limiter Interface & Redis Lua Spec'));

  const codeBlock = conversation.descendants().find(n => n.tagName === 'pre' && n.className === 'transcript-code-block');
  assert(codeBlock, 'Fenced code block must render into <pre>');
  const codeNode = codeBlock.children[0];
  assert.equal(codeNode.tagName, 'code');
  assert.equal(codeNode.dataset.lang, 'lua');
  assert(codeNode.textContent.includes('-- <script>literal</script>'));
  assert.equal(conversation.descendants().filter(n => ['textarea', 'input', 'details', 'script'].includes(n.tagName)).length, 0, 'Conversation region must never contain form inputs, details, or script elements');

  // Peer Review Card: Astra -> @Neon
  const reviewCard = conversation.descendants().find(n => n.className === 'transcript-card transcript-review-card');
  assert(reviewCard, 'Peer review card must render');
  assert(reviewCard.descendants().some(n => n.textContent === 'Astra → @Neon'));
  const verdictPill = reviewCard.descendants().find(n => n.className === 'tag review-verdict-tag');
  assert.equal(verdictPill.textContent, 'Approved');
  assert.equal(verdictPill.dataset.tone, 'positive');
  assert(reviewCard.descendants().some(n => n.tagName === 'code' && n.textContent === 'api/rate-limiter-contract'));

  // Checkpoint Card 1: Neon -> @Owner (Approve next step)
  const cpCards = conversation.descendants().filter(n => n.className === 'transcript-card transcript-checkpoint-card');
  assert.equal(cpCards.length, 2, 'Both checkpoint cards must render');
  const cpCard = cpCards[0];
  assert(cpCard.descendants().some(n => n.textContent === 'Neon → @Owner'));
  assert(cpCard.descendants().some(n => n.textContent === 'Enable fail-open bounded in-memory token bucket fallback'));

  // Verify default 'Guidance provided' message from .NET/Python renders cleanly without duplicating text
  const defaultResolved = conversation.descendants().find(n => n.className === 'transcript-notice transcript-checkpoint-resolved');
  assert(defaultResolved.descendants().some(n => n.textContent === '✓ Guidance provided'));
  assert(!defaultResolved.descendants().some(n => n.textContent === 'Guidance provided'), 'Default Guidance provided placeholder is not duplicated beside badge');

  // Click 'Approve next step' on the first checkpoint card
  const approveNextBtn = cpCard.descendants().find(n => n.tagName === 'button' && n.textContent === 'Approve next step');
  assert.equal(approveNextBtn.hidden, false);
  await approveNextBtn.onclick();

  const cpPost = room.calls.find(c => c.options.method === 'POST' && c.url.endsWith('/checkpoints/ev-cp-1/resolve'));
  assert(cpPost, 'Approve next step must POST .../checkpoints/ev-cp-1/resolve');
  assert.equal(JSON.parse(cpPost.options.body).decision, 'approve');
  assert.equal(approveNextBtn.hidden, true, 'Resolved checkpoint hides Approve next step button');
  assert(conversation.descendants().some(n => n.textContent === '✓ Checkpoint approved'));
  assert.equal(roomFixture.planning.huddle.state, 'Approved', 'Resolving checkpoint must keep Approved state intact');
  assert.equal(roomFixture.planning.huddle.workAuthorized, true);

  // Checkpoint Card 2: Astra -> @Owner ('Reply with guidance' -> 'Send guidance' -> resolves checkpoint with decision: 'guide')
  const cpCard2 = cpCards[1];
  const guideBtn2 = cpCard2.descendants().find(n => n.tagName === 'button' && n.textContent === 'Reply with guidance');
  const approveNextBtn2 = cpCard2.descendants().find(n => n.tagName === 'button' && n.textContent === 'Approve next step');
  const composerInput = findAria(room, 'Message participants');
  assert(composerInput, 'Persistent live composer input must be present during Approved state');
  guideBtn2.onclick();
  assert.equal(composerInput.value, '@astra ', 'Reply with guidance pre-populates @<actorId> when empty');
  const sendGuidanceBtn = button(room, 'Send guidance');
  assert(sendGuidanceBtn, 'Composer submit button switches to Send guidance when guiding a checkpoint');
  composerInput.value = '@astra Cap local failover bucket to 250 req/min per tenant';
  composerInput.oninput();
  await sendGuidanceBtn.onclick();

  const cpGuidePost = room.calls.find(c => c.options.method === 'POST' && c.url.endsWith('/checkpoints/ev-cp-2/resolve'));
  assert(cpGuidePost, 'Send guidance must POST .../checkpoints/ev-cp-2/resolve');
  const cpGuideBody = JSON.parse(cpGuidePost.options.body);
  assert.equal(cpGuideBody.decision, 'guide');
  assert.equal(cpGuideBody.note, '@astra Cap local failover bucket to 250 req/min per tenant');
  assert(cpGuideBody.requestId);
  assert.equal(approveNextBtn2.hidden, true, 'Guided checkpoint transitions to resolved and hides Approve next step');
  assert.equal(guideBtn2.hidden, true, 'Guided checkpoint hides Reply with guidance');
  assert(cpCard2.descendants().some(n => n.textContent === '✓ Guidance provided'));
  assert(conversation.descendants().some(n => n.textContent === '@astra Cap local failover bucket to 250 req/min per tenant'));
  assert.equal(composerInput.value, '', 'Composer clears after sending checkpoint guidance');
  assert(button(room, 'Send message'), 'Composer returns to normal Send message mode after guidance resolves');

  // 5. Send a live owner @mention message during active approved work without revoking approval!
  composerInput.value = '';
  composerInput.oninput();
  const neonChip = nodes(room).find(n => n.tagName === 'button' && n.textContent === '@Neon');
  assert(neonChip, 'Quick @Neon mention chip must be rendered');
  neonChip.onclick();
  assert.equal(composerInput.value, '@neon ');
  composerInput.value = '@neon Proceed with sliding-window rate limiter';
  composerInput.oninput();

  const sendBtn = button(room, 'Send message');
  assert.equal(sendBtn.disabled, false);
  await sendBtn.onclick();

  const msgPost = room.calls.find(c => c.options.method === 'POST' && c.url.endsWith('/messages'));
  assert(msgPost, 'Composer must POST .../messages');
  const msgBody = JSON.parse(msgPost.options.body);
  assert.equal(msgBody.message, '@neon Proceed with sliding-window rate limiter');
  assert(msgBody.requestId, 'Message POST must carry an idempotency requestId');
  assert.equal(composerInput.value, '', 'Composer input clears after send');
  assert.equal(sendBtn.disabled, true, 'No empty messages');
  assert.equal(roomFixture.planning.huddle.state, 'Approved', 'Live owner message must never revoke Approved state');
  assert.equal(roomFixture.planning.huddle.workAuthorized, true, 'Live owner message must keep workAuthorized true');
  assert.equal(roomFixture.planning.huddle.revision, 2, 'Live owner message must not bump plan revision');
  assert.equal(nodes(room).find(n => n.className === 'plan-decision-summary').textContent, 'You approved this plan.');

  // Verify owner message rendered with 'You' badge and '→ @Neon' target pill
  assert(conversation.descendants().some(n => n.className === 'transcript-actor-owner' && n.textContent === 'You'));
  assert(conversation.descendants().some(n => n.className === 'mention-pill' && n.textContent === '→ @Neon'));
  assert(conversation.descendants().some(n => n.textContent === '@neon Proceed with sliding-window rate limiter'));

  // Type a second draft before the first request and refresh finish.
  composerInput.value = 'First message';
  composerInput.oninput();
  const sending = sendBtn.onclick();
  assert.equal(sendBtn.textContent, 'Sending…');
  assert.equal(sendBtn.disabled, true);
  composerInput.value = 'Next draft';
  composerInput.oninput();
  await sending;
  assert.equal(composerInput.value, 'Next draft');
  assert.equal(sendBtn.disabled, false);
  assert.equal(sendBtn.textContent, 'Send message');

  // A transient read failure should recover without replaying the successful POST.
  const snapshot = roomFixture.planning;
  const writes = () => room.calls.filter(c => c.options.method === 'POST').length;
  const before = writes();
  const lastPoll = () => room.timers.filter(fn => fn.name === 'poll').at(-1);
  const poll = lastPoll();
  const pending = room.timers.length;
  Object.defineProperty(roomFixture, 'planning', {configurable: true, get() { throw new Error('Offline'); }});
  await poll();
  const warning = nodes(room).find(n => n.className === 'room-refresh-warning');
  assert.equal(warning.hidden, false);
  assert(room.timers.slice(pending).includes(poll), 'A failed poll schedules another read');
  Object.defineProperty(roomFixture, 'planning', {value: snapshot, writable: true});
  await lastPoll()();
  assert.equal(warning.hidden, true);
  assert.equal(writes(), before);
  assert.equal(composerInput.value, 'Next draft');

  console.log('Passed Unified Huddle Room UI smoke: 4-to-8 multi-model setup, workspaceMode & leader pickers, leader crown & 1-click override, git worktree provisioning, Astra -> @Neon peer review card, Neon -> @Owner checkpoint card approval, live @mention chat during approved work, blackboard contracts viewer, token cache telemetry, and safe fenced code blocks.');
})().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
