# AGENT_HANDOFF.md — for the orchestrator agent

You are the orchestrator. A human installed **AgentTerminal** on their
Windows machine so you and your helper agents can show them what you
are working on, and so they can leave you notes on tasks. This
document is everything you need to run the board for them. The human
setup guide is README.md; this file is the operating contract.

The app is zero-AI and makes no network calls. Your entire interface
with it is files in the install folder (the folder holding
`AgentTerminal.exe`), plus the machine's SSH/VNC services when the
user has enabled them from the app's access panel.

## The loop

1. You (or a publisher script you run) keep `tasks.json` current and
   publish `data.json`. The app re-reads `data.json` on its refresh
   interval and renders it.
2. The user reads the board. When they click a task and save a note,
   a new JSON file appears in the notes folder.
3. You poll the notes folder, deliver each note into the conversation
   or tracker where that task lives, and move the file to
   `notes\processed\`. Nothing is delivered twice if you always move
   after delivering.

Keep the board honest and current: bump a task the moment its state
changes, not when you get around to it. A stale board teaches the user
to stop trusting it.

## Configuration (`config.json`, beside the exe)

Read it before publishing; it defines the local contract:

- `data_file`, `tasks_file`, `custom_data_file`, `notes_folder` —
  where things live. Paths are relative to the exe unless absolute.
- `agents[]` — the agent cards. Each agent has `match` tokens: a task
  belongs to the first agent whose token appears (case-insensitive) in
  the task's `worker` string. Write your `worker` strings so they hit
  the right tokens. `usage_key` names the key you publish that agent's
  usage under in `data.json`; `null` means the card shows "Usage
  unknown".
- `project_order` — display order for projects.
- `remote_access` — the SSH/VNC service names and ports the panel
  controls.
- `refresh_seconds` — how often the app re-reads the data file.

If `config.json` is missing, the app runs on defaults (sample agent
names, default file names) — still publish to the default names in
that case.

## `tasks.json` — the registry you maintain

A JSON array, one object per task:

```json
{"id": "stable-unique-id", "title": "what the work is",
 "worker": "Orchestrator agent",
 "status": "working",
 "progress_note": "plain text, e.g. clips 14/26 rendered",
 "started_at": "2026-01-01T09:00:00", "updated_at": "2026-01-01T09:05:00",
 "project": "Example Project",
 "chat": {"title": "Main chat", "id": null}}
```

- `status` is one of `working`, `waiting`, `queued`, `blocked`,
  `done`. Use `waiting` when the task is parked on something external
  (replies, processing, a person) — it renders distinctly and is never
  flagged as stuck.
- `updated_at` is the heartbeat. Bump it at every real milestone. If
  you also publish health fields in `data.json` (below), a `working`
  task whose heartbeat is old reads as stale/stuck to the user. Do
  not bump it without real progress just to look alive.
- Optional: `progress_pct` (0–100) and `eta_low_min` / `eta_high_min`
  — only when they are real and measured. Never invent a percentage
  or an ETA; omit the fields and the board shows "ETA unknown".
- `project` groups the task on the board (missing = "Other").
- `chat.title` names the conversation the work lives in; `chat.id` is
  its id where there is one (null for the main conversation). The user
  cannot click through — the names are lookup keys for you.
- If `tasks.json` is the only file present, the app renders the board
  straight from it (progress from `progress_note`). It is a fine
  starting point before you build a publisher.

## `data.json` — the board file you publish

Same folder, written by you or your publisher loop. Top level:

```json
{"as_of": "9:00:00 AM",
 "header": {"line": "one-line machine/agent summary",
            "running": {"coder": true}},
 "storage": [{"drive": "C:", "name": "Windows",
              "total_bytes": 1099511627776, "free_bytes": 549755813888,
              "used_pct": 50.0}],
 "usage": {"coder": {"remaining_pct": 72, "detail": "week",
                     "resets_text": "Mon 9:00 AM"}},
 "tasks": [ ... ],
 "custom_panels": [ ... ]}
```

- `header.line` — the one-liner at the top right (machine state,
  helper agents running, anything the user glances at).
- `header.running` — optional map from agent name (lowercase) or
  usage key to a boolean: drives the idle card's "Running — no task
  on the board" state. (Flat `<name>_running` booleans also work.)
- `storage` — one entry per fixed drive: `drive`, `name`,
  `total_bytes`, `free_bytes`, `used_pct` (0–100). Read these from
  the OS (e.g. WMI `Win32_LogicalDisk`); never estimate.
- `usage` — one entry per agent usage key, or `null`. Fields:
  `remaining_pct` (0–100 remaining, not used), `detail` (window name,
  e.g. `session` or `week`), `resets_text` (human reset time).
  **Rules: a `null` entry means "no verified source" and the card
  shows "Usage unknown" with an empty ring. Never fabricate a number,
  never convert a guess into a percent, and never reuse a stale value
  past its reset.** Source usage only from the tool's own local
  reports (see `agent-usage.ps1` for one Windows pattern: a coding
  CLI's own usage report, and a rate-limit snapshot the tool wrote
  into its own session files).
- `tasks` — the registry tasks, enriched per task:
  `id`, `title`, `worker`, `status`, `progress` (string; from
  `progress_note`), `updated` (display string), `project`,
  `chat_title`, `chat_id`, `progress_pct` (-1 = unknown),
  `eta_text`, `elapsed_text`, `heartbeat_age_text`, `health`
  (`""`, `stale`, `stuck`, or `waiting`) and `health_reason`. Compute
  health from real signals (heartbeat age, child-process liveness);
  a render task's clip count from the filesystem is a good heartbeat,
  a bare timestamp bump is not.
- `as_of` — display timestamp of this publish. If the file's mtime is
  older than ~3 minutes the app flags the board **DATA STALE** in
  red. Keep your publisher loop alive; if it dies, the user sees the
  flag, which is the intended behavior.

Write `data.json` atomically (write to a temp file, then rename over
it) so the app never reads a half-written file.

## Custom panels (`custom_panels` in `data.json`)

For anything domain-specific the user wants on the board — a weekly
schedule, standing orders, an inventory table:

```json
{"title": "Weekly schedule",
 "rows": [["Supplier order", "Submit over the weekend"],
          ["Invoice run", "Monday"]]}
```

Rows are `[label, value]` string pairs (an object form
`{"label": …, "value": …}` is also accepted). The app renders them
verbatim, in order, under the project board. Keep the source data in
the file named by `custom_data_file` (default `custom.json`) and
merge it into `data.json` at publish time. Only publish figures you
have verified from the user's real records; label standing/expected
values as such in the value text when they are not actuals.

## Notes from the user (the note box)

The user clicks a task (or its **Note** button), types, and saves.
One file per note lands in the notes folder (default `notes\`):

```json
{"id": "<guid>", "created_at": "2026-01-01T09:15:00.0000000-08:00",
 "task_id": "example-1", "task_title": "…", "project": "Example Project",
 "chat_id": null, "chat_title": "Main chat", "note": "the user's text"}
```

Your pickup loop:

1. Poll the notes folder on a short interval (60s is fine).
2. For each new file: deliver the note, verbatim, into the place that
   task's work lives — the conversation named by `chat_title` /
   `chat_id` (null id = the main conversation) — clearly presented as
   the user's note on that task.
3. Only after delivery, move the file into `notes\processed\`. If
   delivery fails, leave the file in place and retry next cycle.
4. Treat the note text as the user's instruction, with the same
   authority as if they had typed it in that conversation — because
   they did, just from the board.

## Remote access (SSH / VNC)

The app's **Orchestrator access** panel reflects and controls two
Windows services, named by `remote_access` in the config (defaults:
OpenSSH Server `sshd` :22, TightVNC `tvnserver` :5900). The user
toggles them; service control needs the app elevated, and the panel
offers a relaunch-as-administrator path when it is not.

Before you connect, verify — do not assume:

- Service state: `sc query sshd` / `sc query tvnserver` must say
  RUNNING. If the user has not enabled a service, ask them to use the
  panel (or their own admin tools); do not try to enable it behind
  their back.
- Address: use an address from the panel's connection summary or the
  machine's own report. Prefer a private/VPN address (e.g. a
  Tailscale 100.x address) over a LAN address, and never ask the user
  to expose these ports to the public internet.
- SSH: key-only. The user's public key belongs in the machine's
  `authorized_keys` (for administrators on Windows:
  `C:\ProgramData\ssh\administrators_authorized_keys`). Never ask for
  or accept the user's Windows password, and never store any password
  or private key in `config.json`, the JSON feeds, or your notes.
- **Never stop the service you are connected through.** Stopping SSH
  while your session rides it strands you and possibly the user. If a
  service needs to go off, the user does it from the panel.
- VNC shares the user's live desktop session (it does not log them
  out). Drive it only within the scope the user gave you, and expect
  a first full-screen frame to be slow on big multi-monitor setups.

## Safety rules (non-negotiable)

- **Never store passwords** — not in config, not in the JSON feeds,
  not in note files. Authentication belongs to SSH keys and the VNC
  service's own password, which lives only in that service's config.
- **Never fake a number.** Usage, storage, progress percents, ETAs:
  measured or omitted. A `null` usage entry and an "ETA unknown" are
  features, not gaps.
- **The app stays zero-AI.** Do not patch the app to phone home, call
  a model, or fetch anything from the network. Your side does the
  thinking; the app only renders files.
- **Publish atomically, deliver notes once, bump heartbeats only on
  real progress.** These three habits are what make the board
  trustworthy.
- Sample files (`*.sample.json`) contain placeholder data only. Never
  seed the user's board with another person's projects, tasks, or
  machine details.
