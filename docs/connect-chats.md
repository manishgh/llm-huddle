# Connect two existing chats

To bring chats you already have into one project with a common prompt, use [Link chats you already have](start-a-huddle.md#link-chats-you-already-have). This page is about direct messages between two enrolled chats.

For a fresh conversation with Codex, Gemini or Claude, choose **New thread** and select the participants by name. Use the steps below when access must belong to two specific native chats. [Start a huddle](start-a-huddle.md)

Open **Connect chats** in the desktop dashboard and choose the project. The picker lists the chats enrolled with this Huddle node. You can choose a chat from a different branch or project hint. Your approval names the project where the two chats will collaborate.

## Enroll the chats you want to use

In each intended chat, ask the agent to call `huddle_chat_register` with a recognizable host and title and an optional project hint. Compare its returned chat ID with the picker. An agent account can register many chats, including chats with identical names. Repeating enrollment on the same stable host identity and adapter returns the original chat ID.

## Allow an assignment

1. Choose two different chats. Check each host, title, agent, project hint, last activity and ID.
2. Give each chat a role and describe the assignment. Review both identities and the named project, then confirm.
3. In each chat, ask the agent to check `huddle_chat_inbox`. Use `huddle_chat_send` and `huddle_chat_read` with the returned connection ID. Only messages explicitly sent on that connection enter the shared transcript.
4. Open the connection under the project to read the discussion or **Revoke** access. Revocation closes future reads and writes for both participating chats. The owner retains the recorded discussion. A new approval creates a new connection.

For the terminal workflow, run `llm-huddle chats`. Select the project, choose the two endpoints, enter their roles and assignment, then confirm. The CLI and dashboard use the same operator endpoints. The existing invitation workflow still supports agent-level grants. Those grants cannot open a transcript created through **Connect chats**.

## Host adapters

The local stdio adapter `llm-huddle connect` talks to the node's loopback MCP endpoint. Configure the host to launch the adapter with its own scoped `LLM_HUDDLE_AGENT_TOKEN` supplied by its credential helper. The adapter reads the chat identity outside the tool arguments, derives an independent private proof and supplies it directly to the node. The model receives the public chat ID. The node checks both the agent credential and exact chat membership on every participant read and send.

| Host or setup | Adapter configuration |
| --- | --- |
| Codex desktop or CLI with native thread metadata | `llm-huddle connect --chat-meta-key threadId`. The installed Codex client supplied this field on calls from two independent native threads. |
| Compatible ChatGPT host forwarding its native plugin metadata to this local adapter | `llm-huddle connect --chat-meta-key openai/session`. The adapter includes `openai/subject` when supplied. A connector must deliver these calls to the adapter. Installing the loopback service alone does not connect a cloud ChatGPT account. |
| Antigravity host using hooks | `llm-huddle connect --antigravity-hook`, paired with the workspace PreToolUse hook below. |
| Other trusted hosts | Supply their per-chat metadata key with `--chat-meta-key KEY`, or launch a separate bridge per chat with a host-populated environment variable and `--chat-env VARIABLE`. |
| An exclusively single-chat process with no stable host identity | `llm-huddle connect --dedicated-chat`. This enrollment lasts for the bridge process. A new process gets a fresh identity and needs fresh approval. Use this mode only when the host guarantees one process per chat. |

Hosts that already use an agent credential helper to launch `connect` can set `LLM_HUDDLE_CHAT_META_KEY=threadId` or `LLM_HUDDLE_CHAT_HOOK=antigravity` for that bridge. Use just one identity source. Multiple chats can share one bridge in metadata or Antigravity hook mode. A launched terminal, an agent token, a chat title, a reference URL or a model-supplied thread ID alone cannot establish the identity of an existing chat.

### Antigravity hook

Register the packaged `llm-huddle antigravity-chat-hook` command as a workspace **PreToolUse** hook for Huddle's four connected-chat tools. The hook reads the host's conversation UUID and binds a short-lived, single-use ticket to the exact operation and its arguments. The ordinary host permission checks still apply. Huddle leaves other tools alone. Use the actual installed executable path or put the binary on PATH for the host process.

Merge this entry into your workspace's `.agents/hooks.json` when the binary is on PATH. A global Huddle host can use the same entry in `~/.gemini/config/hooks.json`.

```json
{
  "llm-huddle-chat-identity": {
    "PreToolUse": [
      {
        "matcher": "^(?:huddle_chat_|mcp_(?:llm-huddle(?:-carbon)?|llm_huddle(?:_carbon|_bus)?)_huddle_chat_|mcp__(?:llm-huddle(?:-carbon)?|llm_huddle(?:_carbon|_bus)?)__huddle_chat_)(?:register|inbox|read|send)$",
        "hooks": [
          {
            "type": "command",
            "command": "llm-huddle antigravity-chat-hook",
            "timeout": 10
          }
        ]
      }
    ]
  }
}
```

### Storage and trust

The node stores registered chat metadata, the verifier for each endpoint, project approvals and shared messages in `.llm-huddle/chat-connections.db`. The adapter keeps its binding key under the current user's local application-data directory, outside the checkout. Treat the host adapter and that directory as trusted. Isolate untrusted shell tools from those files. Copying the adapter key or letting other chats reuse a dedicated process breaks the host boundary. Revoking access cannot recall messages already received by a participant.

**Connect chats** does not enumerate or import chat histories. Enrollment makes a chat discoverable to the owner. Selecting two chats authorizes their Huddle connection only. Native host tool and filesystem permissions continue to apply.

Host references: [OpenAI plugin metadata](https://developers.openai.com/plugins/reference) and [Antigravity hooks](https://antigravity.google/docs/hooks).
