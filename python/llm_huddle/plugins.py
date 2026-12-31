"""Read-only lookups in the owner's other services: Git status, issues, and link pickers for Slack and Google Drive.

Keys come from the environment and stay in this process. Nothing is written there, and agents never see a key."""

import asyncio
import base64
import hashlib
from http.server import BaseHTTPRequestHandler, HTTPServer
import os
from pathlib import Path
import re
import secrets
import ssl
import subprocess
import threading
import time
from urllib.parse import parse_qs, urlencode, urlsplit

import httpx

from .storage import Conflict
from .worktrees import run_git

SECRET = ("_SECRET", "_TOKEN", "_KEY")
FAILED = (httpx.HTTPError, KeyError, TypeError, ValueError)


class Unavailable(Exception):
    """The other service did not answer as expected."""


def setting(name):
    value = os.environ.get("HUDDLE_" + name, "").strip()
    if name.endswith(SECRET):
        os.environ.pop("HUDDLE_" + name, None)
    return value


def client():
    return httpx.AsyncClient(timeout=12, follow_redirects=False)


class Plugins:
    def __init__(self):
        def plugin(name, scope, key, resource, setup, example):
            return dict(name=name, scope=scope, key=setting(key), resource=setting(resource), setup=setup, example=example)

        self.items = [
            plugin(
                "GitHub", "Read issue or PR", "GITHUB_TOKEN", "GITHUB_REPO",
                "HUDDLE_GITHUB_TOKEN and HUDDLE_GITHUB_REPO (owner/repo)", "Issue or PR number",
            ),
            plugin(
                "Linear", "Read issue", "LINEAR_KEY", "LINEAR_TEAM", "HUDDLE_LINEAR_KEY and HUDDLE_LINEAR_TEAM (team key)",
                "Team key and number, e.g. ENG-42",
            ),
            plugin(
                "Sentry", "Read issue", "SENTRY_TOKEN", "SENTRY_ORG", "HUDDLE_SENTRY_TOKEN and HUDDLE_SENTRY_ORG (slug)",
                "Numeric issue ID",
            ),
        ]

    def list(self):
        return [
            dict(
                name=p["name"], scope=p["scope"], configured=bool(p["key"] and p["resource"]), setup=p["setup"],
                example=p["example"], resource=p["resource"] if p["key"] and p["resource"] else None,
            )
            for p in self.items
        ]

    async def read(self, name, reference, folder):
        if name == "Git":
            return await asyncio.to_thread(git_status, folder)
        plugin = next((p for p in self.items if p["name"] == name), None)
        if not plugin:
            raise LookupError("Unknown plugin.")
        if not plugin["key"] or not plugin["resource"]:
            raise Conflict(f"Configure {plugin['setup']} and restart Huddle.")
        return await read_issue(plugin, (reference or "").strip())


async def read_issue(p, reference):
    name, scope, number = p["name"], p["resource"], re.fullmatch(r"[1-9][0-9]{0,18}", reference)
    headers, method, body = {"User-Agent": "llm-huddle/1.0", "Accept": "application/json"}, "GET", None
    headers["Authorization"] = p["key"] if name == "Linear" else "Bearer " + p["key"]
    if name == "GitHub" and number and re.fullmatch(r"[\w-]+/[\w-][\w.-]*", scope):
        url = f"https://api.github.com/repos/{scope}/issues/{reference}"
    elif name == "Sentry" and number and re.fullmatch(r"[a-zA-Z0-9_-]+", scope):
        url = f"https://sentry.io/api/0/organizations/{scope}/issues/{reference}/"
    elif (
        name == "Linear"
        and re.fullmatch(r"[A-Z][A-Z0-9]{0,24}-[1-9][0-9]{0,12}", reference)
        and reference.split("-")[0].lower() == scope.lower()
    ):
        url, method = "https://api.linear.app/graphql", "POST"
        query = "query Lookup($id: String!) { issue(id: $id) { identifier title state { name } team { key } } }"
        body = dict(query=query, variables=dict(id=reference))
    else:
        raise ValueError(f"Check your configured resource and enter {p['example']}.")
    try:
        async with client() as http:
            response = await http.request(method, url, headers=headers, json=body)
        if not response.is_success:
            raise Unavailable(f"{name} returned HTTP {response.status_code}. Check access and ID.")
        item = response.json()
        if name == "Linear":
            item = item["data"]["issue"]
            if item["team"]["key"].lower() != scope.lower():
                raise LookupError("Issue not found.")
        state = item["status"] if name == "Sentry" else item["state"]["name"] if name == "Linear" else item["state"]
        return dict(summary=f"{name} · {scope} · {reference} · {state}\n{(item['title'] or '')[:500]}")
    except FAILED:
        raise Unavailable("Read failed. Check the resource, permission and provider availability.") from None


def git_status(folder):
    if not folder or not (Path(folder) / ".git").exists():
        raise ValueError("Set the project working folder to a Git repository root.")
    command = "--no-optional-locks -c core.fsmonitor=false status --porcelain=v1 --branch --untracked-files=normal --ignore-submodules=all"
    try:
        done = run_git(folder, *command.split(), timeout=10)
    except (OSError, subprocess.TimeoutExpired):
        raise Unavailable("Read failed. Check the resource, permission and provider availability.") from None
    if done.returncode:
        raise Conflict("Git could not read this working folder. Check repository ownership and access.")
    lines = [line for line in done.stdout.splitlines() if len(line) > 1]
    changes = sum(not line.startswith("##") for line in lines)
    conflicts = sum(line[:2] in ("DD", "AU", "UD", "UA", "DU", "AA", "UU") for line in lines)
    more = "\nShowing the first 100 paths." if changes > 100 else ""
    return dict(summary=f"{changes} changed · {conflicts} conflicts\n" + "\n".join(lines[:101]) + more)


class Links:
    """Link pickers for Slack and Google Drive. A sign-in lasts at most an hour and is kept in memory only."""

    COOKIE = "huddle_link_session"

    def __init__(self):
        def provider(name, port, scope, authorize, exchange, prefix):
            origin = ("https" if name == "Slack" else "http") + f"://localhost:{port}"
            return dict(
                name=name, callback=origin + "/callback", scope=scope, authorize=authorize, exchange=exchange,
                id=setting(prefix + "_CLIENT_ID"), secret=setting(prefix + "_CLIENT_SECRET"),
            )

        self.providers = {
            p["name"]: p
            for p in (
                provider(
                    "Slack", 5181, "search:read", "https://slack.com/oauth/v2/authorize", "https://slack.com/api/oauth.v2.access",
                    "SLACK",
                ),
                provider(
                    "Drive", 5182, "https://www.googleapis.com/auth/drive.metadata.readonly",
                    "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token", "GOOGLE",
                ),
            )
        }
        self.grants, self.pending = {}, {}

    def grant(self, session, name):
        token, expires = self.grants.get((session, name), (None, 0))
        return token if expires > time.time() else None

    def list(self, session):
        return [
            dict(
                name=p["name"], configured=bool(p["id"] and p["secret"]), callback=p["callback"], scope=p["scope"],
                connected=bool(self.grant(session, p["name"])), pending=(session, p["name"]) in self.pending,
            )
            for p in self.providers.values()
        ]

    def disconnect(self, session, name):
        if stop := self.pending.pop((session, name), None):
            stop.set()
        self.grants.pop((session, name), None)
        return dict(disconnected=True)

    def connect(self, session, name):
        p, key = self.providers.get(name), (session, name)
        if not p or not p["id"] or not p["secret"]:
            raise ValueError("Configure OAuth credentials first.")
        if key in self.pending:
            raise Conflict("Finish or cancel the pending connection first.")
        state, verifier, stop, links = secrets.token_urlsafe(32), secrets.token_urlsafe(48), threading.Event(), self
        fields = dict(client_id=p["id"], redirect_uri=p["callback"], state=state, response_type="code")
        fields["user_scope" if name == "Slack" else "scope"] = p["scope"]
        if name == "Drive":
            challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode()
            fields.update(code_challenge=challenge, code_challenge_method="S256")
        place = urlsplit(p["callback"])

        class Callback(BaseHTTPRequestHandler):
            def do_GET(self):
                asked = urlsplit(self.path)
                query = parse_qs(asked.query)
                right = query.get("state", [""])[0].encode() == state.encode() and self.headers.get("Host") == place.netloc
                text = "Connection declined or unsuccessful. Return to Huddle and check the OAuth app."
                if asked.path != "/callback" or not right or stop.is_set():
                    return self.reply(400, "")
                try:
                    if code := query.get("code", [""])[0]:
                        grant = exchange(p, code, verifier)
                        if not stop.is_set():
                            links.grants[key] = grant
                            text = "Connected. Close this tab and return to Huddle."
                except FAILED:
                    pass
                self.reply(200, text)
                stop.set()

            def reply(self, status, text):
                self.send_response(status)
                for header in (("Cache-Control", "no-store"), ("Referrer-Policy", "no-referrer"), ("Content-Type", "text/plain")):
                    self.send_header(*header)
                self.end_headers()
                self.wfile.write(text.encode())

            def log_message(self, *_):
                pass  # The address holds the code.

        # A listener of its own keeps traffic from other sites away from the dashboard.
        try:
            server = HTTPServer(("127.0.0.1", place.port), Callback)
            if name == "Slack":
                files = os.environ["HUDDLE_LOCALHOST_CERT"], os.environ["HUDDLE_LOCALHOST_CERT_KEY"]
                context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
                context.load_cert_chain(*files)
                server.socket = context.wrap_socket(server.socket, server_side=True)
        except (OSError, KeyError):
            hint = " and the certificate files in HUDDLE_LOCALHOST_CERT and HUDDLE_LOCALHOST_CERT_KEY" if name == "Slack" else ""
            raise Conflict(f"Cannot open {p['callback']}. Check that the port is free{hint}.") from None
        self.pending[key], server.timeout = stop, 0.5

        def wait():
            end = time.monotonic() + 300
            with server:
                while not stop.is_set() and time.monotonic() < end:
                    server.handle_request()
            stop.set()
            if links.pending.get(key) is stop:
                del links.pending[key]

        threading.Thread(target=wait, daemon=True).start()
        return dict(url=p["authorize"] + "?" + urlencode(fields))

    async def search(self, session, name, query):
        token, query = self.grant(session, name), (query or "").strip()
        if not token:
            raise Conflict("Reconnect this provider first.")
        if not 1 <= len(query) <= 160:
            raise ValueError("Use 1–160 characters.")
        slack = name == "Slack"
        url, params = "https://slack.com/api/search.messages", dict(count="10", query=query)
        if not slack:
            url, name_part = "https://www.googleapis.com/drive/v3/files", query.replace("\\", "\\\\").replace("'", "\\'")
            params = dict(
                q=f"trashed = false and name contains '{name_part}'", pageSize="10", fields="files(name,webViewLink)",
                supportsAllDrives="true", includeItemsFromAllDrives="true",
            )
        try:
            async with client() as http:
                response = await http.get(url, params=params, headers={"Authorization": "Bearer " + token})
            response.raise_for_status()
            found = response.json()
            hits, items = found["messages"]["matches"] if slack else found["files"], []
            for hit in hits:
                link = urlsplit(hit.get("permalink" if slack else "webViewLink") or "")
                host = link.netloc.lower()
                if link.scheme == "https" and (host.endswith(".slack.com") if slack else host in ("drive.google.com", "docs.google.com")):
                    items.append(dict(title=(hit["text" if slack else "name"] or "")[:140], url=link.geturl()))
            return dict(items=items)
        except FAILED:
            raise Unavailable("Search failed. Check account permissions or reconnect.") from None


def exchange(p, code, verifier):
    form = dict(
        code=code, client_id=p["id"], client_secret=p["secret"], redirect_uri=p["callback"], grant_type="authorization_code"
    )
    if p["name"] == "Drive":
        form["code_verifier"] = verifier
    response = httpx.post(p["exchange"], data=form, timeout=12)
    response.raise_for_status()
    result = response.json()
    result = result["authed_user"] if p["name"] == "Slack" else result
    if not result["access_token"]:
        raise ValueError
    return result["access_token"], time.time() + max(0, min(3600, int(result.get("expires_in", 3600))))
