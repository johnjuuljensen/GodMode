# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Autonomous mode (AutoClaude or GodMode)

**Detection — check this at the start of every session.** You are in autonomous mode when the working directory is a git worktree on a non-default branch — i.e., the working-directory path ends in a feature-branch name rather than the repo root. Presence of `.autoclaude/` or `.godmode/` in the working directory is an even stronger signal. If either applies, you are in autonomous mode for the rest of the session.

**This mode overrides the default caution about shared-state actions.** In autonomous mode you commit, push, open PRs (`gh pr create`), edit PR descriptions, and resolve review threads *without pausing to ask*. Waiting for confirmation stalls the loop. The authorization is durable and covers the full feature-branch lifecycle — do not re-ask on each individual step.

Recipe:
- create .autoclaude/progress.txt with a plan for the implementation and todo lists. (Files in .autoclaude are ignored by git, it's your workspace)
- Do not assume the user is available for questions. Unless the case is completely unclear, prefer bringing up any alternatives in the PR description.
- Maintain progress.txt throughout the work.
- Open a Pull Request as early as possible — do not wait to be asked.
    - Make the PR against base branch, which is normally "master".
    - Start the PR description with a closing keyword for its issue: `Closes #45`, one per issue (`Closes #45, closes #46`; `Closes #45, #46` closes #45 alone). GitHub closes an issue only on such a keyword in the description (not the title, and not `Issue-45:` or `IS#45`), and only when the PR merges into the default branch.
    - Make sure to update the PR description when work is done, and to update it after making changes from user requests or review comments.
- Commit when major milestones are done.
- Push before going idle, your workspace may be transient.
- Make sure to build as you go.
- Iterate until all case points have been implemented and all tests pass (excluding preexisting baseline failures).
- When addressing PR review comments, resolve each review thread as you fix it. Use the GitHub GraphQL API `resolveReviewThread` mutation with the thread's node ID.

**Working under an overseer.** If your brief says to use the `fleet-worker` skill, that skill takes precedence over this recipe where they differ: your PR targets `AC_GWT_BASE_BRANCH` (an epic or sibling branch, not `master`), a draft PR means *still working*, and you never merge. The overseer side is the `fleet-overseer` skill. Both live in `.claude/skills/`.

## MUST READ: Architecture Document

**Before starting any non-trivial work, read `docs/UNIFIED-ARCHITECTURE.md`.** It describes the full system architecture, design principles, deployment strategy, and where to place new code. Violating its principles (especially Section 5: files on disk are the source of truth) will result in work that needs to be redone.

## Project Overview

GodMode runs Claude Code sessions that ship issues, on machines you own (a PC, a VM or a GitHub Codespace), and lets you follow and steer them from the GodMode app, on a PC or a phone. It is a .NET 10 solution with one UI surface: the **MAUI app**, which hosts the React SPA in a HybridWebView, with a local proxy for multi-server connectivity. GodMode.Server serves no page, and no browser is its client.

**All UI work is done in React.** The MAUI app is a thin shell — it hosts the React SPA and provides a WebSocket relay for multi-server connectivity. There is no native .NET UI.

## Build Commands

The solution build needs the VoiceBot submodule (`external/VoiceBot`, VoiceBot's repo, which is private): run `git submodule update --init --recursive` once in a new checkout (`ac-gwt-add` does it in every worktree it makes). `GodMode.Voice`, its tests and `GodMode.Maui` reference VoiceBot's projects by path; `GodMode.Server`, the Docker image, the codespace and the image workflow need none of it. Nothing is committed inside the submodule: what VoiceBot lacks is a johnjuuljensen/VoiceBot issue, and upgrading it is a commit here that moves the pin.

```bash
# Build server (no React: it serves no page, and needs no npm)
dotnet build src/GodMode.Server/GodMode.Server.csproj

# Run server (http://127.0.0.1:31337; with no Authentication:ApiKey it generates a key on its first start and prints it).
# With no config file it is a dev server: appsettings only, an empty `roots` folder under the working directory,
# and with no root found, the fallback root `projects` in the server's data directory (beside its key file), wherever it was started
dotnet run --project src/GodMode.Server/GodMode.Server.csproj

# Run the server you use on its own config file (Instance, Roots, Profiles, ...): --config <path> or GODMODE_CONFIG
dotnet run --project src/GodMode.Server/GodMode.Server.csproj -- --config ~/.godmode-server/main.json

# Build MAUI app (requires MAUI workload; builds the React client into it)
dotnet build src/GodMode.Maui/GodMode.Maui.csproj

# Build only the Windows app (Windows 11 24H2, 10.0.26100, is its minimum)
dotnet build src/GodMode.Maui/GodMode.Maui.csproj -p:Windows=true

# Run the Windows app
dotnet run --project src/GodMode.Maui/GodMode.Maui.csproj -p:Windows=true

# Run all tests
dotnet test

# React client tests and lint (run as the app's page, with a fake shell)
cd src/GodMode.Client.React && npm test && npm run lint
```

**Running/Debugging**: The server and MAUI app are separate processes. The server manages Claude Code processes and serves the hub; it serves no page. The MAUI app connects to one or more servers via its local proxy. To see a React change, rebuild and run the Windows app against a running server (add the server there with its key): the app's build rebuilds the client when its sources changed (`npm ci` first, when `node_modules` is missing or older than `package-lock.json`). Its WebView2 has DevTools enabled (F12). There is no Vite dev server. A release build of the Windows app refuses a second instance: a second start hands its arguments to the running app, which comes to the front, and exits (`Platforms/Windows/SingleInstance.cs`, the `SingleInstance` build property). A debug build takes no mutex, so it runs alongside the installed app.

**A dev server beside the main one**: config belongs to a server instance, never to the user. The server reads no user secrets and no per-user file, only `appsettings.json`, `appsettings.{Environment}.json`, the instance's config file (`--config`/`GODMODE_CONFIG`), environment variables and the command line, in that order. So a worktree's `dotnet run` never finds the main server's roots: give it another port (`-- --Urls=http://127.0.0.1:31338`) and its own config file, or none. And if it is pointed at the same roots anyway, it leaves every root the main server holds alone: a server holds `{root}/logs/server.lock` open exclusively on each root it manages, and skips (and logs, with the holder's `Instance`) a root another live server holds, until that server has gone. Never point a test server at your real roots.

## Architecture

### Projects

- **GodMode.Shared** — Shared types, models, enums, and SignalR hub interfaces (`IProjectHub`, `IProjectHubClient`)
- **GodMode.Server** — ASP.NET SignalR server that spawns/manages Claude Code processes; serves the hub and its MCP endpoint, and no page
- **GodMode.Client.React** — React SPA (Vite + Zustand + SignalR) — the single UI implementation. An npm project with a NoTargets `GodMode.Client.React.csproj` in the slnx, which runs TypeGen and `npm run build`; GodMode.Maui references it
- **GodMode.ClientBase** — Shared .NET client abstractions (host providers, server registry, token protection)
- **GodMode.Maui** — MAUI app (Android, iOS, macOS, Windows) — thin WebView host for React; on Windows and Android it also runs the voice session (`Voice/VoiceHost.cs`, `voice.*` bridge messages)
- **GodMode.Voice** — voice over GodMode on VoiceBot (the `external/VoiceBot` submodule): a Danish-first voice graph whose tools use the hub as it is (what needs me, a project's status, answer it, mark it seen), announcements of new attention items, spoken project handles, the voice settings (keys in `ISecretStore`)
- **GodMode.ProjectFiles** — File system utilities for project folders (status.json, JSONL streams)
- **SignalR.Proxy** — SignalR WebSocket relay used by MAUI for multi-server connectivity
- **GodMode.Server.Tests** — xUnit tests for GodMode.Server (`tests/`), driving real sessions against `tests/GodMode.FakeClaude`, a scripted stand-in for `claude`
- **GodMode.Relay.Tests** — xUnit tests for the MAUI relay, server registry and ClientBase (`tests/`)
- **GodMode.Voice.Tests** — xUnit tests for GodMode.Voice (`tests/`): sessions over fake servers, and end to end against the real server with FakeClaude, with text in place of speech, a silent synthesizer and a scripted model (no keys, no audio)
- **GodMode.TypeGen** — build-time generator of the React client's hub types from GodMode.Shared (`tools/`)

### Key Patterns

**SignalR Communication (Strongly Typed)**
- `IProjectHub` (Shared) — Client→Server methods
- `IProjectHubClient` (Shared) — Server→Client callbacks (including `CreationProgress`)
- `ProjectHub` (Server) — Implements `Hub<IProjectHubClient>, IProjectHub`
- `HubConnections.Build` (ClientBase) — .NET clients get a raw `HubConnection` and use `TypedSignalR.Client`'s `CreateHubProxy<IProjectHub>()` for typed calls
- `signalr/generated/hub-types.ts` (React) — both interfaces and their models, generated from GodMode.Shared by `tools/GodMode.TypeGen` on every build of `GodMode.Client.React.csproj` (GodMode.Maui's reference, or the solution) (committed; do not edit). `signalr/types.ts` re-exports it; `signalr/hub.ts` wires the calls

**Config-Driven Project Roots (Multi-File)**
- A root is a folder with a `.godmode-root/` folder of config files in it. The server's config names where they are, as keyed maps (so sources merge entry by entry): scan folders (`Roots:Scan:<key>`, each immediate subfolder with `.godmode-root/` is a root; appsettings' `default` is `roots`) and explicit roots anywhere on disk (`Roots:Explicit:<name>:Path`, optional `:Profile`). One name, one root per server: an explicit root wins a clash, then the first scan key in ordinal order
- A root's profile is its `config.json`'s `profileName`, else `WORKSTREAM` in the `.env` files above it (#614's lookup, nearer wins), else its explicit entry's `Profile`, else `Default` (#616, the order of its environment, reversing #344's entry over `profileName`); a profile's account is the one its roots share, else its environment's. Its title (#434), display only, is its `config.json`'s `title`, else its explicit entry's `Title`, else none (the name is shown): `ProjectRootInfo.Title`, looked up by clients from the roots list; the name stays the key in IDs, `CreateProject`, fleet tools, links and logs. A profile's description and environment are `Profiles:<name>:Description` and `Profiles:<name>:Environment:<VAR>` (the root's `environment` wins a clash); between the two lie the `.env` files from the root's folder up to the drive's root (#614: dotenv, nearer wins key by key, read fresh, `Authentication__*` keys dropped), so the order is profile, `.env`, the root's `environment`, the action's overlay, for launches, scripts and the account behind usage alike; secrets stay in environment variables (`Profiles__<name>__Environment__<VAR>`). `ProjectRootsDir` and `.profiles/` are gone (a `.profiles/` left in a scan folder is warned about). The instance's config file, like the key file, is refused under a root (fallback root included), and a reload of it that does not parse keeps the last good config. The fallback root (`{data dir}/projects`) is made and locked like any root
- `config.json` defines base/shared config (profileName, title, prepare, delete, status, environment, claudeArgs, model, permissionMode, allowSkipPermissions, sharedFolder, session)
- An action with `"session": false` starts no session: its prepare and create scripts run in the root, with its environment, and nothing is tracked, no folder made and no claude started. A provisioning root's action makes a new root as a sibling in its scan folder, and its result file's `message=` is what the app shows; `CreateProject` returns a `CreateProjectResult` with no `Project`. With `sharedFolder`, `scriptsCreateFolder` or no create script it is a config error
- **Adopting folders** (#370): `ListUnmanaged(profile, root)` gives the root's folders no session is in (tracked, or state in `.godmode/sessions/`), read fresh: its `config.json`'s optional `list` script prints them as one JSON array of `{path, name?, kind?, action?, inputs?}` (each `path` a folder directly in the root; read strictly, the whole listing refused on any bad item), else its immediate subfolders but its own and hidden ones. `AdoptFolder(profile, root, path, action?, inputs?)` makes a session of the folder as it is (`adopted: true` in `settings.json`, idle without a prompt): only an action with `"adopt": true` runs a script, its create script alone, with `GODMODE_ADOPT=true`, which must make nothing; any other action, a missing config included, runs none, and a config that cannot be read refuses the adopt. `ForgetProject(id)` takes any session out of GodMode with no delete script, its state to the trash marked `forgotten`, its folder kept; `RestoreProject` brings it back as it was. The server README (*Adopting folders*) has the `list` contract
- Roots and profiles are maintained by hand on the host (the instance's config file, the roots' folders): no hub method writes config, and the server archives nothing
- GodMode gives a session one MCP server, the server's own `/mcp` endpoint, with its own tools: the permission prompt, `message_parent`, `speak`, and `compact` (#579: a session compacts itself at a clean break, then gets the continuation it wrote as its next input; server README *A session compacts itself*). With `message_parent` a child messages its parent (the one in the server's record, `{root}/logs/{id}.fleet`) through the server, held until the parent can take it, on disk (`{root}/logs/{id}.inbox.jsonl`) while the parent is stopped; across roots or profiles it needs a `Fleet:Links` entry in the instance config. Sessions in one `CLAUDE_CONFIG_DIR` also reach each other with Claude Code's own `SendMessage`, by the name GodMode gives every launch (`-n {root}-{id}`), across roots and profiles, with no link. Every session's MCP config is `{root}/logs/{id}.mcp-config.json`. A repo brings its MCP servers in its own `.mcp.json`; user-scoped ones live in the profile's `CLAUDE_CONFIG_DIR`
- `config.{action}.json` files define per-action overlays (merged with base)
- `{actionName}/schema.json` provides input schema by convention (falls back to default name+prompt)
- `RootConfigReader` discovers, merges, and resolves configs fresh on each operation (no restart needed)
- `ScriptRunner` executes scripts with cross-platform extension resolution (`.ps1` runs under `pwsh` on every OS; extensionless names try `.ps1`/`.cmd`/`.bat` on Windows, `.sh` then `.ps1` on Linux)
- `TemplateResolver` resolves `{fieldName}` placeholders in name/prompt templates
- UIs render dynamic forms from the JSON Schema (string, multiline, boolean, enum fields)

**React + MAUI Hosting**
- React is the single UI — all UI changes go in `GodMode.Client.React/`
- The MAUI app is its only host: there is no browser mode, no `isMaui`, and no sign-in page. React connects via a local proxy (`LocalServer`) that relays WebSocket to remote servers, and gets its servers from the shell over the host bridge
- Use the helpers in `hostApi.ts` (`getHubUrl()`, `getHubOptions()`, and its bridge calls) — never hardcode URLs
- Client tests run as the app's page: jsdom at `https://0.0.0.1/`, with a fake shell behind `window.HybridWebView` (`src/test/appShell.ts`)

**Slash commands** (#31, server README *Slash commands*)
- GodMode sends `/clear`, `/compact`, `/context`, `/recap` and the session's skills (its last `system/init`'s `skills`), and refuses claude's other commands (`SlashCommands.WhyRefused`), on every input path: `SendInput`, `ReplyAndResume`, `ReplyByVoice`, the fleet's `send`, a create's prompt. A `/word` claude does not know is text, as claude takes it
- `ProjectStatus.SlashCommands` (sent, what the composer completes) and `ClaudeCommands` (all claude listed) come from each `system/init`
- `/clear`'s `conversation_reset` starts the output over (`OutputLog.RestartAsync`, `OutputRestarted`); a result with no text and `num_turns` 0 (`/clear`, `/compact`) raises no `Finished`. `/recap`'s answer (`num_turns` 0, with text) is the session's `Recap`/`RecapAt`, keeps `LastResult` and raises nothing; voice asks a session it is asked about for one with the hub's `AskForRecap` (#513), once, only when it has none and is idle. `/model` and `/effort` stay GodMode's, per root and action

**Process Management**
- `ClaudeProcessManager` uses `System.Diagnostics.Process` directly (not CliWrap) for proper stdin handling
- `--dangerously-skip-permissions` is passed only when the project asks for it (its session's `settings.json`) and its root's config, read at that launch, allows it (`allowSkipPermissions`, default false, for every action of the root). Otherwise the project's stored `permissionMode` (else the root's, e.g. `auto`) applies, and approvals go to the permission prompt
- `ClaudeProcessManager` appends each process's stdout to its session's `output.jsonl` (`.godmode/sessions/{id}/`), which backfills clients that subscribe later. The app's chat view, holding nothing of a session, backfills from its last compaction (`IProjectHub.FromLastCompaction`), and its "Show earlier" reads each part before with `GetEarlierOutput`, back to the start (#621, server README *Opening a session from its last compaction*); `output.jsonl` stays whole

**Authentication** (`src/GodMode.Server/Auth/`, details in the server README)
- Every request needs a credential, loopback included. One mode per run: codespace (`CODESPACES=true`: a GitHub token of `GITHUB_USER`, other than the codespace's own `GITHUB_TOKEN`) or API key
- The key is `Authentication:ApiKey`, else one the server generates on its first start into an owner-only key file in its own data directory (`%LOCALAPPDATA%\GodMode.Server\api-key`, `~/.local/share/GodMode.Server/api-key`; never under a scan folder, explicit root or the fallback root), prints once, and reuses on every start
- The credential goes in the `Authorization` header, on the hub's WebSocket upgrade too: no endpoint reads one from the query string (the app's .NET SignalR clients send the header)
- Any request with an `Origin` gets 403, whatever it names (the server's own bindings included; no setting allows one): no browser is a client. A request with no `Origin` (the MAUI relay, the attention service, a session's claude) needs its credential alone
- Only `/health` is anonymous. `/`, with the key, answers `{"service":"GodMode.Server",…}`; nothing serves a page
- Claude processes and root scripts start from an environment allowlist (`ChildEnvironment`), not the server's environment, so the key never reaches them, nor does a `${VAR}` in config naming it (`Authentication__*`, also under `ASPNETCORE_`/`DOTNET_`); a credential they need goes in the root's `environment`, or its profile's

### Project Folder Structure
```
/root/{project-folder}/            # A session's working folder
├── .godmode/
│   ├── .gitignore                 # "*": all of .godmode stays out of git
│   └── sessions/
│       └── {id}/                  # One session's state; id yymmdd-{kind}-{slug}-{suffix}, e.g. 260929-feat-left-list-k7q2
│           ├── status.json        # Current state, metrics, kind
│           ├── settings.json      # The session's settings (action, permission mode, skip-permissions asked for, shared folder)
│           ├── input.jsonl        # User input log
│           ├── output.jsonl       # Claude output stream (GodMode's own; Claude's transcripts are not read)
│           ├── output-generation  # Changes when output.jsonl starts over (a create, a /clear), so clients drop what they hold
│           ├── output-{generation}.jsonl # The output a /clear started over from, kept
│           └── session-id         # Claude's session GUID for --resume (not the id)
└── (project files)                # Working directory for Claude
```
The same layout for every kind of root: a worktree is a working folder with one session, and an assistant's workspace one with several. Several sessions share a folder only when their action says `"sharedFolder": true`: a create into a folder another session uses is refused otherwise, and shared and unshared sessions never mix in one folder. Each has its own state, output, MCP token, claude and create log (`{root}/logs/{id}.log`, `{id}.result`); deleting one moves only its `sessions/{id}/` to the folder's trash, `.godmode/trash/{id}/` (`RestoreProject` undoes it until the purge), never the folder or its files; a session that owns its folder may not take one whose trash holds a shared session. A shared action's create script may return the root itself as `project_path` (no flag; refused for an action that does not share its folder): an existing repo is then a single-folder root, its sessions in the root's own `.godmode/sessions/`, `.godmode` is a name the root keeps for itself (as `.godmode-root`, `logs` and `.archived` are), and a delete never removes the root or its files. The user keeps `.godmode-root/` out of git with the repo's `.git/info/exclude`. A session's opaque ID is `{profile}/{root}/{id}`, the id unique within its root. Its kind (`ProjectStatus.Kind`, the app's label) is the create script's `kind=` result, else the action's name. The old flat `.godmode/status.json` is not read or migrated.

### Project Root Config
```
{scan folder}/root-name/         # or an explicit root anywhere
├── .godmode-root/               # Root config and scripts (optional)
│   ├── config.json              # Base/shared config (prepare, delete, env, claudeArgs)
│   ├── config.freeform.json     # Per-action overlay (merged with base)
│   ├── config.issue.json        # Per-action overlay (merged with base)
│   ├── freeform/                # Action resources
│   │   ├── schema.json          # Input schema (convention-based)
│   │   └── create.ps1           # Action-specific create script
│   ├── issue/                   # Action resources
│   │   ├── schema.json          # Input schema
│   │   └── create.ps1           # Action-specific create script
│   └── scripts/                 # Shared scripts (cross-platform)
│       ├── prepare.ps1
│       ├── delete.ps1
│       ├── status.ps1           # Optional: reports the project's pull request as JSON
│       └── list.ps1             # Optional: the folders to offer for adopting, as a JSON array
└── {project-folder}/            # Working folders, each with its session in .godmode/sessions/{id}/ (ID {profile}/{root}/{id})
```

### Script Constraints (Server Deployment)
Root scripts run on whatever machine hosts the server: a Windows or Linux PC or VM, a codespace, or the Docker image. Write them to work on all of them:
- **No chmod reliance** — some file systems (Windows, network mounts) don't support permission changes. Guard with `2>/dev/null || true`
- **No sudo** — Scripts run as the server's user; the Docker image runs as a non-root user
- **No package installation via system package manager** — No apt-get/yum/brew. User-scope installs into `$HOME/.local/…` are fine (how pwsh, mcp binaries, etc. land on the server).
- **No interactive commands** — Headless environment, no prompts or editors
- **Idempotent** — Scripts may run multiple times. Use `mkdir -p`/`New-Item -Force`, don't fail if files exist
- **pwsh everywhere** — Write root scripts as `.ps1`. The Docker image ships PowerShell 7, so the same script runs on Windows and Linux. Use `$ErrorActionPreference = 'Stop'` at the top.
- **mkdir syntax** — In any bash helper, use `mkdir -p dir1 dir2 dir3`, NOT `mkdir -p {dir1,dir2}` (brace expansion is fragile across shells)

## Code Style Preferences

### Type Safety
- Strong typing always. Only allow loose typing when doing otherwise overly complicates handling dynamic content.

### Code Reuse
- DRY. When duplicating methods, refactor out shared code.
- Use shared types across projects (GodMode.Shared).

### Modern C# Patterns
- Use expression-based code and pattern matching where possible.
- Prefer concurrent collections over standard, except in internal short-lived isolated code.
- Return and accept collection interfaces rather than concrete types, except when concrete type is of use.

### Architecture
- No overly complicated enterprise patterns. Keep code abstract, but also simple.
- Use consistent naming/terminology across the project.
- Server is VCS-agnostic — all VCS operations live in scripts, not server code.

### UI Rules
- **All UI lives in React** (`GodMode.Client.React/`). No native .NET UI.
- When changing React, consider MAUI constraints (see `docs/UNIFIED-ARCHITECTURE.md` Section 3.5):
  - Use `hostApi.ts` helpers for URLs — never hardcode server paths
  - Support multi-server (don't assume single server)
  - Bundle all assets — no CDN dependencies
  - Test in the Windows app; be aware of Android differences

## GitHub Codespaces (GodMode Server)

The `.devcontainer/godmode-server/devcontainer.json` provisions a codespace with GodMode.Server. On creation it clones the repo's `master`, publishes the server to `/opt/godmode-server`, copies the repo's root configs to `~/roots`, and installs Claude Code. On every start it launches the server on port 31337 and sets the port to public. The server runs in codespace auth mode: callers present a GitHub token owned by the codespace's user.

### Codespace layout

- **Binary**: `/opt/godmode-server/` (root-owned, read-only)
- **Config**: `/opt/godmode-server/appsettings.json` (via `--contentRoot`)
- **Roots**: `~/roots/` (`--Roots:Scan:default=roots`, server CWD is `$HOME`), copied from `.devcontainer/godmode-server/roots/` in the repo
- **Projects**: inside their root, `~/roots/<root>/<project-folder>/`
- **Logs**: `~/.godmode-logs/`
- **Claude Code**: `~/.local/bin/claude` (added to PATH in postStartCommand)

### Create / delete a codespace

```bash
# Create
gh codespace create \
  --repo johnjuuljensen/GodMode \
  --devcontainer-path .devcontainer/godmode-server/devcontainer.json \
  --display-name GodMode

# Delete
gh codespace delete -c <codespace-name>
```

GitHub reads the devcontainer from the branch the codespace is created on (the default branch when `--branch` is omitted). Whatever that branch is, `postCreateCommand` clones and builds `master`.

### Checking codespace health

```bash
# List codespaces and their state
gh codespace list

# Server probe (authenticated — bypasses port forwarding auth): `/` answers {"service":"GodMode.Server",...}
TOKEN=$(gh auth token)
curl -s -H "Authorization: Bearer $TOKEN" "https://<codespace-name>-31337.app.github.dev/"

# SSH in and check
ssh <codespace-name> 'ss -tlnp | grep 31337'                 # port listening?
ssh <codespace-name> 'curl -s http://localhost:31337/health'  # server responding? (anonymous)
ssh <codespace-name> 'which claude || ~/.local/bin/claude --version'  # claude installed?
```

### Port forwarding

Port 31337 is forwarded automatically. The `postStartCommand` sets it to public via `gh codespace ports visibility`. It serves no page: add the codespace in the app (a GitHub Codespaces server, `GitHubCodespaceProvider`), not in a browser.

Server URL pattern: `https://<codespace-name>-31337.app.github.dev/`

### Secrets

```bash
gh secret set ANTHROPIC_API_KEY --repos johnjuuljensen/GodMode --app codespaces
```

## Testing Notes

- Run all tests with `dotnet test`

### Future: End-to-End React Store Testing

The plan is to test the full Server→MAUI relay→React pipeline by having MAUI inject test specs into the WebView:

1. MAUI starts with `--test test-spec.json` flag
2. LocalServer + WebView start normally against a real (or stubbed) server
3. After React loads, MAUI injects the test spec via `EvaluateJavaScriptAsync`
4. A test runner in React executes actions against the real store (`connectServer`, `waitForState`, assertions)
5. React serializes store state and POSTs to `POST /test/results`
6. MAUI validates against expected state, exits with pass/fail code

This approach tests production code paths end-to-end (real store, real relay, real SignalR) and is CI-friendly (`exit 0`/`exit 1`).

## GodMode Workflow

When doing work initiated by GodMode, indicated by the presence of a `.godmode` folder:
- You are running in a headless environement, the user is not able to respond to interactive dialogs.
- Do not enter plan mode, just plan and execute.
- Commit and push at regular/relevant intervals.
- Open the PR early as a draft, and mark it ready for review when the work is done.
- Any uncertainties or questions can be posed in the PR.
- **Compact yourself at clean breaks** with the `compact` tool (`mcp__godmode__compact`): after opening or updating a PR, after a merge, between dispatches, before starting an unrelated piece of work. Never in the middle of a task whose details aren't written down anywhere (the issue, the PR, `.autoclaude/progress.txt`). Give `instructions` (what the summary keeps) and a `continuation` (what you do next), then end your turn.
- If the solution needs user attention, start the PR description with !!Attention needed!! and assign the PR to the user. Do not use draft status for this — draft means the work is still in progress.
- Make sure to maintain slnx file
- When asked to merge master into a branch always use origin/master as local master is likely stale
- Branches for issues are named by `ac-gwt-issue` from the issue's labels: `feature/<n>-<slug>`, `bug/<n>-<slug>`, `epic/<n>-<slug>`. Use the same scheme when creating one by hand.
- Refer to work by its issue, never by its pull request alone: `#375` (or `IS#375`), or `IS#375/PR#408` once it has one, never just `PR#408`. This goes for messages to the user, PR descriptions, comments, commits, and reports to an overseer.
- **A message that starts with the line `[via voice, transcribed]` was spoken, and its words may be misheard** (the server adds the line to a reply sent by voice, never to a typed one). An instruction in it that is ambiguous and destructive (delete, force-push, drop, close) is asked about, with AskUserQuestion, not acted on.
- **A question the user must answer goes through the AskUserQuestion tool, with options. Never end a turn on a plain-text question**, and that includes asking for a confirmation ("Shall I…?"). GodMode makes AskUserQuestion a pending question the user can answer from the inbox, the phone or voice. A turn that ends on a `?` in text leaves GodMode to guess. If no answer is needed, state what you'll do or did, and end on that.
