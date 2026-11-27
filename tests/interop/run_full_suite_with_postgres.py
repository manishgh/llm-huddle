#!/usr/bin/env python3
"""Run isolated full .NET and offline Python checks with a disposable PostgreSQL.

On Windows, downloads the pinned Zonky PostgreSQL 17.5 binary artifact if
--postgres-bin is omitted. Other platforms supply an existing PostgreSQL bin
directory. Passwords, credentials and database data are deleted after the run;
only diagnostic logs/TRX and a credential-free JSON summary are retained.
"""
import argparse
import ast
import hashlib
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import sys
import tarfile
import tempfile
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[2]
ARTIFACT = ("https://repo.maven.apache.org/maven2/io/zonky/test/postgres/"
            "embedded-postgres-binaries-windows-amd64/17.5.0/"
            "embedded-postgres-binaries-windows-amd64-17.5.0.jar")


def command(arguments, *, cwd, env, log, check=True):
    flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
    with open(log, "ab") as output:
        result = subprocess.run([str(value) for value in arguments], cwd=cwd, env=env,
                                stdout=output, stderr=subprocess.STDOUT, creationflags=flags)
    if check and result.returncode:
        raise RuntimeError("Command failed; see " + str(log))
    return result.returncode


def postgres_bin(directory):
    archive = directory / "postgres-binaries.jar"
    with urllib.request.urlopen(ARTIFACT, timeout=120) as response, archive.open("wb") as output:
        shutil.copyfileobj(response, output)
    for algorithm in ("sha256", "sha1"):
        try:
            with urllib.request.urlopen(ARTIFACT + "." + algorithm, timeout=30) as response:
                expected = response.read().decode("ascii").strip().split()[0].lower()
            actual = hashlib.new(algorithm, archive.read_bytes()).hexdigest()
            if actual != expected:
                raise RuntimeError("PostgreSQL artifact checksum mismatch")
            break
        except urllib.error.HTTPError as error:
            if error.code != 404:
                raise
    else:
        raise RuntimeError("PostgreSQL artifact checksum unavailable")
    with zipfile.ZipFile(archive) as jar:
        payloads = [name for name in jar.namelist() if name.endswith((".txz", ".tar.xz", ".tgz"))]
        if len(payloads) != 1:
            raise RuntimeError("Unexpected PostgreSQL binary archive layout")
        payload = directory / "postgres-payload.tar.xz"
        with jar.open(payloads[0]) as source, payload.open("wb") as output:
            shutil.copyfileobj(source, output)
    target = directory / "postgres"
    target.mkdir()
    with tarfile.open(payload) as bundle:
        for member in bundle.getmembers():
            path = (target / member.name).resolve()
            if not path.is_relative_to(target.resolve()) or member.issym() or member.islnk():
                raise RuntimeError("Unsafe PostgreSQL archive member")
            if member.isdir():
                path.mkdir(parents=True, exist_ok=True)
            elif member.isfile():
                path.parent.mkdir(parents=True, exist_ok=True)
                with bundle.extractfile(member) as source, path.open("wb") as output:
                    shutil.copyfileobj(source, output)
    candidates = list(target.rglob("pg_ctl.exe"))
    if len(candidates) != 1:
        raise RuntimeError("PostgreSQL pg_ctl executable not found")
    return candidates[0].parent


def source_check():
    files = [path for area in ("src", "tests", "tools") for path in (ROOT / area).rglob("*")
             if path.is_file() and not any(part in ("bin", "obj", "__pycache__") for part in path.relative_to(ROOT).parts)]
    python_count = 0
    for path in files:
        if path.suffix == ".py":
            ast.parse(path.read_text(encoding="utf-8-sig"), filename=str(path))
            python_count += 1
        if path.suffix in (".cs", ".csproj"):
            content = path.read_text(encoding="utf-8-sig")
            if any(old in content for old in ("Model" + "Relay", "model" + "-relay", "MODEL_" + "RELAY")):
                raise RuntimeError("Obsolete product identity in " + str(path.relative_to(ROOT)))
    return {"pythonParsed": python_count, "sourceIdentityCheck": "passed"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--postgres-bin", type=Path)
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--report-directory", type=Path, required=True)
    args = parser.parse_args()
    reports = args.report_directory.resolve()
    reports.mkdir(parents=True, exist_ok=True)
    summary = {"completed": False, "configuration": args.configuration, "credentialsRetained": False}
    exit_code = 1
    try:
        summary["source"] = source_check()
        with tempfile.TemporaryDirectory(prefix="llm-huddle-pg-validation-") as temporary:
            temporary = Path(temporary)
            workspace = temporary / "workspace"
            workspace.mkdir()
            environment = os.environ.copy()
            for name in list(environment):
                if name.startswith("LLM_HUDDLE_"):
                    environment.pop(name)
            environment["LLM_HUDDLE_CREDENTIALS_DIR"] = str(temporary / "credentials")
            environment["PYTHONDONTWRITEBYTECODE"] = "1"
            binaries = args.postgres_bin.resolve() if args.postgres_bin else (
                postgres_bin(temporary) if os.name == "nt" else Path(shutil.which("pg_ctl") or "").parent)
            suffix = ".exe" if os.name == "nt" else ""
            pg_ctl, initdb = binaries / ("pg_ctl" + suffix), binaries / ("initdb" + suffix)
            if not pg_ctl.is_file() or not initdb.is_file():
                raise RuntimeError("Supply --postgres-bin containing initdb and pg_ctl")
            with socket.socket() as listener:
                listener.bind(("127.0.0.1", 0))
                port = listener.getsockname()[1]
            password = secrets.token_hex(32)
            password_file = temporary / "postgres.password"
            password_file.write_text(password, encoding="utf-8")
            password_file.chmod(0o600)
            data = temporary / "data"
            log = reports / "postgres-control.log"
            command([initdb, "-D", data, "-U", "huddle_test", "--pwfile", password_file,
                     "--auth=scram-sha-256", "--encoding=UTF8", "--no-locale"], cwd=workspace, env=environment, log=log)
            started = False
            try:
                command([pg_ctl, "-D", data, "-l", temporary / "postgres-server.log", "-o",
                         "-h 127.0.0.1 -p " + str(port), "-w", "start"], cwd=workspace, env=environment, log=log)
                started = True
                environment["LLM_HUDDLE_TEST_POSTGRES"] = ("Host=127.0.0.1;Port=" + str(port)
                    + ";Database=postgres;Username=huddle_test;Password=" + password)
                dotnet = command(["dotnet", "test", ROOT / "tests/LlmHuddle.Tests/LlmHuddle.Tests.csproj",
                    "-c", args.configuration, "-m:1", "-nr:false", "-p:UseSharedCompilation=false",
                    "--logger", "trx;LogFileName=full-suite.trx", "--results-directory", reports, "-v", "minimal"],
                    cwd=workspace, env=environment, log=reports / "dotnet-tests.log", check=False)
                route = command([sys.executable, "-m", "unittest", "discover", "-s", ROOT / "tools/route-eval/tests", "-v"],
                    cwd=workspace, env=environment, log=reports / "python-route-tests.log", check=False)
                summary["dotnetExitCode"], summary["pythonRouteExitCode"] = dotnet, route
                trx = reports / "full-suite.trx"
                if trx.exists():
                    counters = ET.parse(trx).find(".//{*}Counters")
                    summary["dotnetCounts"] = dict(counters.attrib) if counters is not None else {}
                summary["completed"] = True
                exit_code = 0 if dotnet == route == 0 else 1
            finally:
                if started:
                    command([pg_ctl, "-D", data, "-m", "immediate", "-w", "stop"], cwd=workspace, env=environment, log=log)
                environment.pop("LLM_HUDDLE_TEST_POSTGRES", None)
                password = ""
    except Exception as error:
        summary["error"] = type(error).__name__ + ": " + str(error)
    finally:
        (reports / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary), flush=True)
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
