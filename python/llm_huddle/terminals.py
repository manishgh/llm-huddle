"""Keeps agent terminals open while Huddle restarts: a process of its own owns them, and only this user can reach it."""

import asyncio
from contextlib import suppress
import json
from multiprocessing.connection import Client, Listener
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile
import threading
import time

from .security import private_write
from .sessions import Sessions
from .storage import Conflict

# The .NET edition uses the same lock, so only one of them owns terminals in a workspace.
LOCK, ADDRESS, GRACE = "terminal-host.lock", "terminal-host.json", 5
ERRORS = dict(ValueError=ValueError, Conflict=Conflict, LookupError=LookupError, KeyError=LookupError, TypeError=ValueError)


class HostGone(Exception):
    pass


def hold(state):
    """Held for as long as the process owns the terminals. None when another process holds it."""
    try:
        file = open(state / LOCK, "a+b")
        if os.name != "nt":
            import fcntl

            fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
        else:
            import msvcrt

            msvcrt.locking(file.fileno(), msvcrt.LK_NBLCK, 1)
        return file
    except OSError:
        return None


async def host(store):
    """Serves until no terminal is running and no server is connected."""
    if hasattr(os, "setsid"):
        import signal

        for name in ("SIGHUP", "SIGINT"):
            signal.signal(getattr(signal, name), signal.SIG_IGN)
    held = next((lock for lock in (hold(store.state) or time.sleep(0.1) for _ in range(20)) if lock), None)
    if not held:
        return
    sessions, loop, done = Sessions(store), asyncio.get_running_loop(), asyncio.Event()
    name = "llm-huddle-terminals-" + secrets.token_hex(12)
    key, folder = secrets.token_bytes(32), None
    if os.name == "nt":
        address = "\\\\.\\pipe\\" + name
    else:
        folder = tempfile.mkdtemp(prefix="llm-huddle-")
        address = folder + "/terminals"
    listener, connected = Listener(address, authkey=key), set()

    async def run(op, args, more):
        if op == "history":
            return sessions.history
        if op == "act":
            return await sessions.act(*args)
        if op == "shutdown":
            count = len(sessions.live)
            await sessions.close()
            loop.call_later(0.2, done.set)
            return count
        return getattr(sessions, op)(*args, **more)

    def serve(connection):
        with suppress(EOFError, OSError), connection:
            while True:
                op, args, more = connection.recv()
                try:
                    reply = True, asyncio.run_coroutine_threadsafe(run(op, args, more), loop).result()
                except Exception as exc:
                    reply = False, (type(exc).__name__, str(exc.args[0]) if exc.args else "")
                connection.send(reply)
        connected.discard(connection)

    def accept():
        while True:
            try:
                connection = listener.accept()
            except Exception:  # A caller without the key, or the end of the process.
                if done.is_set():
                    return
                continue
            connected.add(connection)
            threading.Thread(target=serve, args=(connection,), daemon=True).start()

    threading.Thread(target=accept, daemon=True).start()
    private_write(store.state / ADDRESS, json.dumps(dict(address=address, key=key.hex())))
    idle = time.monotonic()
    while not done.is_set():
        with suppress(TimeoutError):
            await asyncio.wait_for(done.wait(), 1)
        if connected or sessions.live:
            idle = time.monotonic()
        elif time.monotonic() - idle > GRACE:
            done.set()
    (store.state / ADDRESS).unlink(missing_ok=True)
    held.close()
    if folder:
        with suppress(OSError):
            os.unlink(address)
            os.rmdir(folder)


def reach(state):
    """A connection to the running terminal process, or None."""
    try:
        saved = json.loads((state / ADDRESS).read_text())
        return Client(saved["address"], authkey=bytes.fromhex(saved["key"]))
    except (OSError, ValueError, KeyError, EOFError):
        return None
    except Exception:  # The address now belongs to another process.
        return None


class Terminals:
    """The same calls as `Sessions`, made in the terminal process once there is one."""

    def __init__(self, store):
        self.store, self.lock, self.start_lock = store, threading.Lock(), threading.Lock()
        self.connection = reach(store.state)
        self.local = Sessions(store, observe=self.connection is None)
        self.providers = self.local.providers

    def launch(self):
        with self.start_lock:
            if self.connection:
                return
            quiet = dict(stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, cwd=Path.home())
            if os.name == "nt":
                quiet["creationflags"] = subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP
            else:
                quiet["start_new_session"] = True
            process = subprocess.Popen(
                [sys.executable, "-m", "llm_huddle", "terminal-host", "--workspace", str(self.store.workspace)], **quiet
            )
            end = time.monotonic() + 15
            while time.monotonic() < end:
                connection = reach(self.store.state)
                if connection:
                    self.connection = connection
                    return
                if process.poll() is not None:
                    break
                time.sleep(0.1)
            raise Conflict("Terminals of the .NET edition are still open. Run llm-huddle stop-terminals first.")

    @staticmethod
    def exchange(connection, op, args, more):
        try:
            connection.send((op, args, more))
            done, value = connection.recv()
        except (EOFError, OSError):
            raise HostGone from None
        if done:
            return value
        raise ERRORS.get(value[0], Conflict)(value[1] or "The terminal request failed.")

    def call(self, op, *args, **more):
        try:
            if op in ("start", "native"):
                self.launch()
            if not self.connection:
                raise HostGone
            if op in ("read", "get", "history"):
                with self.lock:
                    return self.exchange(self.connection, op, args, more)
            # A slow call must not hold up the output of other terminals.
            other = reach(self.store.state)
            if not other:
                raise HostGone
            with other:
                return self.exchange(other, op, args, more)
        except HostGone:
            if self.connection:
                self.connection = None
                self.local = Sessions(self.store)
            if op in ("start", "native"):
                raise Conflict("The terminal could not start.") from None
            if op == "act":
                raise Conflict("Terminal is closed.") from None
            return self.local.history if op == "history" else getattr(self.local, op)(*args, **more)

    @property
    def history(self):
        return self.call("history")

    def get(self, sid):
        return self.call("get", sid)

    def read(self, sid, after, limit):
        return self.call("read", sid, after, limit)

    def start(self, *args, **more):
        return self.call("start", *args, **more)

    def native(self, *args, **more):
        return self.call("native", *args, **more)

    async def act(self, sid, op, body):
        return await asyncio.to_thread(self.call, "act", sid, op, body)

    async def close(self):
        if self.connection:
            self.connection.close()


def terminals(store):
    config = store.state / "config.json"
    settings = json.loads(config.read_text(encoding="utf-8-sig")) if config.exists() else {}
    return Terminals(store) if settings.get("keepTerminalsRunning", True) else Sessions(store)


def stop_all(state):
    """Ends every terminal, and waits until the process has let go of the workspace."""
    connection, count = reach(state), 0
    if connection:
        with connection:
            count = Terminals.exchange(connection, "shutdown", (), {})
    for _ in range(100):
        held = hold(state)
        if held:
            held.close()
            return count
        time.sleep(0.1)
    raise Conflict("The terminals could not be stopped. Terminals of the .NET edition need its own stop-terminals command.")
