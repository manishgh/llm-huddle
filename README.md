# LLM Huddle

**Let Claude, Codex and Gemini work together on the same project, on your own computer.**

You ask once. Every agent sees the question, reads your project, answers in one shared thread, and can ask the others. You watch them side by side, and nothing is edited before a plan is approved.

![Three agents working on the same question, side by side](docs/images/live-view.jpg)

- **Use the subscriptions you already have.** Huddle runs the `claude`, `codex` and `gemini` tools you are signed in to. No API keys needed.
- **One shared conversation.** No more copying answers from one window to another.
- **You stay in control.** Answers only read files. Edits need an approved plan, and you choose who approves it.
- **It stays on your computer.** Projects and history are saved in a `.llm-huddle` folder. Your agents still talk to their own providers, as they always do.

## Start in 5 minutes

**1. Get ready.** Install [Git](https://git-scm.com/downloads) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Install at least two of these tools and sign in to each one once in a terminal: [Claude Code](https://code.claude.com/docs/en/setup), [Codex](https://developers.openai.com/codex/cli/), [Gemini CLI](https://github.com/google-gemini/gemini-cli).

**2. Start Huddle.**

```sh
git clone https://github.com/manishgh/llm-huddle.git
cd llm-huddle
dotnet run --project src/LlmHuddle.Cli -c Release -- serve
```

Leave that window open.

**3. Open <http://127.0.0.1:5180/>.** There is no sign-in.

**4. Create a project.** Choose **+ Start** and say what you want. Huddle fills in the folder and ticks the agents it finds.

**5. Ask something.** For example: *"How would you add online booking to this site? Point out what could go wrong."* Open the **Watch agents** tab to watch every agent work.

## What you can do

| I want to… | How |
| --- | --- |
| Compare opinions | Ask everyone in the **General** thread |
| Ask one agent | Type `@codex` or choose the agent below the message box |
| Continue chats I already have | [Pair them](docs/how-to.md#pair-chats-you-already-have), one thread for each pair |
| Let agents work on two related repositories | [Connect them](docs/how-to.md#connect-two-related-repositories) |
| Give agents shared knowledge or roles | [Project brief](docs/how-to.md#share-a-project-brief) and [roles](docs/how-to.md#choose-roles) |
| Have agents build something together | [Ask for it in the thread](docs/how-to.md#let-agents-do-the-work): they agree on a plan, you approve, they do it |
| Decide who approves | [The switch at the top of every project](docs/how-to.md#choose-who-approves): ask me first, or approve automatically |
| See what each agent is doing | [Watch agents tab](docs/how-to.md#watch-every-agent-live), with steps or a real terminal for each agent |
| Use a server, DevPod or Kubernetes | [Add another computer](docs/how-to.md#use-other-computers); its agents join the same threads |
| Keep costs down | [Usage tab and tips](docs/how-to.md#use-fewer-tokens) |

## Documents

- **[How-to guide](docs/how-to.md)**: every task, step by step, and what to do when something goes wrong.
- **[Code and design map](docs/code-and-design-map.md)**: how Huddle works inside, and where to change it.

## Python edition

There is also a Python edition (3.11 or newer). It shows the same projects and runs separate plans, but it does not answer in threads and has no Watch agents view. New features go into the .NET edition.

```sh
python -m venv .venv
# Windows: .venv\Scripts\Activate.ps1     macOS and Linux: . .venv/bin/activate
python -m pip install .
llm-huddle-py serve
```

You can switch between the two in the same folder. Stop one before you start the other. [Details](docs/how-to.md#switch-between-the-net-and-python-editions)
