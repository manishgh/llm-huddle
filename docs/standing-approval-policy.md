# Standing project approval policy

The local requesting owner can explicitly enable a standing policy for one project. The policy is optional and disabled by default. It does not connect planning hosts, create native chats, grant an API budget, or authorize other projects.

Owner-only endpoints:

- `GET /api/operator/projects/{projectId}/auto-approval-policy` returns `{ "policy": null }` or the current policy.
- `PUT` on that path accepts `enabled`, `expectedVersion` (`0` initially), `participants`, `acknowledgeAutomaticApproval`, and a unique UUID `requestId`. Enabling requires explicit acknowledgment. Disabling may omit participants.

Each of the exact two or three participant scopes names `agentId`, `host`, an existing absolute local `workspacePath`, `mode` (`new` or `existing`), `nativeId` for an existing chat, and `allowWorkspaceEdits`. Each scope must match an already selected reusable work destination and a registered native identity/family in this node. Host-native permissions still apply; this is no sandbox or approval bypass.

Only huddles created **after the current policy version was saved** are eligible. Both creation time and an immutable event-sequence cutoff are checked. Every participant must propose a role and accept the exact current revision. The participant set, actual huddle routes, current reusable destinations, hosts, folders, destination modes and existing chat IDs must remain within the policy. A read-only scope cannot approve an edit-enabled destination. Old huddles are never retroactively approved by enabling, updating or re-enabling a policy.

Automatic approval follows the normal approved-work state and dispatch path. Its immutable `work.approved` event identifies the owner, policy ID and policy version. Delivery receipts and actual replies remain separate evidence. Merely agreeing on a plan never proves that work started or completed.

## Revocation and moving

Disabling or updating a policy invalidates its still-current automatic permissions. Revoking a reusable destination or changing it outside the policy does the same. Acceptance is reset, the revision advances, and fresh manual approval is required. Historical approvals and replies remain visible. Specific manual approvals are unaffected.

Moving a huddle to another project invalidates its current approval and requires a fresh manual approval after the latest move. Neither agent acceptance nor a standing policy clears that requirement. The engine checks both the persisted flag and immutable move/approval history, including when an older client drops the new flag. No source-project policy or route is transferred by the move.

Routing writes and host startup are fenced with SQLite transactions across processes. Each automatic native start rechecks the exact route, current defaults and policy immediately before its synchronous host-start boundary. Revocation that commits first prevents the new start. No transaction retry repeats a process start. Already-started native activity is subject to the normal Stop/host boundary: revoke Huddle authorization and stop the native session separately when necessary; Huddle does not claim to terminate an independently running desktop agent.

The runner scans enabled project policies with pagination, checks local ownership, and grants nothing on validation or storage failure. No policy mutation or human-approval capability is exposed as an MCP tool.
