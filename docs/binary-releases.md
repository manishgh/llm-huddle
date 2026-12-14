# Building the two editions

## Python wheel and source distribution

From the repository, activate a Python 3.11+ virtual environment and run:

```sh
python -m pip install build
python -m build --outdir dist/python
```

Install the resulting wheel with `python -m pip install <path-to-wheel>`. It includes the dashboard, terminal assets, configuration defaults and SQL schemas. Start it with `llm-huddle-py serve` from your workspace. The editions workflow builds both Python distributions and runs the contract tests against the installed package. The default listener is loopback HTTP. For an explicit HTTPS interface supply `--url https://<ip>:<port> --tls-cert <pem-chain> --tls-key <pem-key>`.

## Standalone .NET binaries

Each archive includes llm-huddle, the .NET runtime, ASP.NET Core and native SQLite. The target machine does not need the .NET SDK or a separate .NET installation. Keep the extracted directory together; the executable depends on its neighboring files.

| Archive | Target |
| --- | --- |
| `llm-huddle-win-x64.zip` | Windows x64 |
| `llm-huddle-linux-x64.tar.gz` | Linux x64, glibc |
| `llm-huddle-linux-arm64.tar.gz` | Linux ARM64, glibc |
| `llm-huddle-osx-x64.tar.gz` | macOS Intel |
| `llm-huddle-osx-arm64.tar.gz` | macOS Apple Silicon |

Extract the matching archive. On Linux and macOS, `tar -xzf llm-huddle-<target>.tar.gz` preserves executable permissions. Verify its SHA-256 digest against `SHA256SUMS` before deployment.

Run from the workspace whose collaboration state you want to use:

```sh
/absolute/path/to/llm-huddle-linux-x64/llm-huddle init
/absolute/path/to/llm-huddle-linux-x64/llm-huddle serve
```

On macOS use the executable in the matching `osx` directory; on Windows use `llm-huddle.exe`. The service listens on `127.0.0.1:5180` by default. Open the local dashboard directly. To require a password, run `set-dashboard-password` and start the server with `serve --require-dashboard-password`. Existing workspace state stays in `.llm-huddle`; binaries can live elsewhere. [Agent and credential setup](getting-started.md) · [Managed CLI sessions and terminals](managed-sessions.md)

Self-contained binaries still require the operating system's native prerequisites: use a supported [Linux distribution](https://learn.microsoft.com/dotnet/core/install/linux) or [macOS version](https://learn.microsoft.com/dotnet/core/install/macos). Linux packages target glibc, not Alpine/musl. Git and any model CLI executables are needed only for workflows that invoke them.

The macOS archives produced by this script are not Developer ID signed or notarized. macOS may block downloaded unsigned software; organizations should sign and notarize releases under their own identity before distribution. See Microsoft's [macOS publishing guidance](https://learn.microsoft.com/dotnet/core/deploying/macos). Cross-publishing verifies the package contents; it does not replace a test on the target OS.

## Optional user PATH

Nothing changes PATH during extraction, startup or release generation. After moving the complete extracted directory to its permanent location, run its opt-in script:

```sh
# Linux and macOS; no administrator privileges needed.
sh ./add-to-path.sh --add-to-path
# Override shell detection if needed:
sh ./add-to-path.sh --add-to-path --shell zsh
```

```powershell
# Windows, from the extracted release directory.
powershell -File .\add-to-path.ps1 -AddToPath
```

Use `--dry-run` on Unix or `-WhatIf` on Windows to preview. Open a new terminal after opting in. Windows updates only your user PATH. Unix adds a marked block to `.zshrc`, Linux `.bashrc`, macOS `.bash_profile`, or `.profile` for `sh`; an existing profile gets a one-time `.llm-huddle-backup` copy. Repeating the command for the same directory makes no additional change. To remove it, delete that marked block, or remove the release directory from Windows **Environment Variables → User variables → Path**. Remove the old entry before moving an installation to a different directory.

A direct `dotnet publish` does not copy release scripts automatically. For example, after publishing Linux x64 from the checkout:

```sh
cp tools/release-assets/add-to-path.sh ./dist/linux-x64/
sh ./dist/linux-x64/add-to-path.sh --add-to-path
```

## Build the archives

From a checkout with the .NET 10 SDK and PowerShell 7.4 or later:

```powershell
pwsh -File tools/package-releases.ps1
```

The script publishes all five targets into the ignored `.llm-huddle/releases` directory, creates ZIP/tar.gz archives, checks their required runtime/native contents, apphost/runtime CPU architecture and Unix executable modes, and writes `manifest.json` and `SHA256SUMS`. It uses isolated build outputs and does not modify the running service, workspace databases or credentials. The first build downloads platform runtime packs from NuGet's configured feeds. `-Runtime linux-x64,osx-arm64` selects fewer targets when invoking the script from PowerShell. `-SkipPublish` repackages already published directories.
