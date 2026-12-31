# AgentTerminal

A desktop board that shows what your orchestrator agent is working on,
right now, on your own Windows machine — and gives that agent a way to
reach the machine when you allow it.

AgentTerminal is a single-file native Windows app (WinForms, .NET
Framework). An orchestrator agent (or a small publisher script it runs)
writes plain JSON files; the app renders them: one card per agent with
a progress ring, an optional usage-remaining ring, a storage strip,
the task board grouped by project, and generic custom panels for
anything domain-specific. Clicking a task lets the user leave a note
that the orchestrator picks up as a file. A built-in **Orchestrator
access** panel shows and controls the SSH and VNC services so the user
can grant their agent remote access to the machine.

**Zero-AI statement:** the app itself contains no AI and makes no
network calls. It only reads and writes local files and, when the user
clicks a toggle in the access panel, starts or stops a local Windows
service. All intelligence lives in your orchestrator, on the other side
of the JSON files.

If you are an agent setting this up for your user, read
[AGENT_HANDOFF.md](AGENT_HANDOFF.md) instead — it is written for you.

## Requirements

- Windows 10 or 11, 64-bit recommended.
- .NET Framework 4.8 (preinstalled on current Windows 10/11). Building
  from source needs only the framework's own compiler — no SDK, no
  Visual Studio.
- For remote access: OpenSSH Server (Windows optional feature) and/or
  a VNC server (the default config targets TightVNC's `tvnserver`
  service; any VNC server with a Windows service works — set its
  service name in the config).

## Quick start

1. Put `AgentTerminal.exe` in a folder of its own (it keeps its
   settings and notes beside the exe).
2. Copy `config.sample.json` to `config.json` in the same folder and
   edit it: your agents, your project names, your file locations.
3. Copy `tasks.sample.json` to `tasks.json` (or use
   `data.sample.json` as a starting `data.json`) so the first launch
   shows a populated board.
4. Run `AgentTerminal.exe`. It re-reads the data file every
   `refresh_seconds` (default 15) and mutates the board in place — no
   flicker, no reload.

To build from source instead: run `build.bat`, or use the compiler
directly:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /out:AgentTerminal.exe /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.ServiceProcess.dll Dashboard.cs
```

## First-run setup

### 1. Configure the board

Everything machine-specific lives in `config.json`. Keys:

| Key | Meaning |
|---|---|
| `app_title` | Window title. Default `AgentTerminal`. |
| `board_title` | The big heading on the board. Default `WORK IN PROGRESS`. |
| `orchestrator_name` | Used in the note editor ("Note for …") and the save confirmation. |
| `data_file` | The file the app renders (default `data.json`). Relative paths resolve beside the exe. |
| `tasks_file` | The task registry (default `tasks.json`). Used by your publisher, and by the app itself as a fallback when no data file exists yet. |
| `custom_data_file` | Where your publisher keeps custom-panel source data (default `custom.json`). The app renders the panels from `data.json`; see Custom panels below. |
| `notes_folder` | Where saved notes are written (default `notes`, beside the exe). |
| `refresh_seconds` | Board re-read interval, 2–3600. Default 15. |
| `agents` | The agent cards, in order. Each: `name`, `role` (small caption), `match` (list of substrings; a task belongs to the first agent whose token appears in the task's `worker` string), `usage_key` (key into `data.json`'s `usage` object, or `null` for no usage source). |
| `project_order` | Project names in display order. Unlisted projects sort alphabetically after these; `Other` is always last. |
| `remote_access.ssh` / `.vnc` | `label` (panel heading), `service_name` (Windows service), `port`. Defaults: `sshd`/22 and `tvnserver`/5900. |

A missing or broken `config.json` never stops the board: the app
falls back to built-in defaults (sample agents, default file names).

### 2. Feed it data

Your orchestrator (or its publisher script) writes two files:

- `tasks.json` — the task registry your orchestrator maintains by
  hand or by script. If it is the only file present, the app renders
  the board straight from it.
- `data.json` — the enriched board file the app prefers: the same
  tasks plus a header line, storage, per-agent usage, health/ETA
  fields, and custom panels. Most setups run a tiny publisher loop
  (any language) that merges the registry with live machine reads
  every minute or so and writes `data.json`.

Full schemas for both files are in [AGENT_HANDOFF.md](AGENT_HANDOFF.md).

### 3. Let your orchestrator in (optional)

Open the **Orchestrator access** panel from the button at the bottom
right of the board. It shows, for SSH and VNC:

- whether the service is installed, and its live state
  (Running / Stopped / …),
- the configured port,
- a Start/Stop toggle,
- this machine's addresses and a copyable connection summary to hand
  to your orchestrator.

Starting or stopping a service needs administrator rights. If the app
is not elevated, the toggles are disabled and the panel offers
**Relaunch as administrator** instead of failing silently. The app
never stores passwords — authentication belongs to the services
themselves.

## Security warning

**Enabling SSH or VNC exposes this machine to the network.** Only run
them on a private network or behind a VPN (for example Tailscale),
use key-only SSH authentication (disable password logins), set a
strong VNC password, and turn the services off when you are not using
them. The same warning is shown inside the access panel. AgentTerminal
cannot make an exposed service safe; it only shows and toggles state.

## How the pieces fit

| File | Job |
|---|---|
| `AgentTerminal.exe` / `Dashboard.cs` | The app (prebuilt exe, and its single-file source). |
| `config.json` | Your machine's configuration (you create it from `config.sample.json`). |
| `tasks.json` | Task registry your orchestrator maintains. Schema in AGENT_HANDOFF.md. |
| `data.json` | Enriched board file written by your publisher. Schema in AGENT_HANDOFF.md. |
| `notes\` | One JSON file per user note saved from the board. Your orchestrator picks new files up and moves delivered ones to `notes\processed\`. |
| `agentterminal-settings.txt` | Window position/size and the Always-on-top flag, written by the app. |
| `agent-usage.ps1` | OPTIONAL helper for Windows machines: reports coding-agent usage remaining from local, verifiable sources only (a coding CLI's own usage report; a session file's rate-limit snapshot), as one JSON object your publisher can merge into `data.json`'s `usage`. Anything it cannot verify comes back `null`. Adapt the paths to your tools. |
| `*.sample.json` | Placeholder examples for every file above. No real data. |

## Custom panels

Anything domain-specific — a weekly schedule, a standing-orders table,
an inventory summary — goes in `data.json` under `custom_panels`: a
list of panels, each a `title` plus `rows` of `[label, value]` pairs.
The app renders them verbatim under the project board. Keep the source
data wherever you like (the `custom_data_file` config key names the
conventional spot) and have your publisher merge it in. See
`data.sample.json` and `custom.sample.json` for the shape.

## Notes from the user

Clicking a task row (or its **Note** button) opens a small editor.
Saving writes one JSON file per note into the notes folder:

```json
{"id": "<guid>", "created_at": "2026-01-01T09:15:00.0000000-08:00",
 "task_id": "example-1", "task_title": "…", "project": "Example Project",
 "chat_id": null, "chat_title": "Main chat", "note": "the user's text"}
```

Your orchestrator polls the folder, delivers each note wherever its
work is tracked (the `chat_id`/`chat_title` fields say which
conversation the task lives in), then moves the file to
`notes\processed\` so nothing delivers twice.

## Known gaps (future packaging pass)

- No installer, code signing, or auto-update: ship the exe and the
  JSON files as a folder for now. (An unsigned exe will trip
  SmartScreen's "unknown publisher" prompt on first run.)
- The access panel controls services only; installing OpenSSH Server
  or a VNC server, hardening SSH to key-only auth, and firewall rules
  are one-time manual steps (or your orchestrator's job, over its own
  access).
- Usage rings are only as good as their source: an agent with no
  `usage_key`, or a `null` usage entry, shows "Usage unknown" — by
  design, never an invented number.
