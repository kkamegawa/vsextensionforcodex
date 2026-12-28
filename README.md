# Codex for Visual Studio

A Visual Studio extension that runs the local Codex CLI app server from inside the IDE and exposes it through a chat tool window: streaming responses, approval-aware command and file-change handling, slash commands, custom skill invocation, and workspace context.

The extension is an out-of-process `Microsoft.VisualStudio.Extensibility` extension (`net10.0-windows10.0.22621.0`) that starts a `net10.0` worker process. The worker owns the `codex app-server` subprocess and talks to it with newline-delimited JSON-RPC over stdio. No credentials are handled inside Visual Studio; sign-in happens in the Codex CLI.

## What's new with Codex CLI 0.179.0

The recommended CLI is still **0.177.3**. The minimum remains **0.171.0**.

- **Command approvals** — Individual command requests require a fresh decision. A warning appears before a pending approval expires.
- **Permissions after reconnecting** — If Codex cannot confirm a permission change when you resume, fork or reconnect to a conversation, queued messages stay on hold.
- **MCP sign-in** — Type `/mcp login` followed by a space to see registered server names. You can check `/mcp status` while a turn is running.
- **Managed workspaces** — Read administrator announcements one at a time and dismiss each when you are done.

## How to use

[![How to use Codex for Visual Studio](https://img.youtube.com/vi/J5mvALbV8Mk/0.jpg)](https://youtu.be/J5mvALbV8Mk)

## Requirements

- Windows (x64 or Arm64)
- Visual Studio 2026 18.12 or later (Community, Professional, or Enterprise)
- The official Windows Codex CLI 0.177.3 package (x64 or Arm64) from the [rust-v0.177.3 release](https://github.com/openai/codex/releases/tag/rust-v0.177.3). The formal minimum is 0.171.0. Stable 0.170.x remains accepted in compatibility mode unless a required operation is demonstrably incompatible; versions below 0.170.0 and prereleases below stable 0.171.0, including 0.171.0 prereleases, are rejected. Compatibility evaluation covers only the 0.171.0 minimum and 0.180.0 CI maximum; intermediate versions are not evaluated. Use 0.177.3 as the recommended version. It has a limited Windows x64 Astra smoke check. Keep this recommendation until live approval, permission and connection checks pass on 0.180.0.
- A ChatGPT account that can sign in with `codex login`
- For GPT-6.3 Astra with ChatGPT sign-in, use Codex CLI 0.177.1 or later. We recommend 0.177.3 for Astra on Windows x64. See [GPT-6.3 Astra setup](doc/codex-cli-setup.md#gpt-63-astra).

## Setup

See the detailed [Codex CLI setup and usage guide](doc/codex-cli-setup.md) for installation, authentication, configuration files, every Connection target field, remote server preparation, connection and diagnosis.

1. Download the complete Windows package for your machine from the [Codex CLI 0.177.3 release](https://github.com/openai/codex/releases/tag/rust-v0.177.3): `codex-package-x86_64-pc-windows-msvc.tar.gz` on x64 or `codex-package-aarch64-pc-windows-msvc.tar.gz` on Arm64. Use the complete package instead of the standalone executable because Codex needs helper programs beside `codex.exe`. winget is not required and may lag behind the latest release. The formal minimum is 0.171.0; stable 0.170.x remains accepted unless a required operation is demonstrably incompatible. Versions below 0.170.0 and prereleases below stable 0.171.0 are rejected. Only 0.171.0 and 0.180.0 are evaluated; intermediate versions are not evaluated.

   ```powershell
   $arch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'aarch64' } else { 'x86_64' }
   $package = "codex-package-$arch-pc-windows-msvc.tar.gz"
   $codexRoot = Join-Path $env:LOCALAPPDATA 'OpenAI\Codex'
   New-Item -ItemType Directory -Force -Path $codexRoot | Out-Null
   $archive = Join-Path $env:TEMP $package
   Invoke-WebRequest -Uri "https://github.com/openai/codex/releases/download/rust-v0.177.3/$package" -OutFile $archive
   Get-FileHash $archive -Algorithm SHA256
   tar -xzf $archive -C $codexRoot
   [Environment]::SetEnvironmentVariable('CODEX_PATH', (Join-Path $codexRoot 'bin\codex.exe'), 'User')
   ```

   Compare the printed SHA-256 with the value shown for that asset on the release page before you continue. CI verifies the SHA-256 of each pinned package archive and its extracted CLI entrypoint before use.

2. Restart Visual Studio and confirm that the executable reports 0.177.3:

   ```powershell
   $codexExe = [Environment]::GetEnvironmentVariable('CODEX_PATH', 'User')
   & $codexExe --version
   ```

3. Sign in once from a terminal. Visual Studio never sees the credentials:

   ```powershell
   $codexExe = [Environment]::GetEnvironmentVariable('CODEX_PATH', 'User')
   & $codexExe login
   & $codexExe login status
   ```

4. Download `Codex.VisualStudio.Extension.vsix` from the latest GitHub release of this repository and double-click it to install, or install it from **Extensions > Manage Extensions**.

5. Restart Visual Studio and open **View > Codex**.

6. Open a solution or folder, type a prompt, and send it. The first turn starts the worker and the `codex app-server` subprocess. If nothing happens, see the [FAQ](#faq).

### Connect to a remote app-server (Preview, optional)

By default Codex runs on a local `codex app-server` child process. To run turns on an app-server that is already running on another machine instead:

> **Preview.** The upstream WebSocket transport is experimental. You start and manage the remote app-server yourself; the extension owns only its own connection to it. Root health checks and bounded retry of a fixed set of read-only requests after a server-overload response are available. Account, profile, root, and connection changes clear the previous owner's selected state and caches. After you sign in or sign out, the extension connects a new session automatically. Transient connection loss can trigger bounded automatic reconnect and history recovery. Authentication, certificate, profile, and owner changes stop automatic recovery; resolve the cause and reconnect explicitly.

1. Start the app-server with its WebSocket listener on the remote machine and save its bearer token to a file on this computer. The extension never starts, updates, or synchronizes the remote side.
2. Make sure both machines see the same working tree, for example `C:\src\repo` locally and `/home/<user>/src/repo` on the server.
3. In the Codex tool window, select the connection-target button in the toolbar (it shows `Local`), then select **Add**.
4. Enter the name, the endpoint (`wss://<remote-host>:<port>`; plain `ws://` is accepted only for `localhost` or a loopback IP address), the token file path (an absolute path on a local drive, such as `C:\tokens\app-server.token`), the local root, and the server root. Select **Enabled**, then **Save profile**.
5. Optional: select **Check health**. It sends unauthenticated requests to `/healthz` and `/readyz` on the endpoint's root and shows the results separately from the connection state. A healthy result does not prove that JSON-RPC, authentication, or a routed endpoint path works.
6. Select **Connect with this profile**. The toolbar button then shows the profile name.

The token file must contain one bearer token of at least 32 characters (at most 16 KiB, UTF-8 with or without a BOM). The extension reads it only when it connects, sends it only in the WebSocket handshake, and never stores or shows it. Keeping the file private is your responsibility. If you replace the token, it is used on the next reconnect.

Both roots are required: local paths for the working directory and attachments are mapped from the local root to the server root, and an attachment outside the local root is rejected before the turn starts. If the remote connection drops or the server stops answering, the status becomes degraded. Select **Reconnect remote app-server** (the restart button in the toolbar) to reopen only this window's connection; the remote server is not restarted. A reconnect is refused if the applied profile has changed or has unsaved edits; save it and select **Connect with this profile** again. For the local app-server the same button is **Restart local app-server**. Select **Use local app-server** to go back to the local process.

## Codex CLI 0.180.0 support

Codex CLI 0.180.0 is the app-server contract and CI schema target. We recommend 0.177.3 until all required automated and live checks pass.

Feature availability is determined by the connected app-server CLI: local sessions use the local CLI, and remote sessions use the server's CLI. The recommended 0.177.3 may lack some 0.180.0 features. Updating the local CLI does not update a remote peer; its operator must update the CLI on the server host.

- Choose who reviews approvals, or let the server select the default for an eligible Custom session.
- Follow a long-running MCP task on its tool card.
- Open file citations from a remote reply when they map to a trusted local file.
- Dismiss gateway announcements when the connected peer runs CLI 0.180.0 or later and has an enrolled gateway with the feature enabled; clients sharing that server's `CODEX_HOME` and scope see the dismissal on refresh.
- Identify delegated prompts and scheduled runs in conversation history.
- Preview generated images and open saved files inside the trusted workspace. The stable image item has no authoritative executor identity, so a matching path on another machine cannot prove that it is the same file.
- Read the effective settings for reasoning summaries and Windows sandbox diagnostics without requesting their origin metadata on supported servers.

See the detailed [Codex CLI setup and usage guide](doc/codex-cli-setup.md#cli-0180-support) for behavior, limitations and the acceptance checklist.

## Limitations

- **Validation limits:** Enterprise environments, including SSO, are not tested because they are unavailable to the project. Workspace switching is not tested because multiple workspaces are unavailable. Experimental features are implemented with minimal testing and may not work as expected. The fine-grained runtime combinations listed in [ADR-021](doc/adr/ADR-021-validation-policy.md) are not tested proactively; reproduce them if an issue is reported or encountered. Visual Studio Experimental Instance is a test host and is separate from Codex experimental features.
- **Codex CLI version policy:** The formal minimum is 0.171.0. Stable 0.170.x remains accepted in compatibility mode unless a required operation is demonstrably incompatible; versions below 0.170.0 and prereleases below stable 0.171.0, including 0.171.0 prereleases, are rejected. Compatibility evaluation runs only at the 0.171.0 minimum and 0.180.0 CI maximum; intermediate versions are not evaluated. The recommended CLI version is 0.177.3, pending live approval, permission and connection checks on 0.180.0. Other accepted but unevaluated versions may have app-server protocol differences that cause requests to fail or events to be omitted.
  Issues reproduced only on unsupported versions below 0.170.0 or on prereleases below stable 0.171.0 (including 0.171.0 prereleases) are out of scope; stable 0.170.x is the compatibility exception.
- **Multiple Codex installations can select the wrong version.** Version managers (mise), winget, npm, and the Codex desktop app each place a `codex` executable in a different location, and the one that wins on `PATH` is not necessarily the newest. The worker resolves the executable in this order:
  1. the `CODEX_PATH` environment variable
  2. the explicit path in the worker options
  3. `codex.exe` on `PATH`, skipping the `WindowsApps` execution aliases
  4. `%LOCALAPPDATA%\OpenAI\Codex\bin`

  Run `where.exe codex` to see every match. When more than one is listed, set `CODEX_PATH` to the executable you want and restart Visual Studio.
- **npm installs are not recommended.** The `@openai/codex` npm package is known to break in this
  setup: the shim can stop resolving after a Node.js update, and the app server then exits immediately after start. Use the official standalone release executable instead.
- **Skill support depends on the Codex CLI.** Skills come from the app server's `skills/list`. A CLI
  that does not implement it makes the `Skills` group report that the catalog is unavailable, and the
  slash menu keeps working with built-in commands only for the rest of the session. Skill icons
  declared by `interface.iconSmall` are not rendered; every row uses a fixed glyph. Skill-specific
  approval requests are declined rather than granted.
- The app-server contract/schema target is 0.180.0. CI evaluates compatibility only at the 0.171.0 minimum and 0.180.0 CI maximum: it generates stable and experimental schemas, compares the endpoint schemas, and smoke-tests the four Windows sandbox configuration choices. Intermediate CLI versions are not evaluated. Release builds generate the minimum 0.171.0 cache with the matching CLI and the separate 0.180.0 target cache with its pinned CLI. Use 0.177.3 for regular CLI operation.
- The extension is Windows-only and targets Visual Studio; there is no Visual Studio Code or cross-platform host.

## FAQ

**The Codex tool window does not appear under View.**
Check that Visual Studio 2026 is version 18.12 or later, that the extension is listed and enabled in **Extensions > Manage Extensions**, and restart Visual Studio once after installing the VSIX.

**Chat never responds, or the worker exits right away.**
This is almost always the Codex CLI, not the extension. Run `codex --version` (0.177.3) and `codex login` in a terminal. If both succeed there but not in Visual Studio, a different `codex` is being launched; pin it with `CODEX_PATH` as described in [Limitations](#limitations).

**A model that works in ChatGPT, such as gpt-6.1, is missing from the model picker.**
The picker lists exactly what the Codex CLI's `model/list` returns, and Codex delivers its model catalog per CLI version. `gpt-6.1-sol` is offered starting with Codex CLI 0.159.1. Run `codex --version`, update to 0.177.3, and restart Visual Studio.

**Codex answers, but every file edit or command fails with "failed to spawn code-mode host".**
`CODEX_PATH` points to a standalone `codex.exe` without its helper programs. Install the release package as described in [Setup](#setup) so that `bin\codex-code-mode-host.exe` and `codex-resources\` sit next to `codex.exe`, then restart Visual Studio.

**How do I pin one specific Codex CLI?**
Set the environment variable and restart Visual Studio so it inherits the change:

```powershell
[Environment]::SetEnvironmentVariable('CODEX_PATH', 'C:\path\to\codex.exe', 'User')
```

**Where are the logs?**
`%TEMP%\Kkamegawa.CodexForVisualStudio\diagnostics.log`. Extension and worker entries share the file and are tagged `[EXTENSION]` and `[WORKER]`. URLs and credential-shaped values are redacted before
they are written.

<a id="capture-diagnostic-events"></a>

**How can I capture diagnostic events?**
Set `CODEX_VS_DIAGNOSTICS` for your Windows user and restart Visual Studio so the Extension and Worker inherit it. Use `1` to capture every registered event; unregistered and malformed RPC method names are also captured under the fixed event names `rpc/unknown` and `rpc/invalid-method`. Or list exact event names and trailing-asterisk prefixes separated by commas. Known StreamJsonRpc built-ins such as `$/cancelRequest` and `$/progress` are registered. Registered Worker methods can be filtered by their `worker/...` wire name or by the canonical App Server name when one exists; shared names are written in canonical form. For example, `thread/delete` captures delete events and `thread/*` matches registered `thread/...` events; `worker/thread/*` matches all registered Worker thread methods, including ones written under their canonical `thread/...` name. Names are matched without case sensitivity. An unset, empty, or `0` value disables event capture.

```powershell
[Environment]::SetEnvironmentVariable('CODEX_VS_DIAGNOSTICS', 'thread/delete', 'User')
# To capture every registered event instead:
[Environment]::SetEnvironmentVariable('CODEX_VS_DIAGNOSTICS', '1', 'User')
# To disable event capture:
[Environment]::SetEnvironmentVariable('CODEX_VS_DIAGNOSTICS', $null, 'User')
```

Event records are metadata-only JSONL files in `%TEMP%\Kkamegawa.CodexForVisualStudio`, named `events-<component>-<pid>-<UTC>.jsonl` (`component` is `extension` or `worker`). Each process writes its own file. The `correlationId` is an HMAC value shared by the Extension and Worker for matching the same RPC; wire request IDs are never written. Files rotate at 5 MiB and keep up to three backups. On startup, each component retains the three most recent closed sessions; logs for running processes are preserved. The existing `diagnostics.log` remains available for the general Extension and Worker log.

For MCP-only event capture, set `CODEX_VS_DIAGNOSTICS` to `mcpServer*,item/mcpToolCall/*`. The MCP startup events record fixed status categories and an HTTP status code when present. They do not record server names, request payloads, conversation or registration IDs, URLs, headers, environment-variable names or values, or error bodies. The `mcpServer/environment` event records only a fixed stage indicating whether config references were found or resolved, whether referenced values were missing, or whether some or all values were forwarded.

The Worker resolves environment-variable references from the effective Codex MCP configuration before starting the local App Server. It uses `CODEX_HOME\config.toml` when `CODEX_HOME` is set, or `%USERPROFILE%\.codex\config.toml` otherwise, and trusted project `.codex/config.toml` files. Reference resolution can delay App Server startup by up to six seconds. Codex CLI resolves each candidate server entry, so its configuration-layer and project-trust rules remain authoritative. References in `bearer_token_env_var`, values in `env_http_headers`, local `env_vars`, and HTTP header-helper environment references are forwarded when their values exist in the Windows environment. Remote-only `env_vars` are skipped. At most 32 custom names are accepted. Specific runtime-injection, TLS-verification, and configuration-relocation variables such as `NODE_OPTIONS`, `NODE_TLS_REJECT_UNAUTHORIZED`, `LD_LIBRARY_PATH`, `GIT_SSH_COMMAND`, `DOTNET_STARTUP_HOOKS`, and `XDG_CONFIG_HOME`, plus extension diagnostic controls, are rejected; names such as `NODE_AUTH_TOKEN` and `GIT_TOKEN` remain eligible. The existing fixed system-variable allowlist, including proxy and TLS variables, is unchanged.

`CODEX_VS_MCP_ENV_ALLOWLIST` is an evaluation-only override. When set, its comma-separated names replace the references resolved from `config.toml`; setting it to an empty value forwards no custom MCP variables. Use this only to compare or reproduce environment-forwarding behavior. The override and resolved values are never written to event diagnostics. Use a dedicated, least-privilege token because the App Server may pass its environment to tools or child processes. Set `CODEX_VS_DIAGNOSTICS` and restart Visual Studio to collect the MCP-only event log.

**I pressed Stop, but the turn seemed to run to the end.**
The stop request is sent to Codex, but a running command or model response can keep producing output briefly while Codex winds it down. `diagnostics.log` shows what actually happened. Pressing Stop records:

- `Interrupt requested by user`: when you pressed the button (`[EXTENSION]`).
- `turn/interrupt requested` and `turn/interrupt acknowledged ... elapsedMs=`: the stop request and how long Codex took to accept it (`[WORKER]`).
- `turn completed after interrupt request ... status=... elapsedMs=`: the turn's final status and the time from the press until it ended (`[WORKER]`).

`status=interrupted` means the stop took effect. `completed` means the turn had already finished before the request arrived.

**Can I stop being asked for approval on every command?**
Use `/permissions` (alias `/approve`) in the chat input, or the approval-mode picker in the tool window. `ask`, `auto`, `full`, and `custom` are the built-in modes. `full` disables the Codex sandbox and normal approval prompts, so it requires an explicit confirmation. See [doc/slash-commands.md](doc/slash-commands.md) for the full command catalog, including `/model`, `/reasoning`, and `/review`.

For CLI versions below 0.179.0 or with an unknown version, session approval warns that a retry may run without a separate prompt. Review the warning before granting session approval. Each approval also warns when less than one minute remains. A new approval request from a supporting CLI is evaluated separately.

**How do I sign in to an MCP server?**
Use `/mcp` to inspect status and `/mcp login` to choose a registration. You can also use `/mcp login <server>` when the name identifies a single registration. Sign-in starts only when no turn is active. Open the authorization page explicitly, or cancel the local wait. The CLI listener may remain active after cancellation. If it is busy, check status and retry manually later. See [slash commands](doc/slash-commands.md).

**How are managed workspace announcements shown?**
The conversation displays one announcement at a time. Use Next to cycle through them or Dismiss to hide the current one. Announcement links are inert text.

Existing configuration-requirement announcements store dismissals as hashes scoped to the endpoint, account and workspace when stable identity and settings storage are available; otherwise, a dismissal lasts only for the current connection. After a refresh failure, last-known announcements are marked stale and disappear after three consecutive failures or 15 minutes from the first failure. A successful read resets the failure period. Changed content can appear again.

Gateway-backed account and workspace announcements require a connected peer running CLI 0.180.0 or later, an enrolled gateway, and the feature enabled. Dismissal is sent through the app server and stored under its `CODEX_HOME` and gateway scope. Other clients using the same home and scope see the dismissal after refresh; a new publication ID can appear again. See [slash commands and session behavior](doc/slash-commands.md) and the [Codex CLI setup guide](doc/codex-cli-setup.md#cli-0180-support).

**How do I run one of my Codex skills?**
Type `/` in the chat input. Built-in commands come first, then a `Skills` group listing the skills the
Codex CLI reports for the current workspace. Selecting a skill adds a removable chip above the
composer and leaves the composer editable, so you can add a prompt or send the skill on its own. One
skill is attached per turn, and selecting another replaces it. Disabled skills stay visible but
cannot be selected. Because a skill is delivered as structured `turn/start` input rather than
steering text, sending is disabled while a turn is still running; wait for it to finish or remove the
chip.

**Where are my settings stored?**
`%APPDATA%\Kkamegawa.CodexForVisualStudio\settings.json`. It holds the approval mode, reasoning effort, service tier, the experimental-API switch, and the Windows sandbox backend for the local app-server. Deleting the file resets everything to the defaults; a corrupt file is ignored rather than blocking the tool window.

The Worker keeps a 60-second skill catalog in memory for the current connection owner. A turn always revalidates the selected skill against the live server catalog, and remote skill paths are server identifiers rather than host files. The CLI cannot prove a stable account identity for every provider (verified with 0.159.1), so disk skill-cache reads and writes are disabled; the old workspace-only `skill-catalog\v1` snapshots are not reused. Switching the profile, working root, account, or authentication owner clears the conversation, composer, attachments, catalogs, usage, and approvals. Reconnect establishes a fresh isolated owner.

**How do I use the MXC Windows sandbox?**
The **Windows sandbox** panel above the conversation has a **Local app-server backend** picker:

| Setting | What the extension passes | What Codex does |
|---|---|---|
| Follow Codex configuration (default) | nothing | Uses `windows.sandbox` and features from your Codex configuration and managed policy. |
| Prefer MXC | `-c features.prefer_mxc=true` | Uses MXC when managed policy allows it and does not set `allowLocalBinding=false`; otherwise keeps the configured backend. |
| Require MXC | `-c windows.sandbox=mxc` | Requests MXC. Codex may refuse startup when this conflicts with `windows.allow_mxc=false` or managed policy. |
| Do not use MXC | `-c windows.allow_mxc=false` | Disables MXC for the local app-server. CLI 0.170.0 or later is required; a policy that requires MXC can make Codex reject startup. |

The change applies the next time the local app-server starts; the panel says when a reconnect is still needed. Remote profiles are never changed. **Check sandbox status** reports `windows.allow_mxc` when available and shows managed requirements, but missing values are unknown and the App Server does not expose whether MXC is required. It cannot prove which backend runs a particular command. MXC needs no setup; the elevated/unelevated setup below the picker is only for those legacy backends. If a selection prevents startup, review the sanitized CLI error and configuration before changing the choice.

**Do I need a proxy or firewall exception?**
Local mode uses a child process over stdio and a local named pipe; provider traffic is made by the Codex CLI. Remote mode also opens a Worker-owned WebSocket and optional unauthenticated root-health probes using the existing proxy policy. The extension does not edit proxy or firewall configuration.

## Build and test

Prerequisites for development:

- Visual Studio 2026 18.12 or later with the Visual Studio extension development workload
- .NET 10 SDK
- The complete official Codex CLI 0.171.0 Windows package, used to generate the minimum stable schema cache required by the protocol project during a clean build.

Restore and build:

```powershell
$codexPackageRoot = Join-Path $env:LOCALAPPDATA 'OpenAI\Codex\0.171.0'
$env:CODEX_PATH = Join-Path $codexPackageRoot 'bin\codex.exe'
if (-not (Test-Path -LiteralPath $env:CODEX_PATH -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $codexPackageRoot 'bin\codex-code-mode-host.exe') -PathType Leaf)) {
    throw 'Extract the complete Codex CLI 0.171.0 package before building.'
}
$version = & $env:CODEX_PATH --version
if ($LASTEXITCODE -ne 0 -or $version.Trim() -ne 'codex-cli 0.171.0') {
    throw 'The build requires the complete Codex CLI 0.171.0 package.'
}
pwsh -NoProfile -File scripts/generate-schemas.ps1 -OutputDirectory schemas -Version 0.171.0 -Surface stable -CodexPath $env:CODEX_PATH
if ($LASTEXITCODE -ne 0) { throw 'Minimum schema generation failed.' }
dotnet restore CodexForVisualStudio.slnx
if ($LASTEXITCODE -ne 0) { throw 'Restore failed.' }
dotnet build CodexForVisualStudio.slnx -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
```

The `schemas/` directory contains generated output from the Apache-2.0-licensed Codex CLI and is intentionally excluded from this MIT-licensed repository. Caches are separated as `schemas/<version>/<stable|experimental>/` and are reused only when the CLI version, surface, generator arguments, metadata, and schema sentinel all match. The protocol project validates `schemas/0.171.0/stable/codex_app_server_protocol.schemas.json`. If this minimum cache is missing or stale, regenerate it with the matching 0.171.0 CLI before restoring and building:

```powershell
# Optional: generate the pinned 0.180.0 app-server contract target schema.
$contractCodexRoot = Join-Path $env:LOCALAPPDATA 'OpenAI\Codex\0.180.0'
$env:CODEX_PATH = Join-Path $contractCodexRoot 'bin\codex.exe'
$version = & $env:CODEX_PATH --version
if ($LASTEXITCODE -ne 0 -or $version.Trim() -ne 'codex-cli 0.180.0') {
    throw 'The optional contract schema generation requires Codex CLI 0.180.0.'
}
pwsh -NoProfile -File scripts/generate-schemas.ps1 -OutputDirectory schemas -Version 0.180.0 -Surface stable -CodexPath $env:CODEX_PATH
if ($LASTEXITCODE -ne 0) { throw 'Optional contract schema generation failed.' }
```

The generator prefers `CODEX_PATH` when set and otherwise resolves `codex` from `PATH`. It accepts the schema contract pins, the stable 0.170.0 compatibility release, and the separately declared 0.171.0 minimum boundary. CI validates `app-server-contract.json` (schema version 6) and evaluates compatibility only at 0.171.0 and 0.180.0. It generates stable and experimental schemas for those endpoints, compares the endpoint schemas, and does not evaluate intermediate CLI versions. The release workflow also generates the internal 0.180.0 target cache with its matching CLI; this target is separate from the latest user-facing CLI recommendation of 0.177.3.

Run the unit tests:

```powershell
dotnet test tests/Codex.VisualStudio.Core.Tests/Codex.VisualStudio.Core.Tests.csproj
dotnet test tests/Codex.VisualStudio.Ui.Tests/Codex.VisualStudio.Ui.Tests.csproj
```

Run the live app-server proof of concept and regenerate schemas manually:

```powershell
dotnet run --project src/Codex.AppServer.Poc/Codex.AppServer.Poc.csproj -- --schema-out schemas --cwd .
```

When Codex is installed through WindowsApps, its execution alias may be blocked for child processes.
Pass `--codex <path-to-standalone-codex.exe>` in that environment.

The VSIX is produced by the out-of-process extension project:

```text
src/Codex.VisualStudio.Extension/bin/Release/net10.0-windows10.0.22621.0/Codex.VisualStudio.Extension.vsix
```

The extension has no in-process package; all extension features run out of process.

See [doc/implementation.md](doc/implementation.md) for the implemented boundaries and remaining validation work.

## Debug in Visual Studio

F5 uses the SDK-managed Experimental Instance deployment. The development version defaults to `0.6.2`, newer than the published `0.6.0` release with the same extension identity. Release builds pass an explicit `-p:Version` from the tag, so the development default does not affect release packages.

1. Open `CodexForVisualStudio.slnx` in Visual Studio.
2. Set `Codex.VisualStudio.Extension` as the startup project.
3. Select the `Debug` configuration and press `F5`. Visual Studio builds, deploys, and starts an
   experimental instance.
4. In the experimental instance, open **View > Codex**.

The worker runs as a `dotnet.exe` child process with `Codex.VisualStudio.Worker.dll` on its command line. To debug worker code, use **Debug > Attach to Process**, select that `dotnet.exe` process, and choose the managed .NET Core code type. If the runtime host is unavailable, the packaged `Codex.VisualStudio.Worker.exe` is used instead.

## Release

Releases are tag-driven:

1. Merge the release commit into `main`.
2. Push a `vX.Y.Z` tag (`vX.Y.Z.W` is also accepted for hotfix re-publishes).
3. The release workflow verifies that the tag is on `main`, writes the tag into the VSIX
   `Identity Version` (`vX.Y.Z` becomes `X.Y.Z.0`), builds and tests, and creates a **draft**
   GitHub release with the VSIX attached.
4. Review the draft and publish it manually from the GitHub Releases page when it is ready.
   Publishing is never an automatic side effect of pushing a tag.

Pull requests are validated by the CI workflow, which builds the solution, runs both test projects, and uploads the VSIX as a build artifact.

## Agent setup

Agent assets are managed with Microsoft APM. Install the CLI with `winget`:

```powershell
winget install microsoft.apm
apm marketplace add github/awesome-copilot
apm install
apm audit --ci --policy apm-policy.yml
```

APM deploys `.codex/agents/`, `.github/agents/`, and `.claude/agents/`. The dependency cache in `apm_modules/` is ignored by Git; re-run `apm install` to recreate it from `apm.yml` and `apm.lock.yaml`.

## Architecture

- UI layer: chat tool window, composer, approval prompts, and diff display.
- Presentation layer: chat view models, streaming buffers, and the unified slash command and skill suggestion list.
- Application layer: session lifecycle, slash command routing, skill catalog caching and identity validation, approval workflows, and workspace context collection.
- Security layer: approval policy, path access checks, secret redaction, and audit logging.
- Protocol layer: `codex app-server` process hosting, JSON-RPC dispatch, schema and version guards, and notification handling.

Local stdio is the default transport. Explicit remote profiles use authenticated WebSocket connections under the shared endpoint policy; the Worker owns only its socket. See [Path mapping and connection state isolation](doc/path-state-isolation-design.md) for path and owner boundaries.

Design and planning documents: [doc/design.md](doc/design.md), [doc/plan.md](doc/plan.md),
[doc/task.md](doc/task.md), [doc/implementation.md](doc/implementation.md),
[doc/adr.md](doc/adr.md).

## Security

Report vulnerabilities as described in [SECURITY.md](SECURITY.md). All `codex app-server` output is treated as untrusted input, rendered through a safe Markdown pipeline, and redacted before logging.

## License

This project is licensed under the MIT License. See [LICENSE](LICENSE).

Japanese translation: [README_ja.md](README_ja.md).
