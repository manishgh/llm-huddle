"""Interactive owner commands using the same login and revision guards as the dashboard."""

from contextlib import suppress
from getpass import getpass
import json
import sys
from urllib.parse import quote
from uuid import uuid4

import httpx

from .connect import local_endpoint


def show(value):
    print(json.dumps(value, indent=2, ensure_ascii=True))


def resource(value):
    if not value or value in (".", "..") or "/" in value or "\\" in value:
        raise ValueError("Select an ID from the list.")
    return quote(value, safe="")


def session_command(call, cmd, arg):
    base = "/sessions"
    if cmd in ("providers", "list"):
        return call(base + ("/providers" if cmd == "providers" else ""))
    if cmd == "new":
        provider, _, name = arg.partition(" ")
        return call(base, dict(providerId=provider, name=name, requestId=uuid4().hex))
    if cmd == "stop":
        return call(base + "/" + resource(arg) + "/stop", dict(requestId=uuid4().hex))
    if cmd == "open":
        path = base + "/" + resource(arg)
        cursor = 0
        print("Enter a line to send it, press Enter to refresh, or type /back to detach.")
        while True:
            output = call(path + "/output?afterCursor=" + str(cursor))
            cursor = output["nextCursor"]
            print("".join(c for c in output["text"] if c in "\n\t" or c.isprintable()), end="", flush=True)
            if output["hasMore"]:
                continue
            if output["state"] not in ("Starting", "Running", "Stopping"):
                break
            line = input()
            if line == "/back":
                break
            if line:
                call(path + "/input", dict(input=line + "\r", requestId=uuid4().hex))
        return
    raise ValueError("Use providers, new PROVIDER NAME, list, open ID, stop ID or quit.")


def project_command(call, mode, base, cmd, arg):
    if mode == "huddles":
        path = base + "/huddles"
        if cmd == "list":
            return call(path)
        if cmd == "start":
            goal = input("Goal: ")
            agents = input("Participant IDs, separated by spaces: ").split()
            budget = float(input("Planning budget in USD [0]: ") or 0)
            return call(
                path, dict(goal=goal, agentIds=agents, planningBudgetUsd=budget, requestId=uuid4().hex)
            )
        if cmd in ("read", "approve", "request-changes", "stop"):
            thread = path + "/" + resource(arg)
            snapshot = call(thread)
            if cmd == "read":
                return snapshot
            h = snapshot["huddle"]
            show(dict(goal=h["goal"], revision=h["revision"], participants=h["participants"]))
            if input(f"{cmd} revision {h['revision']}? [y/N] ").lower() != "y":
                return
            body = dict(
                decision={"approve": "Approve", "request-changes": "RequestChanges", "stop": "Stop"}[cmd],
                expectedRevision=h["revision"],
                requestId=uuid4().hex,
            )
            if cmd != "approve":
                body["reason"] = input("Reason: ")
            return call(thread + "/decision", body)
        raise ValueError(
            "Use projects, use ID, participants, start, list, read ID, approve ID, request-changes ID, stop ID or quit."
        )
    path = base + "/chat-connections"
    if cmd in ("connections", "list"):
        return call(path)
    if cmd == "messages":
        return call(path + "/" + resource(arg) + "/messages")
    if cmd == "revoke" and input("Revoke this connection? [y/N] ").lower() == "y":
        return call(path + "/" + resource(arg) + "/revoke", {})
    if cmd == "connect":
        show(call("/connected-chats"))
        grant = dict(
            leftChatId=input("First chat ID: "),
            leftRole=input("First role: "),
            rightChatId=input("Second chat ID: "),
            rightRole=input("Second role: "),
            assignment=input("Assignment: "),
        )
        if input("Grant this connection? [y/N] ").lower() == "y":
            return call(path, grant)
        return
    raise ValueError("Use projects, use ID, connect, connections, messages ID, revoke ID or quit.")


def shell(mode, url):
    local_endpoint(url, "/")
    if not sys.stdin.isatty() or not sys.stdout.isatty():
        raise SystemExit("Open an interactive terminal.")
    origin = url.rstrip("/")
    with httpx.Client(
        base_url=origin, headers={"Origin": origin, "X-Huddle-Desktop": "1"}, trust_env=False, follow_redirects=False, timeout=30
    ) as client:

        def request(path, body=None):
            response = client.get(path) if body is None else client.post(path, json=body)
            response.raise_for_status()
            return response.json()

        def call(path, body=None):
            return request("/api/operator" + path, body)

        setup = request("/api/dashboard/setup")
        local_desktop = setup.get("localDesktop", False)
        if not local_desktop:
            if not setup["configured"]:
                raise SystemExit("Set the dashboard password first.")
            request("/api/dashboard/login", dict(password=getpass("Dashboard password: "), rememberMe=False))
        try:
            project = None
            if mode == "sessions":
                print("providers · new PROVIDER NAME · list · open ID · stop ID · quit")
            else:
                print("Choose a project with use ID. Type help for commands.")
                show(call("/projects"))
            while True:
                try:
                    line = input(mode + "> ").strip()
                    cmd, _, arg = line.partition(" ")
                    if cmd in ("quit", "exit"):
                        break
                    if not cmd:
                        continue
                    if mode == "sessions":
                        result = session_command(call, cmd, arg)
                    elif cmd == "projects":
                        result = call("/projects")
                    elif cmd == "use":
                        project = call("/projects/" + resource(arg))["projectId"]
                        result = project
                    elif cmd == "participants" and mode == "huddles":
                        result = call("/planning-participants")
                    elif project:
                        result = project_command(call, mode, "/projects/" + resource(project), cmd, arg)
                    else:
                        print("Choose a project with use ID.")
                        continue
                    if result is not None:
                        show(result)
                except (ValueError, httpx.HTTPStatusError) as err:
                    print(str(err), file=sys.stderr)
        except (EOFError, KeyboardInterrupt):
            pass
        finally:
            if not local_desktop:
                with suppress(httpx.HTTPError):
                    request("/api/dashboard/logout", {})
